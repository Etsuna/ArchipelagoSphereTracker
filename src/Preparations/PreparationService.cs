using System.Collections.Concurrent;
using System.Data.SQLite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArchipelagoSphereTracker.src.Resources;
using Microsoft.AspNetCore.DataProtection;
using YamlDotNet.RepresentationModel;

public sealed partial class PreparationService
{
    public static PreparationService Instance { get; } = new(new PreparationGenerator(),
        Path.Combine(Declare.BasePath, "data", "room-preparations"));
    private readonly IPreparationGenerator _generator;
    private readonly string _root;
    private readonly Lazy<IDataProtector> _hostingProtector;
    private readonly TimeProvider _clock;
    private readonly Func<string,string,string,Task<bool>> _manager;
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly SemaphoreSlim _deliveryGate = new(1, 1);
    private readonly SemaphoreSlim _reminderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> _jobs = new();
    private readonly ConcurrentDictionary<string, byte> _validatingFiles = new();
    public bool IsValidating(string fileId) => _validatingFiles.ContainsKey(fileId);
    public event Func<string, string, Task>? Changed;
    public event Func<PreparationRoom, bool, Task>? Removed;
    public event Func<PreparationRoom, Task>? RegistrationsClosed;
    public event Func<PreparationRoom, Task>? EveryoneReady;
    public event Func<PreparationRoom, DateTimeOffset?, Task>? ScheduleChanged;
    public const int MaximumYamlBytes = 1024 * 1024;

    public PreparationService(IPreparationGenerator generator, string root, TimeProvider? clock = null,
        Func<string,string,string,Task<bool>>? manager = null)
    {
        _generator = generator;
        _root = Path.GetFullPath(root);
        _hostingProtector = new(() => CreateHostingProtector(_root));
        _clock = clock ?? TimeProvider.System;
        _manager = manager ?? ResolveManagerAsync;
    }

    private static SQLiteCommand Query(SQLiteConnection connection, string sql, params (string, object?)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    private static async Task Execute(SQLiteConnection connection, string sql, params (string, object?)[] values)
    {
        using var command = Query(connection, sql, values);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task<PreparationRoom?> GetAsync(string guildId, string channelId)
    {
        await using var connection = await Db.OpenReadAsync().ConfigureAwait(false);
        return await LoadAsync(connection, guildId, channelId).ConfigureAwait(false);
    }

    private static async Task<PreparationRoom?> LoadAsync(SQLiteConnection connection, string guildId, string channelId)
    {
        using var query = Query(connection, """
            SELECT room.*, preferences.TrackInThread
            FROM RoomPreparations room
            LEFT JOIN PreparationTrackingPreferences preferences ON preferences.PreparationId=room.Id
            WHERE room.GuildId=@g AND room.ChannelId=@c
            """, ("@g", guildId), ("@c", channelId));
        PreparationRoom room;
        using (var reader = await query.ExecuteReaderAsync().ConfigureAwait(false))
        {
            if (!await reader.ReadAsync().ConfigureAwait(false)) return null;
            string Text(string key) => reader[key]?.ToString() ?? string.Empty;
            string? Nullable(string key) => reader[key] is DBNull ? null : Text(key);
            room = new(Text("Id"), guildId, Text("ParentChannelId"), channelId, Text("OwnerId"), Text("Title"),
                Convert.ToInt32(reader["IsPrivate"]) != 0, Convert.ToInt32(reader["MaximumPlayers"]),
                Enum.Parse<PreparationState>(Text("State")), Nullable("MessageId"), Nullable("RunId"), Nullable("ZipPath"),
                Nullable("TrackingChannelId"), Nullable("LastError"), [], [])
            {
                TrackInThread = reader["TrackInThread"] is DBNull ? null : Convert.ToInt32(reader["TrackInThread"]) != 0
            };
        }
        var participants = new List<PreparationParticipant>();
        using (var command = Query(connection, "SELECT * FROM PreparationParticipants WHERE PreparationId=@id ORDER BY UserId", ("@id", room.Id)))
        using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
            while (await reader.ReadAsync().ConfigureAwait(false))
                participants.Add(new(reader["UserId"].ToString()!, reader["DisplayName"].ToString()!, Convert.ToInt32(reader["Ready"]) != 0));
        var filters = new Dictionary<string,Dictionary<string,string>>(StringComparer.Ordinal);
        using (var command = Query(connection, "SELECT UserId,Game,Flag FROM PreparationNotificationFilters WHERE PreparationId=@id", ("@id",room.Id)))
        using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                var user = reader.GetString(0);
                if (!filters.TryGetValue(user, out var games)) filters[user] = games = new(StringComparer.Ordinal);
                games[reader.GetString(1)] = reader.GetString(2);
            }
        participants = participants.Select(player => filters.TryGetValue(player.UserId, out var games)
            ? player with { NotificationFilters=games } : player).ToList();
        var files = new List<PreparationFile>();
        using (var command = Query(connection, "SELECT * FROM PreparationFiles WHERE PreparationId=@id ORDER BY UserId,FileName", ("@id", room.Id)))
        using (var reader = await command.ExecuteReaderAsync().ConfigureAwait(false))
            while (await reader.ReadAsync().ConfigureAwait(false))
                files.Add(new(reader["Id"].ToString()!, reader["UserId"].ToString()!, reader["FileName"].ToString()!,
                    reader["Content"].ToString()!, reader["Hash"].ToString()!, reader["Validation"].ToString()!,
                    reader["Error"] is DBNull ? null : reader["Error"].ToString(),
                    JsonSerializer.Deserialize<List<PreparationSlot>>(reader["SlotsJson"].ToString()!) ?? []));
        string? lastRunStatus = null;
        if (room.RunId != null)
        {
            using var run = Query(connection, "SELECT State FROM PreparationRuns WHERE Id=@run", ("@run", room.RunId));
            lastRunStatus = (await run.ExecuteScalarAsync())?.ToString();
        }
        using var scheduleQuery = Query(connection, "SELECT DeadlineUtc,State,SkipBalancing,ReminderStage FROM PreparationSchedules WHERE PreparationId=@id", ("@id",room.Id));
        using var scheduleReader = await scheduleQuery.ExecuteReaderAsync();
        var schedule = await scheduleReader.ReadAsync() ? new PreparationSchedule(DateTimeOffset.Parse(scheduleReader.GetString(0), CultureInfo.InvariantCulture),
            scheduleReader.GetString(1), scheduleReader.GetInt32(2) != 0, scheduleReader.GetInt32(3)) : null;
        scheduleReader.Close();
        using var hostQuery = Query(connection, """
            SELECT Origin,Attempted,RoomUrl,SlotOwnersJson,FinishManually,SeedId,UploadStarted
            FROM PreparationHosting WHERE PreparationId=@id
            """, ("@id",room.Id));
        using var hostReader = await hostQuery.ExecuteReaderAsync();
        var hosting = await hostReader.ReadAsync() ? new PreparationHosting(hostReader.GetString(0), hostReader.GetInt32(1) != 0,
            hostReader.IsDBNull(2) ? null : hostReader.GetString(2),
            JsonSerializer.Deserialize<Dictionary<int,string>>(hostReader.GetString(3)) ?? [],hostReader.GetInt32(4) != 0,
            hostReader.IsDBNull(5) ? null : hostReader.GetString(5),hostReader.GetInt32(6) != 0) : null;
        hostReader.Close();
        using var credentialQuery = Query(connection, """
            SELECT owner.UserId,owner.DisplayName FROM PreparationHostingCredentials credential
            LEFT JOIN PreparationHostingCredentialOwners owner ON owner.PreparationId=credential.PreparationId
            WHERE credential.PreparationId=@id
            """, ("@id", room.Id));
        using var credentialReader = await credentialQuery.ExecuteReaderAsync();
        var credential = await credentialReader.ReadAsync() ? new PreparationHostingCredential(
            credentialReader.IsDBNull(0) ? null : credentialReader.GetString(0),
            credentialReader.IsDBNull(1) ? null : credentialReader.GetString(1)) : null;
        return room with { Participants = participants, Files = files, LastRunStatus = lastRunStatus, Schedule = schedule, Hosting = hosting, HostingCredential = credential };
    }

    public async Task<PreparationRoom> CreateAsync(string guild, string parent, string channel, string owner, string title, bool isPrivate,
        int maximumPlayers = 200, DateTimeOffset? timerDeadline = null, string? webHost = null, bool? trackInThread = null)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 80 || maximumPlayers is < 1 or > 200) throw new PreparationException(Resource.PrepInvalidSettings);
        ValidateTimerDeadline(timerDeadline);
        var origin = PreparationWebHost.ParseOrigin(webHost);
        if (origin != null && timerDeadline != null)
            throw new PreparationException(Resource.PrepWebHostScheduleAfterCreation);
        var id = Guid.NewGuid().ToString("N");
        await Db.WriteAsync(async connection =>
        {
            if (await LoadAsync(connection, guild, channel) != null) throw new PreparationException(Resource.PrepAlreadyExists);
            await Execute(connection, """
                INSERT INTO RoomPreparations(Id,GuildId,ParentChannelId,ChannelId,OwnerId,Title,IsPrivate,MaximumPlayers,State,CreatedAtUtc)
                VALUES(@id,@g,@p,@c,@o,@t,@private,@max,'Open',@now)
                """, ("@id", id), ("@g", guild), ("@p", parent), ("@c", channel),
                ("@o", owner), ("@t", title), ("@private", isPrivate ? 1 : 0), ("@max", maximumPlayers),
                ("@now", DateTimeOffset.UtcNow.ToString("O")));
            if (timerDeadline != null) await SaveScheduleAsync(connection, id, timerDeadline.Value, false);
            if (origin != null)
                await Execute(connection, "INSERT INTO PreparationHosting(PreparationId,Origin) VALUES(@id,@origin)",
                    ("@id",id),("@origin",origin.AbsoluteUri));
            if (trackInThread is { } useThread)
                await Execute(connection, "INSERT INTO PreparationTrackingPreferences(PreparationId,TrackInThread) VALUES(@id,@thread)",
                    ("@id",id),("@thread",useThread ? 1 : 0));
        });
        var created = (await GetAsync(guild, channel))!;
        if (created.Schedule != null)
        {
            await NotifyAsync(guild, channel);
            await PublishScheduleChangedAsync(created, null);
        }
        return created;
    }

    private void Editable(PreparationRoom room)
    {
        if (!room.CanEdit) throw new PreparationException(Resource.PrepLocked);
        if (room.Schedule is { State: "Scheduled" } schedule && schedule.Deadline <= _clock.GetUtcNow())
            throw new PreparationException(Text("PrepDeadlineReached"));
    }
    private static void Participant(PreparationRoom room, string actor)
    {
        if (!room.Participants.Any(player => player.UserId == actor)) throw new PreparationException(Resource.PrepJoinFirst);
    }

    private async Task MutateAsync(string guild, string channel, Func<SQLiteConnection, PreparationRoom, Task> work, bool notify = true)
    {
        await Db.WriteAsync(async connection =>
        {
            var room = await LoadAsync(connection, guild, channel) ?? throw new PreparationException(Resource.PrepNotFound);
            await work(connection, room);
        });
        if (notify) await NotifyAsync(guild, channel);
    }

    public Task JoinAsync(string guild, string channel, string actor, string name) => MutateAsync(guild, channel, async (connection, room) =>
    {
        Editable(room);
        if (room.Participants.Any(player => player.UserId == actor)) return;
        if (room.State != PreparationState.Open) throw new PreparationException(Resource.PrepRegistrationsClosed);
        if (room.Participants.Count >= room.MaximumPlayers) throw new PreparationException(Resource.PrepFull);
        await Execute(connection, "INSERT INTO PreparationParticipants(PreparationId,UserId,DisplayName,Ready) VALUES(@id,@u,@n,0)",
            ("@id", room.Id), ("@u", actor), ("@n", name[..Math.Min(name.Length, 100)]));
    });

    public Task LeaveAsync(string guild, string channel, string actor) => MutateAsync(guild, channel, async (connection, room) =>
    {
        Editable(room);
        await Execute(connection, "DELETE FROM PreparationParticipants WHERE PreparationId=@id AND UserId=@u", ("@id", room.Id), ("@u", actor));
        await InvalidateTestAsync(connection, room.Id);
    });

    public Task ReadyAsync(string guild, string channel, string actor, bool ready) => MutateAsync(guild, channel, async (connection, room) =>
    {
        Editable(room); Participant(room, actor);
        var files = room.Files.Where(file => file.UserId == actor).ToList();
        if (ready && (files.Count == 0 || files.Any(file => file.Validation != "Valid")))
            throw new PreparationException(Resource.PrepNeedValidYaml);
        await Execute(connection, "UPDATE PreparationParticipants SET Ready=@ready WHERE PreparationId=@id AND UserId=@u",
            ("@ready", ready ? 1 : 0), ("@id", room.Id), ("@u", actor));
    });

    public async Task SetStateAsync(string guild, string channel, string actor, PreparationState state)
    {
        string? closedId = null;
        await MutateManagedAsync(guild, channel, actor, async (connection, room) => {
        if (!room.CanEdit) throw new PreparationException(Resource.PrepLocked);
        if (state is not (PreparationState.Open or PreparationState.Closed or PreparationState.Cancelled))
            throw new PreparationException(Resource.PrepInvalidSettings);
        await Execute(connection, "UPDATE RoomPreparations SET State=@state,LastError=NULL WHERE Id=@id", ("@state", state.ToString()), ("@id", room.Id));
        if (room.State == PreparationState.Open && state == PreparationState.Closed) closedId = room.Id;
        });
        if (closedId != null && RegistrationsClosed != null &&
            await GetAsync(guild, channel) is { State: PreparationState.Closed } closed && closed.Id == closedId)
            await PublishNoticeAsync(RegistrationsClosed, closed);
        if (state == PreparationState.Cancelled)
        {
            await _deliveryGate.WaitAsync();
            try
            {
                var room = await GetAsync(guild, channel);
                if (room?.State == PreparationState.Cancelled) await PurgeAsync(room, true);
            }
            finally { _deliveryGate.Release(); }
        }
    }

    public Task RemoveFileAsync(string guild, string channel, string actor, string fileId) => MutateAsync(guild, channel, async (connection, room) =>
    {
        Editable(room); Participant(room, actor);
        if (!room.Files.Any(file => file.Id == fileId && file.UserId == actor)) throw new PreparationException(Resource.PrepFileNotFound);
        await Execute(connection, "DELETE FROM PreparationFiles WHERE Id=@f AND PreparationId=@id AND UserId=@u", ("@f", fileId), ("@id", room.Id), ("@u", actor));
        await InvalidateTestAsync(connection, room.Id);
        await Execute(connection, "UPDATE PreparationParticipants SET Ready=0 WHERE PreparationId=@id AND UserId=@u", ("@id", room.Id), ("@u", actor));
    });

    public static async Task<string> ReadYamlAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (memory.Length + read > MaximumYamlBytes) throw new PreparationException(Resource.PrepInvalidYaml);
            await memory.WriteAsync(buffer.AsMemory(0, read));
        }
        try
        {
            var content = new UTF8Encoding(false, true).GetString(memory.ToArray()).TrimStart('\uFEFF');
            if (content.Contains('\0')) throw new PreparationException(Resource.PrepInvalidYaml);
            return content;
        }
        catch (DecoderFallbackException) { throw new PreparationException(Resource.PrepInvalidYaml); }
    }

    private static Task InvalidateTestAsync(SQLiteConnection connection, string roomId) =>
        Execute(connection, "UPDATE RoomPreparations SET RunId=NULL,LastError=NULL WHERE Id=@id", ("@id", roomId));

    public static IReadOnlyList<PreparationSlot> ParseSlots(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaximumYamlBytes) throw new PreparationException(Resource.PrepInvalidYaml);
        try
        {
            var parser = new YamlDotNet.Core.Parser(new StringReader(content));
            var depth = 0;
            var nodes = 0;
            while (parser.MoveNext())
            {
                if (++nodes > 100000) throw new PreparationException(Resource.PrepInvalidYaml);
                if (parser.Current is YamlDotNet.Core.Events.MappingStart or YamlDotNet.Core.Events.SequenceStart)
                    if (++depth > 64) throw new PreparationException(Resource.PrepInvalidYaml);
                if (parser.Current is YamlDotNet.Core.Events.MappingEnd or YamlDotNet.Core.Events.SequenceEnd) depth--;
            }
            var yaml = new YamlStream();
            yaml.Load(new StringReader(content));
            if (yaml.Documents.Count is < 1 or > 20) throw new PreparationException(Resource.PrepInvalidYaml);
            string Label(YamlNode? node, string fallback) => node switch
            {
                YamlScalarNode scalar when !string.IsNullOrWhiteSpace(scalar.Value) => scalar.Value[..Math.Min(scalar.Value.Length, 160)],
                YamlMappingNode mapping when mapping.Children.Count > 0 => string.Join(" / ", mapping.Children.Keys.OfType<YamlScalarNode>().Take(5).Select(key => key.Value)),
                _ => fallback
            };
            return yaml.Documents.Select((document, index) =>
            {
                if (document.RootNode is not YamlMappingNode mapping || !mapping.Children.TryGetValue(new YamlScalarNode("game"), out var game))
                    throw new PreparationException(Resource.PrepInvalidYaml);
                mapping.Children.TryGetValue(new YamlScalarNode("name"), out var name);
                return new PreparationSlot(Label(name, string.Format(Resource.PrepDefaultSlot, index + 1)), Label(game, "?"))
                {
                    Games = game switch
                    {
                        YamlScalarNode scalar when !string.IsNullOrWhiteSpace(scalar.Value) => [scalar.Value],
                        YamlMappingNode choices => choices.Children.Keys.OfType<YamlScalarNode>()
                            .Select(key => key.Value).Where(value => !string.IsNullOrWhiteSpace(value))
                            .Select(value => value!).Distinct(StringComparer.Ordinal).ToArray(),
                        _ => []
                    }
                };
            }).ToArray();
        }
        catch (YamlDotNet.Core.YamlException) { throw new PreparationException(Resource.PrepInvalidYaml); }
        catch (ArgumentException) { throw new PreparationException(Resource.PrepInvalidYaml); }
    }

    public async Task<string> UploadStreamAsync(string guild, string channel, string actor, string fileName, Stream stream)
    {
        return await UploadBatchAsync(guild, channel, actor, await PreparationUploadReader.ReadAsync(fileName, stream));
    }

    public async Task UploadAsync(string guild, string channel, string actor, string fileName, string content)
    {
        await UploadBatchAsync(guild, channel, actor, [new(fileName, content)]);
    }

    public async Task<string> UploadBatchAsync(string guild, string channel, string actor, IReadOnlyList<PreparationYamlUpload> uploads)
    {
        if (uploads.Count is < 1 or > 20 || _jobs.Count + uploads.Count > 200) throw new PreparationException(Resource.PrepTooManyFiles);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PreparationFile>();
        foreach (var upload in uploads)
        {
            if (!FileUploadSecurity.TryGetSafeFileName(upload.FileName, [".yaml", ".yml"], out _) || !names.Add(upload.FileName))
                throw new PreparationException(Resource.ResourceManager.GetString("PrepDuplicateYamlNames")!);
            IReadOnlyList<PreparationSlot> slots;
            try { slots = ParseSlots(upload.Content); }
            catch (PreparationException error) { throw new PreparationException(upload.FileName + " : " + error.Message); }
            candidates.Add(new(Guid.NewGuid().ToString("N"), actor, upload.FileName, upload.Content,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(upload.Content))), "Pending", null, slots));
        }
        await MutateAsync(guild, channel, async (connection, room) =>
        {
            Editable(room); Participant(room, actor);
            var replacements = candidates.Select(file => file.FileName).ToHashSet(StringComparer.Ordinal);
            var retained = room.Files.Where(file => file.UserId != actor || !replacements.Contains(file.FileName)).ToArray();
            if (retained.Count(file => file.UserId == actor) + candidates.Count > 20 ||
                retained.Sum(file => file.Slots.Count) + candidates.Sum(file => file.Slots.Count) > 200 ||
                retained.Sum(file => (long)Encoding.UTF8.GetByteCount(file.Content)) + candidates.Sum(file => (long)Encoding.UTF8.GetByteCount(file.Content)) > 16 * 1024 * 1024)
                throw new PreparationException(Resource.PrepTooManyFiles);
            await InvalidateTestAsync(connection, room.Id);
            foreach (var file in candidates)
            {
                await Execute(connection, "DELETE FROM PreparationFiles WHERE PreparationId=@id AND UserId=@u AND FileName=@name",
                    ("@id", room.Id), ("@u", actor), ("@name", file.FileName));
                await Execute(connection, """
                    INSERT INTO PreparationFiles(Id,PreparationId,UserId,FileName,Content,Hash,Validation,SlotsJson)
                    VALUES(@f,@id,@u,@name,@content,@hash,'Pending',@slots)
                    """, ("@f", file.Id), ("@id", room.Id), ("@u", actor), ("@name", file.FileName), ("@content", file.Content),
                    ("@hash", file.Hash), ("@slots", JsonSerializer.Serialize(file.Slots)));
            }
            await Execute(connection, "UPDATE PreparationParticipants SET Ready=0 WHERE PreparationId=@id AND UserId=@u", ("@id", room.Id), ("@u", actor));
        });
        foreach (var file in candidates) Launch(file.Id, () => ValidateFileAsync(guild, channel, file.Id, file.Hash));
        return candidates.Count == 1 ? string.Format(Text("PrepYamlReceived"), candidates[0].FileName) :
            string.Format(Text("PrepYamlsReceived"), candidates.Count);
    }

    private void Launch(string key, Func<Task> action)
    {
        var task = Task.Run(action);
        _jobs[key] = task;
        _ = task.ContinueWith(completed => { _jobs.TryRemove(key, out _); _ = completed.Exception; }, TaskScheduler.Default);
    }
    public async Task WaitForJobsAsync() { while (!_jobs.IsEmpty) await Task.WhenAll(_jobs.Values.ToArray()); }

    private string JobDirectory(string roomId, string jobId) => Path.Combine(_root,
        Guid.ParseExact(roomId, "N").ToString("N"), Guid.ParseExact(jobId, "N").ToString("N"));
    private static async Task WriteInputAsync(string directory, IReadOnlyList<PreparationFile> files)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in files)
            await File.WriteAllTextAsync(Path.Combine(directory, Guid.ParseExact(file.Id, "N").ToString("N") + ".yaml"), file.Content, new UTF8Encoding(false));
    }

    private async Task ValidateFileAsync(string guild, string channel, string fileId, string hash)
    {
        await _processGate.WaitAsync();
        PreparationGenerationResult result;
        string? temporaryInput = null;
        try
        {
            var room = await GetAsync(guild, channel);
            var file = room?.Files.FirstOrDefault(file => file.Id == fileId && file.Hash == hash);
            if (room == null || file == null || !room.CanEdit) return;
            _validatingFiles.TryAdd(fileId, 0);
            var directory = JobDirectory(room.Id, fileId);
            var input = Path.Combine(directory, "input");
            temporaryInput = Path.Combine(input, file.Id + ".yaml");
            await WriteInputAsync(input, [file]);
            result = await _generator.RunAsync(input, Path.Combine(directory, "output"), true, false);
        }
        catch (Exception error) { result = new(false, Resource.PrepGenerationFailed + "\n" + error.Message); }
        finally
        {
            if (temporaryInput != null)
                try { File.Delete(temporaryInput); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _validatingFiles.TryRemove(fileId, out _);
            _processGate.Release();
        }
        await Db.WriteAsync(async connection =>
        {
            using var command = Query(connection, """
                UPDATE PreparationFiles SET Validation=@v,Error=@e WHERE Id=@f AND Hash=@h
                """, ("@v", result.Success ? "Valid" : "Invalid"), ("@e", result.Success ? null : result.Message), ("@f", fileId), ("@h", hash));
            await command.ExecuteNonQueryAsync();
        });
        await NotifyAsync(guild, channel);
    }

    private static PreparationRoom SelectGenerationInputs(PreparationRoom room)
    {
        var owners = room.Files.Where(file => file.Validation == "Valid")
            .Select(file => file.UserId).ToHashSet(StringComparer.Ordinal);
        var participants = room.Participants.Where(player => owners.Contains(player.UserId)).ToArray();
        var included = participants.Select(player => player.UserId).ToHashSet(StringComparer.Ordinal);
        return room with { Participants = participants,
            Files = room.Files.Where(file => file.Validation == "Valid" && included.Contains(file.UserId)).ToArray() };
    }

    private static async Task RemoveUnvalidatedGenerationFilesAsync(SQLiteConnection connection, PreparationRoom room)
    {
        if (room.Files.All(file => file.Validation == "Valid")) return;
        await Execute(connection, "DELETE FROM PreparationFiles WHERE PreparationId=@id AND Validation!='Valid'", ("@id", room.Id));
        await InvalidateTestAsync(connection, room.Id);
    }

    public async Task GenerateAsync(string guild, string channel, string actor, bool skipBalancing, bool testOnly = false,
        string? webHostUserId = null, string? expectedRoom = null, string? actorDisplayName = null)
    {
        var runId = Guid.NewGuid().ToString("N");
        PreparationRoom? frozen = null;
        await MutateManagedAsync(guild, channel, actor, async (connection, room) =>
        {
            Editable(room);
            if (testOnly && (room.Files.Count == 0 || room.Files.Any(file => file.Validation != "Valid")))
                throw new PreparationException(Resource.PrepInvalidYaml);
            if (!testOnly && !room.CanGenerate)
                throw new PreparationException(Resource.PrepNotEveryoneReady);
            if (!testOnly && room.NeedsWebHostSession)
                await SaveHostingCredentialAsync(connection, room, webHostUserId, actor, actorDisplayName);
            frozen = testOnly ? room : SelectGenerationInputs(room);
            if (!testOnly) await RemoveUnvalidatedGenerationFilesAsync(connection, room);
            await Execute(connection, """
                INSERT INTO PreparationRuns(Id,PreparationId,SnapshotJson,State,CreatedAtUtc) VALUES(@run,@id,@snapshot,'Validating',@now)
                """, ("@run", runId), ("@id", room.Id), ("@snapshot", JsonSerializer.Serialize(frozen.Files)), ("@now", DateTimeOffset.UtcNow.ToString("O")));
            await Execute(connection, "UPDATE RoomPreparations SET State='Validating',RunId=@run,LastError=NULL WHERE Id=@id", ("@run", runId), ("@id", room.Id));
            if (!testOnly) await Execute(connection, "UPDATE PreparationSchedules SET State='Consumed' WHERE PreparationId=@id", ("@id",room.Id));
        }, expectedRoom:expectedRoom);
        Launch(runId, () => RunGenerationAsync(frozen!, runId, skipBalancing, testOnly));
    }

    public async Task<string> ApplyActionAsync(string guild, string channel, string actor, string displayName, string action,
        bool skipBalancing = false, string? webHostUserId = null, string? expectedRoom = null)
    {
        switch (action)
        {
            case "join": await JoinAsync(guild, channel, actor, displayName); break;
            case "leave": await LeaveAsync(guild, channel, actor); break;
            case "ready": await ReadyAsync(guild, channel, actor, true); break;
            case "not-ready": await ReadyAsync(guild, channel, actor, false); break;
            case "close": await SetStateAsync(guild, channel, actor, PreparationState.Closed); break;
            case "reopen": await SetStateAsync(guild, channel, actor, PreparationState.Open); break;
            case "cancel": await SetStateAsync(guild, channel, actor, PreparationState.Cancelled); break;
            case "generate": await GenerateAsync(guild, channel, actor, skipBalancing, webHostUserId:webHostUserId, expectedRoom:expectedRoom, actorDisplayName:displayName); break;
            case "test": await GenerateAsync(guild, channel, actor, skipBalancing, testOnly:true); break;
            default: throw new PreparationException(Resource.PrepInvalidSettings);
        }
        return action is "generate" or "test" ? Resource.PrepQueued : Resource.PrepSaved;
    }

    private async Task RunGenerationAsync(PreparationRoom frozen, string runId, bool skipBalancing, bool testOnly)
    {
        await _processGate.WaitAsync();
        PreparationGenerationResult result;
        try
        {
            var directory = JobDirectory(frozen.Id, runId);
            var input = Path.Combine(directory, "input");
            await WriteInputAsync(input, frozen.Files);
            result = await _generator.RunAsync(input, Path.Combine(directory, "validation"), true, skipBalancing);
            if (result.Success && !testOnly)
            {
                await Db.WriteAsync(async connection =>
                {
                    await Execute(connection, "UPDATE RoomPreparations SET State='Generating' WHERE Id=@id AND RunId=@run", ("@id", frozen.Id), ("@run", runId));
                    await Execute(connection, "UPDATE PreparationRuns SET State='Generating' WHERE Id=@run", ("@run", runId));
                });
                await NotifyAsync(frozen.GuildId, frozen.ChannelId);
                result = await _generator.RunAsync(input, Path.Combine(directory, "output"), false, skipBalancing);
                if (result.Success && (result.ZipPath == null || !File.Exists(result.ZipPath))) result = new(false, Resource.GenerationZipNotFound);
            }
        }
        catch { result = new(false, Resource.PrepGenerationFailed); }
        finally { _processGate.Release(); }
        await Db.WriteAsync(async connection =>
        {
            await Execute(connection, "UPDATE RoomPreparations SET State=@state,ZipPath=@zip,LastError=@error WHERE Id=@id AND RunId=@run",
                ("@state", result.Success && !testOnly ? "Generated" : "Closed"), ("@zip", result.Success && !testOnly ? result.ZipPath : null),
                ("@error", result.Success ? null : result.Message), ("@id", frozen.Id), ("@run", runId));
            await Execute(connection, "UPDATE PreparationRuns SET State=@state WHERE Id=@run", ("@state", result.Success ? (testOnly ? "Validated" : "Generated") : "Failed"), ("@run", runId));
            if (!result.Success) await Execute(connection, "UPDATE PreparationSchedules SET State='Failed' WHERE PreparationId=@id AND State='Started'", ("@id",frozen.Id));
            if (result.Success && !testOnly && frozen.Hosting != null)
                await Execute(connection, "UPDATE PreparationHosting SET SlotOwnersJson=@owners WHERE PreparationId=@id",
                    ("@id",frozen.Id),("@owners",JsonSerializer.Serialize(ResolveSlotOwners(frozen.Files,result.SlotFiles))));
        });
        await NotifyAsync(frozen.GuildId, frozen.ChannelId);
    }

    public Task SaveMessageAsync(string guild, string channel, string messageId) => MutateAsync(guild, channel,
        (connection, room) => Execute(connection, "UPDATE RoomPreparations SET MessageId=@m WHERE Id=@id",
            ("@m", messageId), ("@id", room.Id)), notify:false);

    public Task BeginAttachAsync(string guild, string channel, string actor) => MutateManagedAsync(guild, channel, actor, (connection, room) =>
    {
        if (room.State != PreparationState.Generated || room.TrackingChannelId != null) throw new PreparationException(Resource.PrepLocked);
        return Execute(connection, "UPDATE RoomPreparations SET State='Attaching' WHERE Id=@id", ("@id", room.Id));
    });

    public Task CompleteAttachAsync(string guild, string channel, string actor, string? trackingChannelId) => MutateManagedAsync(guild, channel, actor, (connection, room) =>
    {
        if (room.State != PreparationState.Attaching) throw new PreparationException(Resource.PrepLocked);
        return Execute(connection, "UPDATE RoomPreparations SET State='Generated',TrackingChannelId=@tracking WHERE Id=@id", ("@tracking", trackingChannelId), ("@id", room.Id));
    });

    public string? GetArchivePath(PreparationRoom room, string actor)
    {
        if (room.State != PreparationState.Generated || room.ZipPath == null || room.RunId == null ||
            (room.OwnerId != actor && !room.Participants.Any(player => player.UserId == actor))) return null;
        var expected = Path.GetFullPath(Path.Combine(JobDirectory(room.Id, room.RunId), "output")) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(room.ZipPath);
        return path.StartsWith(expected, StringComparison.OrdinalIgnoreCase) && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
            ? path : null;
    }

    public async Task DeliverArchiveAsync(string guild, string channel, Func<PreparationRoom, string, Task<string>> send,
        Func<PreparationRoom,string,Task>? host = null, bool retryHosting = false)
    {
        await _deliveryGate.WaitAsync();
        string? preparationId = null;
        try
        {
            var room = await GetAsync(guild, channel);
            if (room == null) return;
            preparationId = room.Id;
            var archive = GetArchivePath(room, room.OwnerId);
            if (archive != null && host != null && room.Hosting is { FinishManually: false } hosting && room.TrackingChannelId == null &&
                (!hosting.Attempted || retryHosting))
            {
                await Db.WriteAsync(connection => Execute(connection,
                    "UPDATE PreparationHosting SET Attempted=1 WHERE PreparationId=@id", ("@id",room.Id)));
                try { await host(room, archive); }
                catch (Exception error)
                {
                    await Db.WriteAsync(connection => Execute(connection,
                        "UPDATE RoomPreparations SET LastError=@error WHERE Id=@id", ("@id",room.Id),
                        ("@error",error is PreparationException ? error.Message : Text("PrepWebHostFailed"))));
                }
                room = (await GetAsync(guild,channel))!;
            }
            var canPurge = room.Hosting is null or { FinishManually: true } || room.TrackingChannelId != null;
            await using (var connection = await Db.OpenReadAsync())
            {
                using var query = Query(connection, "SELECT MessageId FROM PreparationArchiveDeliveries WHERE RunId=@run", ("@run", room.RunId));
                if (await query.ExecuteScalarAsync() != null)
                {
                    if (canPurge) await PurgeAsync(room, false);
                    return;
                }
            }
            if (archive == null) return;
            var messageId = await send(room, archive);
            await Db.WriteAsync(connection => Execute(connection,
                "INSERT INTO PreparationArchiveDeliveries(RunId,MessageId,DeliveredAtUtc) VALUES(@run,@message,@now)",
                ("@run", room.RunId), ("@message", messageId), ("@now", DateTimeOffset.UtcNow.ToString("O"))));
            if (canPurge) await PurgeAsync(room, false);
        }
        catch
        {
            if (preparationId != null)
                await Db.WriteAsync(connection => Execute(connection,
                    "UPDATE RoomPreparations SET LastError=@error WHERE Id=@id AND State='Generated'",
                    ("@id", preparationId), ("@error", Text("PrepDeliveryRetry"))));
            throw;
        }
        finally { _deliveryGate.Release(); }
    }

    public async Task RecoverInterruptedAsync()
    {
        await Db.WriteAsync(async connection =>
        {
            await Execute(connection, "UPDATE PreparationSchedules SET State='Interrupted' WHERE State='Started' AND PreparationId IN (SELECT Id FROM RoomPreparations WHERE State IN ('Validating','Generating'))");
            await Execute(connection, "UPDATE RoomPreparations SET State='Closed',LastError=@e WHERE State IN ('Validating','Generating')", ("@e", Resource.PrepInterrupted));
            await Execute(connection, "UPDATE RoomPreparations SET State='Generated',LastError=@e WHERE State='Attaching'", ("@e", Resource.PrepInterrupted));
            await Execute(connection, "UPDATE PreparationFiles SET Validation='Invalid',Error=@e WHERE Validation='Pending'", ("@e", Resource.PrepInterrupted));
            await Execute(connection, "UPDATE PreparationParticipants SET Ready=0 WHERE PreparationId IN (SELECT PreparationId FROM PreparationFiles WHERE Validation!='Valid')");
            await Execute(connection, "UPDATE PreparationRuns SET State='Interrupted' WHERE State IN ('Validating','Generating')");
        });
        var obsolete = new List<(string Guild, string Channel)>();
        await using (var connection = await Db.OpenReadAsync())
        {
            using var query = Query(connection, """
                SELECT GuildId,ChannelId FROM RoomPreparations WHERE State='Cancelled'
                OR (RunId IN (SELECT RunId FROM PreparationArchiveDeliveries) AND
                    (TrackingChannelId IS NOT NULL OR Id NOT IN (SELECT PreparationId FROM PreparationHosting WHERE FinishManually=0)))
                """);
            using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) obsolete.Add((reader.GetString(0),reader.GetString(1)));
        }
        foreach (var (guild, channel) in obsolete)
        {
            var room = await GetAsync(guild, channel);
            if (room != null) await PurgeAsync(room, room.State == PreparationState.Cancelled);
        }
        CleanupExpiredDownloads();
    }

    private async Task PurgeAsync(PreparationRoom room, bool cancelled)
    {
        // Individual validations can still be running when the organizer cancels.
        await _processGate.WaitAsync();
        try
        {
            var directory = Path.GetFullPath(Path.Combine(_root, Guid.ParseExact(room.Id, "N").ToString("N")));
            var prefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid preparation directory.");
            if (Directory.Exists(_root) && (File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked preparation root.");
            DeleteDirectorySafely(directory);
            await Db.WriteAsync(connection => Execute(connection, "DELETE FROM RoomPreparations WHERE Id=@id", ("@id", room.Id)));
        }
        finally { _processGate.Release(); }
        if (Removed != null)
            foreach (Func<PreparationRoom,bool,Task> handler in Removed.GetInvocationList())
                try { await handler(room, cancelled); } catch { /* Discord cannot prevent cleanup of preparation data. */ }
    }

    private static void DeleteDirectorySafely(string path)
    {
        if (!Directory.Exists(path)) return;
        var directory = new DirectoryInfo(path);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked preparation directory.");
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked preparation file.");
            if (entry is DirectoryInfo child) DeleteDirectorySafely(child.FullName);
            else entry.Delete();
        }
        directory.Delete();
    }

    public async Task<string> CreateTemporaryDownloadAsync(string archive)
    {
        CleanupExpiredDownloads();
        var directory = Path.Combine(_root, "downloads");
        Directory.CreateDirectory(directory);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var path = Path.Combine(directory, token + ".zip");
        await using (var input = File.OpenRead(archive))
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await input.CopyToAsync(output);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        return token;
    }

    public string? GetTemporaryDownload(string token)
    {
        if (token.Length != 64 || token.Any(character => !Uri.IsHexDigit(character))) return null;
        var path = Path.Combine(_root, "downloads", token.ToUpperInvariant() + ".zip");
        if (!File.Exists(path)) return null;
        if (File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-24)) return path;
        try { File.Delete(path); } catch (IOException) { }
        return null;
    }

    public void CleanupExpiredDownloads()
    {
        var directory = Path.Combine(_root, "downloads");
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.zip"))
            if (File.GetLastWriteTimeUtc(path) <= DateTime.UtcNow.AddHours(-24))
                try { File.Delete(path); } catch (IOException) { }
    }

    public async Task RemindAsync(string guild, string channel, string actor, Func<IReadOnlyList<PreparationReminder>,Task> send)
    {
        await _deliveryGate.WaitAsync();
        await _reminderGate.WaitAsync();
        try
        {
            var users = new List<PreparationReminder>();
            await MutateManagedAsync(guild, channel, actor, async (connection, room) => {
                Editable(room);
                users = room.Participants.Where(player => !player.Ready)
                    .Select(player => new PreparationReminder(player.UserId,
                        room.Files.Any(file => file.UserId == player.UserId))).ToList();
                if (users.Count == 0) throw new PreparationException(Text("PrepReminderEmpty"));
                using var query = Query(connection, "SELECT LastSentAtUtc FROM PreparationReminders WHERE PreparationId=@id", ("@id", room.Id));
                var last = (await query.ExecuteScalarAsync())?.ToString();
                if (DateTimeOffset.TryParse(last, out var timestamp) && timestamp > _clock.GetUtcNow().AddMinutes(-5))
                    throw new PreparationException(Text("PrepReminderCooldown"));
                await Execute(connection, "INSERT OR REPLACE INTO PreparationReminders(PreparationId,LastSentAtUtc) VALUES(@id,@now)",
                    ("@id", room.Id), ("@now", _clock.GetUtcNow().ToString("O")));
            }, notify:false);
            await send(users);
        }
        finally { _reminderGate.Release(); _deliveryGate.Release(); }
    }

    private static string Text(string key) => Resource.ResourceManager.GetString(key) ?? key;

    private async Task NotifyAsync(string guild, string channel)
    {
        if (EveryoneReady != null && await ClaimReadyNoticeAsync(guild, channel) &&
            await GetAsync(guild,channel) is { CanGenerate: true } ready)
            await PublishNoticeAsync(EveryoneReady, ready);
        if (Changed == null) return;
        foreach (Func<string,string,Task> handler in Changed.GetInvocationList())
            try { await handler(guild, channel); } catch { /* Discord diagnostics cannot roll back a durable action. */ }
    }

    private static async Task PublishNoticeAsync(Func<PreparationRoom,Task> handlers, PreparationRoom room)
    {
        foreach (Func<PreparationRoom,Task> handler in handlers.GetInvocationList())
            try { await handler(room); }
            catch (Exception error) { Console.WriteLine($"[Preparation] Notice failed ({error.GetType().Name})."); }
    }

    private static Task<bool> ClaimReadyNoticeAsync(string guild, string channel) => Db.WriteAsync(async connection =>
    {
        const string ready = """
            EXISTS(SELECT 1 FROM PreparationParticipants WHERE PreparationId=room.Id)
            AND NOT EXISTS(SELECT 1 FROM PreparationParticipants player WHERE player.PreparationId=room.Id
                AND (player.Ready=0 OR NOT EXISTS(SELECT 1 FROM PreparationFiles file
                    WHERE file.PreparationId=room.Id AND file.UserId=player.UserId)
                    OR EXISTS(SELECT 1 FROM PreparationFiles file WHERE file.PreparationId=room.Id
                        AND file.UserId=player.UserId AND file.Validation!='Valid')))
            """;
        await Execute(connection, "DELETE FROM PreparationReadyNotices WHERE PreparationId IN (" +
            "SELECT room.Id FROM RoomPreparations room WHERE room.GuildId=@g AND room.ChannelId=@c AND NOT ("+ready+"))",
            ("@g",guild),("@c",channel));
        using var claim = Query(connection, "INSERT OR IGNORE INTO PreparationReadyNotices SELECT room.Id FROM RoomPreparations room "+
            "WHERE room.GuildId=@g AND room.ChannelId=@c AND room.State IN ('Open','Closed') AND "+ready,
            ("@g",guild),("@c",channel));
        return await claim.ExecuteNonQueryAsync() == 1;
    }, default);

    internal static Dictionary<int,string> ResolveSlotOwners(IReadOnlyList<PreparationFile> files, IReadOnlyDictionary<int,string>? slotFiles)
    {
        if (slotFiles == null || slotFiles.Count == 0 ||
            !Enumerable.Range(1,slotFiles.Count).All(slotFiles.ContainsKey))
            return [];
        var owners = files.ToDictionary(file => file.Id,file => file.UserId,StringComparer.Ordinal);
        if (slotFiles.Values.Any(file => !owners.ContainsKey(file)) ||
            owners.Keys.Except(slotFiles.Values,StringComparer.Ordinal).Any()) return [];
        return slotFiles.ToDictionary(slot => slot.Key,slot => owners[slot.Value]);
    }

    internal Task SaveHostedRoomAsync(PreparationRoom room, string url) => Db.WriteAsync(async connection =>
    {
        await Execute(connection, "UPDATE PreparationHosting SET RoomUrl=@url WHERE PreparationId=@id", ("@id",room.Id),("@url",url));
    });

    internal Task SaveWebHostUploadAsync(PreparationRoom room, string? seed) => Db.WriteAsync(connection =>
        Execute(connection,"UPDATE PreparationHosting SET UploadStarted=1,SeedId=@seed WHERE PreparationId=@id",
            ("@id",room.Id),("@seed",seed)));

    internal Task SaveHostedTrackingAsync(PreparationRoom room, string channel, bool aliasesReady) => Db.WriteAsync(connection =>
        Execute(connection, "UPDATE RoomPreparations SET TrackingChannelId=@channel,LastError=@error WHERE Id=@id AND RunId=@run",
            ("@id",room.Id),("@run",room.RunId),("@channel",channel),("@error",aliasesReady ? null : Text("PrepAliasMappingUnavailable"))));

    public async Task FinishHostingManuallyAsync(string guild, string channel, string actor)
    {
        await _deliveryGate.WaitAsync();
        try
        {
            await MutateManagedAsync(guild,channel,actor,async (connection,room) =>
            {
                if (room.State != PreparationState.Generated || room.Hosting == null)
                    throw new PreparationException(Resource.PrepLocked);
                await Execute(connection, "UPDATE PreparationHosting SET FinishManually=1 WHERE PreparationId=@id", ("@id",room.Id));
                await ClearHostingCredentialAsync(connection, room.Id);
            },notify:false);
        }
        finally { _deliveryGate.Release(); }
        await NotifyAsync(guild,channel);
    }
}
