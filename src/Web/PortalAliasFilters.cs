using ArchipelagoSphereTracker.src.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

public static class PortalAliasFilters
{
    public static void Map(WebApplication app, Func<string,string,string,Task<AstPortalActor?>> resolve)
    {
        const string route = "/api/portal/{guild}/{channel}/{token}/alias";
        app.MapGet(route + "/filters", async (string guild, string channel, string token) =>
        {
            var actor = await resolve(guild, channel, token);
            if (actor == null) return Results.NotFound();
            var filters = await ReceiverAliasesCommands.GetReceiverFiltersForUserAsync(guild, channel, actor.UserId);
            var games = await AliasChoicesCommands.GetGamesForAliasesAsync(guild,channel);
            return Results.Ok(new { filters = filters.Select(filter => new
            {
                alias = filter.Receiver, game = games.GetValueOrDefault(filter.Receiver), filter = filter.Flag
            }) });
        });
        app.MapPost(route + "/filter", async (string guild, string channel, string token, HttpRequest request) =>
        {
            var actor = await resolve(guild, channel, token);
            if (actor == null) return Results.NotFound();
            if (!request.HasFormContentType) return Results.BadRequest();
            var form = await request.ReadFormAsync();
            var alias = form["alias"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(alias) || !AliasNotificationFilter.TryNormalize(form["filter"].FirstOrDefault(), out var filter))
                return Results.BadRequest(new { message = Resource.ResourceManager.GetString("WebNotificationFilterInvalid") });
            await using var audit = await SecurityAuditScope.StartAsync(SecurityAuditSource.Web, actor.UserId, guild, channel,
                SecurityAuditAction.AliasFilterUpdate);
            if (!await ReceiverAliasesCommands.UpdateReceiverFilterForUserAsync(guild, channel, alias, actor.UserId, filter))
                return Results.NotFound(new { message = string.Format(Resource.AliasNotFound, alias) });
            audit.Succeed();
            return Results.Ok(new { message = Resource.ResourceManager.GetString("WebNotificationFilterSaved") });
        });
    }
}
