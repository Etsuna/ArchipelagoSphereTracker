using ArchipelagoSphereTracker.src.Resources;

public sealed partial class PreparationService
{
    internal static string[] NotificationGames(PreparationRoom room, string user)
        => room.Files.Where(file => file.UserId == user && file.Validation == "Valid")
            .SelectMany(file => file.Slots.All(slot => slot.Games.Count > 0) ? file.Slots : ParseSlots(file.Content))
            .SelectMany(slot => slot.Games).Distinct(StringComparer.Ordinal).OrderBy(game => game, StringComparer.Ordinal).ToArray();

    public Task SetNotificationFilterAsync(string guild, string channel, string actor, string game, string? value)
    {
        if (!AliasNotificationFilter.TryNormalize(value, out var filter))
            throw new PreparationException(Text("WebNotificationFilterInvalid"));
        return MutateAsync(guild, channel, async (connection, room) =>
        {
            Editable(room);
            if (!room.Participants.Any(player => player.UserId == actor) ||
                !NotificationGames(room, actor).Contains(game, StringComparer.Ordinal))
                throw new PreparationException(Resource.PrepInvalidSettings);
            await Execute(connection, """
                INSERT INTO PreparationNotificationFilters(PreparationId,UserId,Game,Flag)
                VALUES(@id,@user,@game,@flag)
                ON CONFLICT(PreparationId,UserId,Game) DO UPDATE SET Flag=excluded.Flag;
                """, ("@id",room.Id),("@user",actor),("@game",game),("@flag",filter));
        }, notify:false);
    }
}
