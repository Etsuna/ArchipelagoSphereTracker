using System.Globalization;
using System.Text.Json;
using System.Data.SQLite;
using ArchipelagoSphereTracker.src.Resources;

public sealed partial class PreparationService
{
    private static async Task<bool> ResolveManagerAsync(string guild, string channel, string user)
    {
        if (!ulong.TryParse(user, out var id)) return false;
        var context = await AstAuthorizationService.CreateDiscordContextAsync(guild, channel, id);
        return context != null && AstAuthorizationService.CanUseArchipelagoTools(context) &&
            AstAuthorizationService.IsAllowed(AstAuthorizationLevel.GuildManager, context);
    }

    public async Task<bool> CanManageAsync(string guild, string channel, string actor)
    {
        var room = await GetAsync(guild, channel);
        return room != null && (room.OwnerId == actor || await _manager(guild, channel, actor));
    }

    private async Task MutateManagedAsync(string guild, string channel, string actor,
        Func<SQLiteConnection,PreparationRoom,Task> work, bool notify = true, string? expectedRoom = null)
    {
        var original = await GetAsync(guild, channel) ?? throw new PreparationException(Resource.PrepNotFound);
        if (expectedRoom != null && original.Id != expectedRoom) throw new PreparationException(Resource.PrepNotFound);
        // Resolve live permissions before taking the SQLite writer. Never turn an
        // authorization for an old preparation into permission on its replacement.
        var manager = original.OwnerId != actor && await _manager(guild, channel, actor);
        await Db.WriteAsync(async connection => {
            var current = await LoadAsync(connection,guild,channel) ?? throw new PreparationException(Resource.PrepNotFound);
            if (current.Id != original.Id) throw new PreparationException(Resource.PrepNotFound);
            if (current.OwnerId != actor && !manager) throw new PreparationException(Resource.PrepOwnerOnly);
            await work(connection, current);
        });
        if (notify) await NotifyAsync(guild,channel);
    }

    private static int ReminderStage(TimeSpan remaining) => remaining <= TimeSpan.FromHours(1) ? 3 :
        remaining <= TimeSpan.FromHours(6) ? 2 : remaining <= TimeSpan.FromHours(24) ? 1 : 0;

    public static DateTimeOffset? ParseTimerDeadline(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        // Browsers submit an explicit UTC instant; keep accepting legacy UTC inputs.
        if (!DateTimeOffset.TryParseExact(input.Trim(),
            ["yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
             "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mmzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deadline))
            throw new PreparationException(Text("PrepTimerInvalid"));
        return deadline;
    }

    public static string FormatTimerDeadline(DateTimeOffset? deadline)
        => deadline?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";

    private void ValidateTimerDeadline(DateTimeOffset? deadline)
    {
        var now = _clock.GetUtcNow();
        if (deadline != null && (deadline <= now || deadline > now.AddDays(30)))
            throw new PreparationException(Text("PrepTimerInvalid"));
    }

    public async Task ScheduleAsync(string guild, string channel, string actor, DateTimeOffset? deadline, bool skipBalancing = false,
        string? webHostUserId = null, string? expectedRoom = null, string? actorDisplayName = null)
    {
        PreparationRoom? changed = null;
        DateTimeOffset? previousDeadline = null;
        await MutateManagedAsync(guild, channel, actor, async (connection, room) => {
            if (!room.CanEdit) throw new PreparationException(Resource.PrepLocked);
            ValidateTimerDeadline(deadline);
            previousDeadline = room.Schedule is { State: "Scheduled" } schedule ? schedule.Deadline : null;
            if (deadline == null)
            {
                await Execute(connection, "DELETE FROM PreparationSchedules WHERE PreparationId=@id", ("@id",room.Id));
            }
            else
            {
                if (room.NeedsWebHostSession) await SaveHostingCredentialAsync(connection, room, webHostUserId, actor, actorDisplayName);
                await SaveScheduleAsync(connection, room.Id, deadline.Value, skipBalancing);
            }
            if (deadline != null && previousDeadline != deadline)
                changed = await LoadAsync(connection, guild, channel);
        }, expectedRoom:expectedRoom);
        if (changed != null) await PublishScheduleChangedAsync(changed, previousDeadline);
    }

    private async Task PublishScheduleChangedAsync(PreparationRoom room, DateTimeOffset? previousDeadline)
    {
        if (ScheduleChanged == null) return;
        foreach (Func<PreparationRoom, DateTimeOffset?, Task> handler in ScheduleChanged.GetInvocationList())
            try { await handler(room, previousDeadline); }
            catch (Exception error) { Console.WriteLine($"[Preparation] Schedule notice failed ({error.GetType().Name})."); }
    }

    private Task SaveScheduleAsync(SQLiteConnection connection, string roomId, DateTimeOffset deadline, bool skipBalancing)
    {
        ValidateTimerDeadline(deadline);
        deadline = deadline.ToUniversalTime();
        var duration = deadline - _clock.GetUtcNow();
        return Execute(connection, """
            INSERT INTO PreparationSchedules(PreparationId,DeadlineUtc,State,SkipBalancing,ReminderStage)
            VALUES(@id,@due,'Scheduled',@skip,@stage)
            ON CONFLICT(PreparationId) DO UPDATE SET DeadlineUtc=@due,State='Scheduled',SkipBalancing=@skip,
                ReminderStage=CASE WHEN PreparationSchedules.State='Scheduled' AND PreparationSchedules.DeadlineUtc=@due
                    THEN PreparationSchedules.ReminderStage ELSE @stage END,ExcludedJson='[]'
            """, ("@id",roomId), ("@due",deadline.ToString("O")),
            ("@skip",skipBalancing ? 1 : 0), ("@stage",ReminderStage(duration)));
    }

    /// <summary>Persist each reminder/claim before Discord or process work. A timer
    /// never blindly retries generation after a failure or an interrupted process.</summary>
    public async Task RunSchedulesOnceAsync(Func<PreparationRoom,IReadOnlyList<PreparationReminder>,bool,Task> send,
        CancellationToken ct = default)
    {
        var rooms = new List<(string Guild,string Channel)>();
        await using (var connection = await Db.OpenReadAsync())
        {
            using var query = Query(connection, """
                SELECT room.GuildId,room.ChannelId FROM PreparationSchedules schedule
                JOIN RoomPreparations room ON room.Id=schedule.PreparationId
                WHERE schedule.State='Scheduled' AND room.State IN ('Open','Closed')
                ORDER BY schedule.DeadlineUtc
                """);
            using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rooms.Add((reader.GetString(0),reader.GetString(1)));
        }
        foreach (var (guild, channel) in rooms)
        {
            ct.ThrowIfCancellationRequested();
            PreparationRoom? notice = null, frozen = null;
            IReadOnlyList<PreparationReminder> users = [];
            string? run = null;
            var due = false;
            try
            {
                await Db.WriteAsync(async connection => {
                    var room = await LoadAsync(connection, guild, channel);
                    if (room is not { CanEdit: true, Schedule.State: "Scheduled" }) return;
                    var remaining = room.Schedule.Deadline - _clock.GetUtcNow();
                    due = remaining <= TimeSpan.Zero;
                    if (!due)
                    {
                        var stage = ReminderStage(remaining);
                        if (stage <= room.Schedule.ReminderStage) return;
                        users = room.Participants.Where(player => !room.Files.Any(file => file.UserId==player.UserId) ||
                                room.Files.Any(file => file.UserId==player.UserId && file.Validation!="Valid"))
                            .Select(player => new PreparationReminder(player.UserId,room.Files.Any(file => file.UserId==player.UserId))).ToArray();
                        if (users.Count > 0)
                        {
                            using var cooldown = Query(connection,"SELECT LastSentAtUtc FROM PreparationReminders WHERE PreparationId=@id",("@id",room.Id));
                            var last = (await cooldown.ExecuteScalarAsync())?.ToString();
                            if (DateTimeOffset.TryParse(last,CultureInfo.InvariantCulture,out var timestamp) && timestamp > _clock.GetUtcNow().AddMinutes(-5)) return;
                            await Execute(connection,"INSERT OR REPLACE INTO PreparationReminders(PreparationId,LastSentAtUtc) VALUES(@id,@now)",
                                ("@id",room.Id),("@now",_clock.GetUtcNow().ToString("O")));
                            notice = room;
                        }
                        // A cooldown defers the reminder; it must not consume this
                        // threshold, otherwise later ticks will never send it.
                        await Execute(connection, "UPDATE PreparationSchedules SET ReminderStage=@stage WHERE PreparationId=@id", ("@stage",stage),("@id",room.Id));
                        return;
                    }
                    // Close and claim in the same write transaction: no late join or
                    // edit can slip between registration closure and the frozen input.
                    if (room.State == PreparationState.Open)
                    {
                        await Execute(connection, "UPDATE RoomPreparations SET State='Closed' WHERE Id=@id", ("@id", room.Id));
                        room = room with { State = PreparationState.Closed };
                    }
                    var selected = SelectGenerationInputs(room);
                    var included = selected.Participants.Select(player => player.UserId).ToHashSet(StringComparer.Ordinal);
                    users = room.Participants.Where(player => !included.Contains(player.UserId))
                        .Select(player => new PreparationReminder(player.UserId,room.Files.Any(file => file.UserId==player.UserId))).ToArray();
                    await RemoveUnvalidatedGenerationFilesAsync(connection, room);
                    room = room with { Files = selected.Files };
                    string? failure = null;
                    if (selected.Participants.Count == 0) failure = Text("PrepTimerEmpty");
                    else if (room.NeedsWebHostSession && await ReadHostingSessionAsync(connection, room) == null)
                        failure = Resource.PrepWebHostTimerMissingSession;
                    await Execute(connection, "UPDATE PreparationSchedules SET State=@state,ExcludedJson=@excluded WHERE PreparationId=@id",
                        ("@state",failure != null ? "Failed" : "Started"),("@excluded",JsonSerializer.Serialize(users)),("@id",room.Id));
                    if (failure != null)
                    {
                        await Execute(connection, "UPDATE RoomPreparations SET State='Closed',LastError=@error WHERE Id=@id", ("@error",failure),("@id",room.Id));
                        notice = room with { State=PreparationState.Closed, LastError=failure, Schedule=room.Schedule with { State="Failed" } };
                        return;
                    }
                    run = Guid.NewGuid().ToString("N");
                    frozen = selected with { State=PreparationState.Validating, RunId=run,
                        LastError=null, Schedule=room.Schedule with { State="Started" } };
                    await Execute(connection, """
                        INSERT INTO PreparationRuns(Id,PreparationId,SnapshotJson,State,CreatedAtUtc)
                        VALUES(@run,@id,@snapshot,'Validating',@now)
                        """, ("@run",run),("@id",room.Id),("@snapshot",JsonSerializer.Serialize(frozen.Files)),("@now",_clock.GetUtcNow().ToString("O")));
                    await Execute(connection, "UPDATE RoomPreparations SET State='Validating',RunId=@run,LastError=NULL WHERE Id=@id", ("@run",run),("@id",room.Id));
                    notice = frozen;
                });
                if (notice != null)
                {
                    // Start the durably claimed generation before any Discord I/O.
                    if (frozen != null && run != null)
                    {
                        var job = run;
                        var input = frozen;
                        Launch(job, () => RunGenerationAsync(input, job, input.Schedule!.SkipBalancing, false));
                    }
                    try { await send(notice, users, due).WaitAsync(TimeSpan.FromSeconds(30),ct); }
                    catch (Exception error) { Console.WriteLine($"[Preparation] Scheduled notice failed ({error.GetType().Name})."); }
                    await NotifyAsync(guild, channel);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { Console.WriteLine($"[Preparation] Timer processing failed ({error.GetType().Name})."); }
        }
    }
}
