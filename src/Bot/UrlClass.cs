using ArchipelagoSphereTracker.src.Resources;
using ArchipelagoSphereTracker.src.TrackerLib.Services;
using ArchipelagoSphereTracker.Tracking.Scheduling;
using Discord;
using Discord.WebSocket;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TrackerLib.Models;

public enum RoomDestinationMode { PrivateThread, PublicThread, Channel }

public class UrlClass
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CreationGates = new(StringComparer.Ordinal);

    internal static bool TryResolveDestination(string? value, out RoomDestinationMode mode)
    {
        mode = value switch
        {
            null or "" or "Private" => RoomDestinationMode.PrivateThread,
            "Public" => RoomDestinationMode.PublicThread,
            "Channel" => RoomDestinationMode.Channel,
            _ => (RoomDestinationMode)(-1)
        };
        return (int)mode >= 0;
    }

    internal static async Task<IMessageChannel> CreateDestinationAsync(
        RoomDestinationMode mode, ITextChannel source, string title, IGuildUser? creator)
    {
        if (mode == RoomDestinationMode.Channel) return source;
        if (mode is not (RoomDestinationMode.PrivateThread or RoomDestinationMode.PublicThread))
            throw new ArgumentOutOfRangeException(nameof(mode));
        var thread = await source.CreateThreadAsync(title,
            autoArchiveDuration: ThreadArchiveDuration.OneWeek,
            type: mode == RoomDestinationMode.PublicThread ? ThreadType.PublicThread : ThreadType.PrivateThread);
        await thread.SendMessageAsync(string.Format(Resource.UrlThredCreated, thread.Name));
        if (creator != null) await thread.AddUserAsync(creator);
        return thread;
    }

    public record UrlAddOptions(
        string Url,
        string ThreadTitle,
        string ThreadType,
        bool Silent,
        string CheckFrequency,
        IGuildUser? RequestUser,
        string PollingMode = "automatic",
        IReadOnlyDictionary<int, string>? PreparedSlotOwners = null,
        IReadOnlyDictionary<string,IReadOnlyDictionary<string,string>>? PreparedNotificationFilters = null);

    public sealed record UrlAddResult(bool Success, string Message, string? TrackingChannelId = null, int PreparedAliases = 0);

    internal static bool TryResolvePollingPolicy(string? mode, string? frequency,
        out RoomPollingMode pollingMode, out string fixedFrequency)
    {
        pollingMode = RoomPollingMode.Automatic;
        fixedFrequency = "5m";
        if (string.IsNullOrWhiteSpace(mode) || mode.Equals("automatic", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!mode.Equals("fixed", StringComparison.OrdinalIgnoreCase)) return false;
        pollingMode = RoomPollingMode.Fixed;
        fixedFrequency = string.IsNullOrWhiteSpace(frequency) ? "5m" : frequency.ToLowerInvariant();
        return fixedFrequency is "5m" or "15m" or "30m" or "1h" or "6h" or "12h" or "18h" or "1d";
    }

    public static async Task<string> AddUrl(SocketSlashCommand command, IGuildUser? guildUser, string channelId, string guildId, ITextChannel channel)
    {
        object? Value(string name) => command.Data.Options.FirstOrDefault(option => option.Name == name)?.Value;
        var newUrl = Value("url") as string;
        var threadTitle = Value(Resource.SCThreadName) as string ?? "Archipelago";
        var threadType = Value(Resource.SCThreadType) as string ?? "Private";
        var silent = Value(Resource.SCSilentOption) as bool? ?? false;
        var checkFrequencyStr = Value(Resource.CheckFrequency) as string ?? "5m";
        var options = new UrlAddOptions(
            newUrl ?? string.Empty,
            threadTitle,
            threadType,
            silent,
            checkFrequencyStr,
            guildUser,
            Value("polling-mode") as string ?? "automatic");

        return (await AddUrlInternalAsync(options, channelId, guildId, channel)).Message;
    }

    public static async Task<string> AddUrlFromWebAsync(UrlAddOptions options, string channelId, string guildId, ITextChannel channel)
    {
        return (await AddUrlInternalAsync(options, channelId, guildId, channel)).Message;
    }

    public static Task<UrlAddResult> AddUrlFromSetupAsync(
        UrlAddOptions options,
        string channelId,
        string guildId,
        ITextChannel channel)
        => AddUrlInternalAsync(options, channelId, guildId, channel);

    private static async Task<UrlAddResult> AddUrlInternalAsync(UrlAddOptions options, string channelId, string guildId, ITextChannel channel)
    {
        // Serialize creation in a guild so concurrent requests cannot replace a channel's room.
        var gate = CreationGates.GetOrAdd(guildId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await AddUrlCoreAsync(options, channelId, guildId, channel); }
        finally { gate.Release(); }
    }

    private static async Task<UrlAddResult> AddUrlCoreAsync(UrlAddOptions options, string channelId, string guildId, ITextChannel channel)
    {
        string baseUrl = string.Empty;
        string? tracker = string.Empty;
        string? room = string.Empty;
        string port = string.Empty;

        var newUrl = options.Url;
        var threadTitle = options.ThreadTitle;
        var threadType = options.ThreadType;
        var silent = options.Silent;
        var checkFrequencyStr = options.CheckFrequency;
        if (!TryResolvePollingPolicy(options.PollingMode, checkFrequencyStr, out var pollingMode, out checkFrequencyStr))
            return new UrlAddResult(false, Resource.PollingInvalidPollingModeOrMaximumFrequency);
        var guildUser = options.RequestUser;
        var message = string.Empty;
        string? trackingChannelId = null;
        var succeeded = false;

        if (Declare.IsBigAsync)
        {
            if (Declare.UserIdForBigAsync != guildUser?.Id.ToString())
            {
                message = Resource.URLAddByAsyncNotAllowed;
                return new UrlAddResult(false, message);
            }

            silent = true;
            threadType = threadType == "Channel" ? "Channel" : "Public";
            threadTitle = "Archipelago Big Async";
            checkFrequencyStr = "1h";
            pollingMode = RoomPollingMode.Fixed;
        }

        if (!TryResolveDestination(threadType, out var destinationMode))
            return new UrlAddResult(false, Resource.RoomDestinationInvalid);
        var preparedDestination = options.PreparedSlotOwners != null && destinationMode == RoomDestinationMode.Channel;
        if ((channel is IThreadChannel && !preparedDestination) || channel.Id.ToString() != channelId || channel.GuildId.ToString() != guildId)
            return new UrlAddResult(false, AstAuthorizationService.DeniedMessage);
        if (destinationMode == RoomDestinationMode.Channel && !preparedDestination &&
            await DatabaseCommands.CheckIfChannelExistsAsync(guildId, channelId, "ChannelsAndUrlsTable"))
            return new UrlAddResult(false, Resource.URLAlreadySet);

        if (string.IsNullOrWhiteSpace(newUrl))
        {
            message = Resource.URLEmpty;
            return new UrlAddResult(false, message);
        }

        var validatedUrl = await ArchipelagoUrlSecurity.ValidateRoomUrlAsync(newUrl);
        if (validatedUrl == null)
            return new UrlAddResult(false, Resource.URLNotValid);

        baseUrl = validatedUrl.BaseUrl;
        room = validatedUrl.RoomId;
        Console.WriteLine($"Try to add an Archipelago room from host {validatedUrl.Host} in Guild: {guildId}, Channel: {channelId}");

        var roomInfo = await RoomInfo(baseUrl, room);
        if (roomInfo == null)
        {
            Console.WriteLine("Room Not Found");
            message = "Room Not Found";
            return new UrlAddResult(false, message);
        }

        var existingChannelForRoom = await ChannelsAndUrlsCommands.GetChannelIdForRoomAsync(guildId, baseUrl, room);

        if (!string.IsNullOrEmpty(existingChannelForRoom))
        {
            if (preparedDestination && existingChannelForRoom == channelId)
            {
                var players = roomInfo.Players.Select((player,index) => (index+1,player.Name,player.Game)).ToList();
                await AliasChoicesCommands.AddOrReplaceAliasChoiceAsync(guildId,channelId,players);
                var aliases = await RegisterPreparedAliasesAsync(guildId,channelId,players,options.PreparedSlotOwners,options.PreparedNotificationFilters);
                return new(true,Resource.UrlArchipelagoRoomConfiguredAndTrackingStarted,channelId,aliases);
            }
            Console.WriteLine("Room Already Exist In Other Thread");
            message = string.Format(Resource.RoomAlreadyExistInOtherThread, existingChannelForRoom);
            return new UrlAddResult(false, message);
        }

        tracker = roomInfo.Tracker ?? tracker;
        port = !string.IsNullOrEmpty(roomInfo.LastPort.ToString()) ? roomInfo.LastPort.ToString() : port;

        async Task<bool> CanAddUrlAsync(string gId, string cId)
        {
            var exists = await DatabaseCommands.CheckIfChannelExistsAsync(gId, cId, "ChannelsAndUrlsTable");
            return !exists;
        }

        async Task<(bool isValid, string message)> IsAllUrlIsValidAsync()
        {
            if (!await ChannelsAndUrlsCommands.CountChannelByGuildId(guildId))
                return (false, string.Format(Resource.UrlCheckMaxTread, Declare.MaxThreadByGuild.ToString()));

            var playersCount = roomInfo.Players.Count;

            if (playersCount < (preparedDestination ? 1 : 2))
            {
                return (false, Resource.CheckPlayerMin);
            }

            if (!Declare.IsBigAsync)
            {
                if (playersCount > Declare.MaxPlayer)
                {
                    return (false, string.Format(Resource.CheckPlayerMax, Declare.MaxPlayer));
                }
            }

            return (true, string.Empty);
        }

        var preparedAliases = 0;
        if (destinationMode != RoomDestinationMode.Channel || await CanAddUrlAsync(guildId, channelId))
        {
            var (isValid, errorMessage) = await IsAllUrlIsValidAsync();
            if (!isValid)
            {
                message = errorMessage;
            }
            else
            {
                var destination = await CreateDestinationAsync(destinationMode, channel, threadTitle, guildUser);
                channelId = destination.Id.ToString();
                trackingChannelId = channelId;

                var patchLinkList = new List<Patch>();
                var aliasList = new List<(int slot, string alias, string game)>();
                var aliasSlot = 1;

                foreach (var player in roomInfo.Players)
                {
                    aliasList.Add((aliasSlot, player.Name, player.Game));
                    aliasSlot++;
                }

                foreach (var download in roomInfo.Downloads)
                {
                    aliasList.Where(x => x.slot == download.Slot).ToList().ForEach(slot =>
                    {
                        var patchLink = new Patch
                        {
                            GameAlias = slot.alias,
                            GameName = slot.game,
                            PatchLink = baseUrl + download.Download,
                        };
                        patchLinkList.Add(patchLink);
                        Console.WriteLine($"Patch registered for alias '{patchLink.GameAlias}' ({patchLink.GameName}).");
                    });
                }

                if (!string.IsNullOrEmpty(tracker))
                {
                    Declare.AddedChannelId.Add(channelId);
                    try
                    {
                        await ChannelsAndUrlsCommands.AddOrEditUrlChannelAsync(guildId, channelId, baseUrl, room, tracker, silent, checkFrequencyStr, port, pollingMode);
                        var rootTracker = await TrackerDatapackageFetcher.getRoots(baseUrl, tracker, TrackingDataManager.Http);
                        var checksums = TrackerDatapackageFetcher.GetDatapackageChecksums(rootTracker);
                        await TrackerDatapackageFetcher.SeedDatapackagesFromTrackerAsync(baseUrl, guildId, channelId, rootTracker);
                        await ChannelsAndUrlsCommands.AddOrEditUrlChannelPathAsync(guildId, channelId, patchLinkList);
                        await AliasChoicesCommands.AddOrReplaceAliasChoiceAsync(guildId, channelId, aliasList);
                        preparedAliases = await RegisterPreparedAliasesAsync(guildId,channelId,aliasList,options.PreparedSlotOwners,options.PreparedNotificationFilters);
                        await BotCommands.SendMessageAsync(Resource.TDMAliasUpdated, channelId);
                        var info = await HelperClass.Info(channelId, guildId);
                        await BotCommands.SendMessageAsync(info, channelId);
                        using MemoryStream playersStream = await SendPlayersInfoAsync(channelId, destination, aliasList, roomInfo, room);
                        await ChannelsAndUrlsCommands.SendAllPatchesFileForChannelAsync(guildId, channelId);
                        await TrackingDataManager.GetTableDataAsync(guildId, channelId, baseUrl, tracker, silent, true);
                        await ChannelsAndUrlsCommands.UpdateLastCheckAsync(guildId, channelId);

                        await BotCommands.SendMessageAsync(Resource.Discord, channelId);
                        await BotCommands.SendMessageAsync(Resource.URLBotReady, channelId);
                        succeeded = true;
                    }
                    finally
                    {
                        Declare.AddedChannelId.Remove(channelId);
                        Console.WriteLine($"Finished adding an Archipelago room from host {validatedUrl.Host} in Guild: {guildId}, Channel: {channelId}");
                    }
                }
                message = succeeded
                    ? Resource.UrlArchipelagoRoomConfiguredAndTrackingStarted
                    : Resource.UrlThisRoomTrackerIsUnavailable;
            }
        }
        else
        {
            message = Resource.URLAlreadySet;
        }

        return new UrlAddResult(succeeded, message, trackingChannelId, preparedAliases);

        static async Task<MemoryStream> SendPlayersInfoAsync(string channelId, IMessageChannel destination, List<(int slot, string alias, string game)> aliasList, RoomStatus roomInfo, string room)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Resource.PlayerAndGameList);
            sb.AppendLine();

            foreach (var (slot, alias, game) in aliasList)
            {
                sb.AppendLine($"• {alias} - {game}");
            }

            var playersTxt = sb.ToString();

            var playersBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(playersTxt);
            var playersStream = new MemoryStream(playersBytes);

            var playersFileName = $"players_{channelId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.txt";

            var playersMessage = await destination.SendFileAsync(
                playersStream,
                playersFileName,
                Resource.PlayerList
            );
            return playersStream;
        }
    }

    internal static async Task<int> RegisterPreparedAliasesAsync(string guild, string channel,
        IReadOnlyList<(int Slot, string Alias, string Game)> players, IReadOnlyDictionary<int,string>? owners,
        IReadOnlyDictionary<string,IReadOnlyDictionary<string,string>>? filters = null)
    {
        if (owners == null || owners.Count != players.Count || players.Any(player => !owners.ContainsKey(player.Slot)))
            return 0;
        foreach (var (slot, alias, game) in players)
        {
            var user = owners[slot];
            var filter = "0";
            if (filters != null && filters.TryGetValue(user, out var games) && games.TryGetValue(game, out var selected) &&
                AliasNotificationFilter.TryNormalize(selected, out var normalized)) filter = normalized;
            // An attachment retry must preserve later edits to an existing alias.
            await ReceiverAliasesCommands.InsertReceiverAlias(guild,channel,alias,user,filter);
            if (!await RecapListCommands.CheckIfExists(guild,channel,user,alias))
                await RecapListCommands.AddOrEditRecapListAsync(guild,channel,user,alias);
        }
        return players.Count;
    }

    public static async Task<string> DeleteUrl(IGuildUser? guildUser, string channelId, string guildId)
    {
        var message = string.Empty;
        if (Declare.IsBigAsync)
        {
            if (Declare.UserIdForBigAsync == guildUser?.Id.ToString())
            {
                message = await DeleteChannelAndUrl(channelId, guildId);
                return message;
            }
            else
            {
                message = Resource.URLDeleteByAsyncNotAllowed;
                return message;
            }
        }

        message = await DeleteChannelAndUrl(channelId, guildId);
        return message;
    }

    public static async Task<string> DeleteChannelAndUrl(string? channelId, string guildId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            await DatabaseCommands.DeleteChannelDataByGuildIdAsync(guildId);
            TrackingDataManager.RateLimitGuards.RemoveGuildSendGate(ulong.Parse(guildId));
            WebPortalPages.DeleteGuildPages(guildId);
        }
        else
        {
            await DatabaseCommands.DeleteChannelDataAsync(guildId, channelId);
            ChannelConfigCache.Remove(guildId, channelId);
            Declare.WarnedThreads.Remove(channelId);
            WebPortalPages.DeleteChannelPages(guildId, channelId);
        }

        var message = Resource.URLDeleted;
        await Task.WhenAll(
            BotCommands.RegisterCommandsAsync()
        ).ConfigureAwait(false);

        return message;
    }

    public static async Task<RoomStatus?> RoomInfo(string baseUrl, string roomId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(roomId))
            return null;

        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
            return null;

        var url = new Uri(baseUri, $"api/room_status/{roomId.Trim()}");

        var result = await TrackingDataManager.WebHostClient.FetchJsonAsync(
            url,
            WebHostEndpointKind.RoomStatus,
            ct).ConfigureAwait(false);
        if (!result.Success)
        {
            Console.WriteLine($"[TDM] Room status failed for {url.Host} ({result.PollResult.FailureKind}).");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RoomStatus>(result.Json!);
        }
        catch
        {
            return null;
        }
    }
}
