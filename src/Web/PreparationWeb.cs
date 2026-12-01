using System.Text;
using ArchipelagoSphereTracker.src.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

public static class PreparationWeb
{
    public static object View(PreparationRoom room, string user, PreparationService? service = null, bool authorizedManager = false)
    {
        service ??= PreparationService.Instance;
        var canManage = room.OwnerId == user || authorizedManager;
        var me = room.Participants.FirstOrDefault(player => player.UserId == user);
        var ownFiles = room.Files.Where(file => file.UserId == user).ToArray();
        return new
        {
            id = room.Id, title = room.Title, state = room.State.ToString(), stateLabel = PreparationTexts.State(room.State),
            maximumPlayers = room.MaximumPlayers, canManage, canInvite = canManage && room.IsPrivate, canEdit = room.CanEdit, isMember = me != null,
            meReady = me?.Ready ?? false, canReady = ownFiles.Length > 0 && ownFiles.All(file => file.Validation == "Valid"),
            canGenerate = canManage && room.CanGenerate,
            canTest = canManage && room.CanEdit && room.Files.Count > 0 && room.Files.All(file => file.Validation == "Valid"),
            canDownload = service.GetArchivePath(room, canManage ? room.OwnerId : user) != null,
            deadline = room.Schedule is { State:"Scheduled" } schedule ? schedule.Deadline.ToString("O") : null,
            timerState = room.Schedule?.State,
            trackingChannelId = room.TrackingChannelId,
            trackingDestination = room.TrackInThread is { } thread
                ? Resource.ResourceManager.GetString(thread ? "PrepTrackInThread" : "PrepTrackInChannel") : null,
            hostedRoomUrl = room.Hosting?.RoomUrl,
            webHostSessionUrl = canManage && (room.NeedsWebHostSession || room.HostingCredential != null || (room.Hosting == null && room.CanEdit)) &&
                (room.CanEdit || room.State == PreparationState.Generated)
                ? PreparationWebHost.SessionPage(room.Hosting?.Origin ?? PreparationWebHost.DefaultOrigin) : null,
            hasWebHostUserId = canManage && room.HostingCredential != null,
            webHostUserIdSetBy = canManage && room.HostingCredential != null
                ? room.HostingCredential.DisplayName ?? room.HostingCredential.UserId : null,
            canSetWebHostUserId = canManage && PreparationService.CanChangeHostingSession(room),
            canClearWebHostUserId = canManage && room.HostingCredential != null &&
                (PreparationService.CanChangeHostingSession(room) || (room.State == PreparationState.Generated && room.Hosting?.RoomUrl != null)),
            canFinishHostingManually = canManage && room.State == PreparationState.Generated &&
                room.Hosting is { FinishManually: false } && room.TrackingChannelId == null,
            testPassed = room.LastRunStatus == "Validated",
            error = canManage ? room.LastError : room.LastError != null ? Resource.PrepGenerationFailed : null,
            summary = string.Format(Resource.PrepSummary, room.Participants.Count, room.MaximumPlayers,
                room.Participants.Count(player => player.Ready), room.Files.Sum(file => file.Slots.Count)),
            participants = room.Participants.Select(player =>
            {
                var files = room.Files.Where(file => file.UserId == player.UserId).ToArray();
                return new
                {
                    name = player.DisplayName, ready = player.Ready,
                    slots = files.SelectMany(file => file.Slots).Select(slot => new { name = slot.Name, game = slot.Game }),
                    validation = files.Length == 0 ? Resource.PrepNoFiles :
                        files.Any(file => file.Validation == "Invalid") ? Resource.PrepInvalid :
                        files.Any(file => file.Validation == "Pending") ? Resource.PrepPending :
                        files.All(file => file.Validation == "Valid") ? Resource.PrepValid : Resource.PrepInvalid
                };
            }),
            notificationFilters = PreparationService.NotificationGames(room,user).Select(game => new
            {
                game, filter = me?.NotificationFilters.GetValueOrDefault(game) ?? "0"
            }),
            files = ownFiles.Select(file => new { id = file.Id, fileName = file.FileName,
                validation = file.Validation == "Pending" && service.IsValidating(file.Id)
                    ? Resource.ResourceManager.GetString("PrepValidatingFile") : PreparationTexts.Validation(file.Validation),
                pending = file.Validation == "Pending", invalid = file.Validation == "Invalid", error = file.Error })
        };
    }

    public static void Map(WebApplication app, Func<string,string,string,Task<AstPortalActor?>> resolve, PreparationService? service = null)
    {
        service ??= PreparationService.Instance;
        var downloadService = service;
        app.MapGet("/downloads/preparations/{token}", (string token) => {
            if (!Declare.IsArchipelagoMode) return Results.NotFound();
            var archive = downloadService.GetTemporaryDownload(token);
            return archive == null ? Results.NotFound() : Results.File(archive, "application/zip", "Archipelago.zip", enableRangeProcessing:true);
        });
        _ = Task.Run(async () => {
            try
            {
                downloadService.CleanupExpiredDownloads();
                using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
                while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping)) downloadService.CleanupExpiredDownloads();
            }
            catch (OperationCanceledException) { }
        });
        async Task<AstPortalActor?> Actor(string guild, string channel, string token)
        {
            if (!Declare.IsArchipelagoMode) return null;
            var actor = await resolve(guild, channel, token);
            return actor != null && AstAuthorizationService.CanUseArchipelagoTools(actor.Authorization) ? actor : null;
        }

        app.MapGet("/portal/{guild}/{channel}/{token}/prepare.html", async (string guild, string channel, string token) =>
        {
            if (await Actor(guild, channel, token) == null || await service.GetAsync(guild, channel) == null)
                return Results.NotFound();
            return Results.Content(WebPortalPreparationPage.Build(), "text/html; charset=utf-8");
        });
        const string route = "/api/portal/{guild}/{channel}/{token}/preparation";
        app.MapGet(route, async (string guild, string channel, string token) =>
        {
            var actor = await Actor(guild, channel, token);
            if (actor == null) return Results.NotFound();
            var room = await service.GetAsync(guild, channel);
            if (room == null) return Results.Json(new { message = Resource.ResourceManager.GetString("PrepGone") }, statusCode:410);
            var manager = AstAuthorizationService.IsAllowed(AstAuthorizationLevel.GuildManager,actor.Authorization);
            return Results.Ok(View(room, actor.UserId, service, manager));
        });
        app.MapGet(route + "/files/{fileId}", async (string guild, string channel, string token, string fileId) =>
        {
            var actor = await Actor(guild, channel, token);
            if (actor == null) return Results.NotFound();
            var room = await service.GetAsync(guild, channel);
            var file = room?.Files.FirstOrDefault(file => file.Id == fileId && file.UserId == actor.UserId);
            return file == null ? Results.NotFound() : Results.File(Encoding.UTF8.GetBytes(file.Content), "application/yaml", file.FileName);
        });
        app.MapGet(route + "/download", async (string guild, string channel, string token) =>
        {
            var actor = await Actor(guild, channel, token);
            if (actor == null) return Results.NotFound();
            var room = await service.GetAsync(guild, channel);
            var archive = room == null ? null : service.GetArchivePath(room,
                AstAuthorizationService.IsAllowed(AstAuthorizationLevel.GuildManager,actor.Authorization) ? room.OwnerId : actor.UserId);
            if (archive == null) return Results.NotFound();
            await SecurityAuditLog.WriteAsync(Guid.NewGuid().ToString("N"), SecurityAuditSource.Web, actor.UserId, guild, channel,
                SecurityAuditAction.YamlDownload, SecurityAuditOutcome.Succeeded);
            return Results.File(archive, "application/zip", Path.GetFileName(archive));
        });
        app.MapPost(route + "/{action}", async (string guild, string channel, string token, string action, HttpRequest request) =>
        {
            var actor = await Actor(guild, channel, token);
            if (actor == null) return Results.NotFound();
            try
            {
                if (!request.HasFormContentType) return Results.BadRequest(new { message = Resource.PrepInvalidSettings });
                var form = await request.ReadFormAsync();
                var webHostUserId = form["webHostUserId"].FirstOrDefault();
                var expectedRoom = form["preparationId"].FirstOrDefault();
                if ((!string.IsNullOrWhiteSpace(webHostUserId) || action is "save-webhost" or "clear-webhost") && !Guid.TryParseExact(expectedRoom, "N", out _))
                    throw new PreparationException(Resource.PrepNotFound);
                await using var audit = await SecurityAuditScope.StartAsync(SecurityAuditSource.Web, actor.UserId, guild, channel,
                    action == "upload" ? SecurityAuditAction.YamlUpload : action == "remove" ? SecurityAuditAction.YamlDelete :
                    action is "generate" or "test" ? SecurityAuditAction.Generation : SecurityAuditAction.RoomSettingsUpdate);
                string message;
                if (action == "upload")
                {
                    if (form.Files.Count is < 1 or > 20) throw new PreparationException(Resource.PrepTooManyFiles);
                    var uploads = new List<PreparationYamlUpload>();
                    foreach (var file in form.Files)
                    {
                        var limit = Path.GetExtension(file.FileName).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                            ? PreparationUploadReader.MaximumZipBytes : PreparationService.MaximumYamlBytes;
                        if (file.Length <= 0 || file.Length > limit) throw new PreparationException(limit == PreparationUploadReader.MaximumZipBytes
                            ? Resource.ResourceManager.GetString("PrepInvalidYamlZip")! : Resource.PrepInvalidYaml);
                        await using var stream = file.OpenReadStream();
                        uploads.AddRange(await PreparationUploadReader.ReadAsync(file.FileName, stream));
                        if (uploads.Count > 20) throw new PreparationException(Resource.PrepTooManyFiles);
                    }
                    message = await service.UploadBatchAsync(guild, channel, actor.UserId, uploads);
                }
                else if (action == "filter")
                {
                    await service.SetNotificationFilterAsync(guild,channel,actor.UserId,
                        form["game"].FirstOrDefault() ?? "",form["filter"].FirstOrDefault());
                    message = Resource.ResourceManager.GetString("WebNotificationFilterSaved")!;
                }
                else if (action == "remove")
                {
                    await service.RemoveFileAsync(guild, channel, actor.UserId, form["fileId"].FirstOrDefault() ?? "");
                    message = Resource.PrepSaved;
                }
                else if (action == "save-webhost")
                {
                    await service.SaveWebHostSessionAsync(guild, channel, actor.UserId, webHostUserId, expectedRoom,
                        actor.User.Nickname ?? actor.User.Username);
                    message = Resource.PrepSaved;
                }
                else if (action == "clear-webhost")
                {
                    await service.ClearWebHostSessionAsync(guild, channel, actor.UserId, expectedRoom);
                    message = Resource.PrepWebHostSessionRemoved;
                }
                else if (action == "schedule")
                {
                    if (!form.ContainsKey("deadline"))
                        throw new PreparationException(Resource.PrepInvalidSettings);
                    var deadline = PreparationService.ParseTimerDeadline(form["deadline"].FirstOrDefault());
                    if (deadline != null && (await service.GetAsync(guild, channel))?.Hosting == null)
                        await service.SaveWebHostSessionAsync(guild, channel, actor.UserId, webHostUserId, expectedRoom,
                            actor.User.Nickname ?? actor.User.Username);
                    await service.ScheduleAsync(guild,channel,actor.UserId,deadline,form["skipBalancing"].FirstOrDefault()=="true",
                        webHostUserId, expectedRoom, actor.User.Nickname ?? actor.User.Username);
                    message = deadline == null ? Resource.PrepSaved :
                        string.Format(Resource.PrepTimerSavedUtc, PreparationService.FormatTimerDeadline(deadline));
                }
                else if (action == "generate" || action == "test")
                {
                    if (action == "generate" && (await service.GetAsync(guild, channel))?.Hosting == null)
                        await service.SaveWebHostSessionAsync(guild, channel, actor.UserId, webHostUserId, expectedRoom,
                            actor.User.Nickname ?? actor.User.Username);
                    await service.GenerateAsync(guild, channel, actor.UserId,
                        form["skipBalancing"].FirstOrDefault() == "true", testOnly:action == "test",
                        webHostUserId:webHostUserId, expectedRoom:expectedRoom, actorDisplayName:actor.User.Nickname ?? actor.User.Username);
                    message = Resource.PrepQueued;
                }
                else if (action == "invite")
                {
                    await PreparationDiscord.InviteAsync(guild, channel, actor.UserId, form["userId"].FirstOrDefault() ?? "");
                    message = Resource.PrepSaved;
                }
                else if (action == "remind")
                {
                    await PreparationDiscord.RemindAsync(guild, channel, actor.UserId);
                    message = Resource.PrepSaved;
                }
                else if (action == "deliver")
                {
                    await PreparationDiscord.RetryDeliveryAsync(guild, channel, actor.UserId, webHostUserId, expectedRoom);
                    message = Resource.PrepSaved;
                }
                else if (action == "manual-delivery")
                {
                    await service.FinishHostingManuallyAsync(guild,channel,actor.UserId);
                    message = Resource.PrepSaved;
                }
                else message = await service.ApplyActionAsync(guild, channel, actor.UserId, actor.User.Nickname ?? actor.User.Username, action);
                audit.Succeed();
                return Results.Ok(new { message });
            }
            catch (PreparationException error) { return Results.BadRequest(new { message = error.Message }); }
            catch { return Results.Problem(Resource.PrepGenerationFailed, statusCode:500); }
        });
    }
}
