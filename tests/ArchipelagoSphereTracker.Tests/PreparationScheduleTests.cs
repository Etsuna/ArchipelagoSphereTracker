using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using Discord;
using System.Reflection;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

public sealed class PreparationScheduleTests
{
    private const string Yaml = "name: Alice\ngame: Hollow Knight\nHollow Knight: {}\n";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026,11,8,12,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Generator : IPreparationGenerator
    {
        public bool Fail;
        public int Runs;
        public string[] Contents = [];
        public Task<PreparationGenerationResult> RunAsync(string input,string output,bool testOnly,bool skip)
        {
            if (Fail) return Task.FromResult(new PreparationGenerationResult(false,"generation rejected"));
            if (testOnly) return Task.FromResult(new PreparationGenerationResult(true,"valid"));
            Runs++;
            Contents = Directory.GetFiles(input,"*.yaml").Select(File.ReadAllText).ToArray();
            Directory.CreateDirectory(output);
            var archive=Path.Combine(output,"archive.zip"); File.WriteAllText(archive,"zip");
            return Task.FromResult(new PreparationGenerationResult(true,"generated",archive));
        }
    }
    private static PreparationService Service(TestDatabaseScope scope,Generator generator,Clock clock,
        Func<string,string,string,Task<bool>>? manager=null)
        => new(generator,Path.Combine(scope.BaseDirectory,"preparations"),clock,manager);
    private static Task<PreparationRoom> Create(PreparationService service,int hours=72)
        => service.CreateAsync("g","parent","c","owner","Timed room",false,timerDeadline:new Clock().Now.AddHours(hours));
    private static async Task Ready(PreparationService service,string user="ready")
    {
        await service.JoinAsync("g","c",user,user);
        await service.UploadAsync("g","c",user,"player.yaml",Yaml);
        await service.WaitForJobsAsync();
        await service.ReadyAsync("g","c",user,true);
    }
    private static Task NoNotice(PreparationRoom room,IReadOnlyList<PreparationReminder> users,bool due) => Task.CompletedTask;

    [Fact]
    public async Task Setting_and_changing_the_deadline_publishes_once_after_commit()
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var service = Service(scope, new Generator(), clock);
        var notices = new List<(DateTimeOffset? Previous, DateTimeOffset Current)>();
        service.ScheduleChanged += async (room, previous) =>
        {
            var saved = (await service.GetAsync(room.GuildId, room.ChannelId))!;
            Assert.Equal(room.Schedule!.Deadline, saved.Schedule!.Deadline);
            notices.Add((previous, room.Schedule.Deadline));
        };

        await Create(service);
        var original = clock.Now.AddHours(72);
        Assert.Equal((null, original), Assert.Single(notices));
        await service.ScheduleAsync("g", "c", "owner", original);
        Assert.Single(notices);

        var revised = original.AddDays(1);
        await Task.WhenAll(
            service.ScheduleAsync("g", "c", "owner", revised),
            service.ScheduleAsync("g", "c", "owner", revised));
        Assert.Equal(2, notices.Count);
        Assert.Equal((original, revised), notices[1]);
        await Assert.ThrowsAsync<PreparationException>(() => service.ScheduleAsync("g", "c", "owner", clock.Now));
        await Assert.ThrowsAsync<PreparationException>(() => service.ScheduleAsync("g", "c", "outsider", revised.AddDays(1)));
        Assert.Equal(2, notices.Count);
    }

    [Fact]
    public async Task An_announcement_failure_does_not_undo_the_saved_deadline()
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var service = Service(scope, new Generator(), clock);
        await service.CreateAsync("g", "parent", "c", "owner", "Room", false);
        service.ScheduleChanged += (_, _) => throw new IOException("Discord unavailable");
        var delivered = 0;
        service.ScheduleChanged += (_, _) => { delivered++; return Task.CompletedTask; };
        var deadline = clock.Now.AddDays(3);
        await service.ScheduleAsync("g", "c", "owner", deadline);
        Assert.Equal(deadline, (await service.GetAsync("g", "c"))!.Schedule!.Deadline);
        Assert.Equal(1, delivered);
    }

    [Theory]
    [InlineData("fr-FR", "2026-11-29T21:37")]
    [InlineData("en-CA", "2026-11-29 21:37")]
    [InlineData("ru-RU", "2026-11-29T21:37")]
    public void Legacy_calendar_input_is_interpreted_as_UTC_in_every_culture(string culture, string input)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var deadline = PreparationService.ParseTimerDeadline(input);
            Assert.Equal(new DateTimeOffset(2026, 11, 29, 21, 37, 0, TimeSpan.Zero), deadline);
            Assert.Equal(TimeSpan.Zero, deadline!.Value.Offset);
            Assert.Null(PreparationService.ParseTimerDeadline(""));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("2026-11-29T21:37:00.000Z")]
    [InlineData("2026-11-29T16:37:00.000-05:00")]
    [InlineData("2026-11-29T22:37:00+01:00")]
    [InlineData("2026-11-30T07:37+10:00")]
    public void Browser_deadlines_preserve_the_instant_and_are_normalized_to_UTC(string input)
    {
        var parsed = PreparationService.ParseTimerDeadline(input)!.Value;
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 21, 37, 0, TimeSpan.Zero), parsed);
        Assert.Equal(TimeSpan.Zero, parsed.Offset);
    }

    [Fact]
    public async Task Calendar_preserves_the_exact_UTC_minute_and_rejects_invalid_deadlines_without_replacing_the_timer()
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var generator = new Generator();
        var service = Service(scope, generator, clock);
        await Create(service);
        await Ready(service);
        var deadline = clock.Now.AddDays(2).AddMinutes(37);
        await service.ScheduleAsync("g", "c", "owner", deadline.ToOffset(TimeSpan.FromHours(3)));
        var restarted = Service(scope, generator, clock);
        var stored = (await restarted.GetAsync("g", "c"))!.Schedule!.Deadline;
        Assert.Equal(deadline, stored);
        Assert.Equal(TimeSpan.Zero, stored.Offset);
        await Assert.ThrowsAsync<PreparationException>(() => service.ScheduleAsync("g", "c", "owner", clock.Now));
        await Assert.ThrowsAsync<PreparationException>(() => service.ScheduleAsync("g", "c", "owner", clock.Now.AddDays(30).AddMinutes(1)));
        Assert.Equal(deadline, (await service.GetAsync("g", "c"))!.Schedule!.Deadline);
        clock.Now = deadline.AddMinutes(-1);
        await restarted.RunSchedulesOnceAsync(NoNotice);
        Assert.Equal(0, generator.Runs);
        clock.Now = deadline;
        await restarted.RunSchedulesOnceAsync(NoNotice);
        await restarted.WaitForJobsAsync();
        Assert.Equal(1, generator.Runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiry_closes_registrations_and_starts_generation_before_the_discord_notice_finishes(bool alreadyClosed)
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var generator = new Generator();
        var service = Service(scope, generator, clock);
        await Create(service, 1);
        await Ready(service);
        if (alreadyClosed) await service.SetStateAsync("g", "c", "owner", PreparationState.Closed);
        var enteredNotice = new TaskCompletionSource<PreparationRoom>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Now += TimeSpan.FromHours(1);
        var tick = service.RunSchedulesOnceAsync(async (room, users, due) => {
            enteredNotice.TrySetResult(room);
            await releaseNotice.Task;
        });
        try
        {
            var notice = await enteredNotice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PreparationState.Validating, notice.State);
            Assert.False(notice.CanEdit);
            Assert.Equal("Started", notice.Schedule!.State);
            await Assert.ThrowsAsync<PreparationException>(() => service.JoinAsync("g", "c", "late", "Late arrival"));
            await Assert.ThrowsAsync<PreparationException>(() => service.UploadAsync("g", "c", "ready", "late.yaml", Yaml));
            await service.WaitForJobsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, generator.Runs);
            Assert.Equal(PreparationState.Generated, (await service.GetAsync("g", "c"))!.State);
            Assert.False(tick.IsCompleted); // The notification is still blocked.
            await service.RunSchedulesOnceAsync(NoNotice);
            Assert.Equal(1, generator.Runs);
        }
        finally
        {
            releaseNotice.TrySetResult();
            await tick;
        }
    }

    [Fact]
    public async Task Deadline_survives_restart_and_concurrent_ticks_generate_once_with_valid_files_regardless_of_readiness()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); await Create(service); await Ready(service);
        await service.JoinAsync("g","c","missing","missing");
        await service.JoinAsync("g","c","not-ready","not-ready");
        await service.UploadAsync("g","c","not-ready","valid.yaml",Yaml); await service.WaitForJobsAsync();
        await service.JoinAsync("g","c","invalid","invalid");
        await service.UploadAsync("g","c","invalid","bad.yaml",Yaml); await service.WaitForJobsAsync();
        await Db.WriteAsync(async connection => {
            using var cmd=connection.CreateCommand();
            cmd.CommandText="UPDATE PreparationFiles SET Validation='Invalid' WHERE UserId='invalid';"; await cmd.ExecuteNonQueryAsync();
        });
        clock.Now += TimeSpan.FromHours(72);
        var restarted=Service(scope,generator,clock);
        var notices=new List<(string[] Users,bool Due)>();
        Task Notice(PreparationRoom room,IReadOnlyList<PreparationReminder> users,bool due)
        { notices.Add((users.Select(user=>user.UserId).ToArray(),due)); return Task.CompletedTask; }
        await Task.WhenAll(service.RunSchedulesOnceAsync(Notice),restarted.RunSchedulesOnceAsync(Notice));
        await service.WaitForJobsAsync(); await restarted.WaitForJobsAsync();
        Assert.Equal(1,generator.Runs); Assert.Equal(2,generator.Contents.Length);
        var sent=Assert.Single(notices); Assert.True(sent.Due);
        Assert.Equal(new[]{"invalid","missing"},sent.Users.OrderBy(user=>user));
        var room=(await restarted.GetAsync("g","c"))!;
        Assert.Equal(PreparationState.Generated,room.State);
        Assert.Equal(4,room.Participants.Count); Assert.Equal(2,room.Files.Count); // Only validated files survive selection.
        await restarted.RunSchedulesOnceAsync(Notice); Assert.Equal(1,generator.Runs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Manual_and_timed_generation_keep_only_valid_files_and_include_not_ready_players(bool automatic, bool markedReady)
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var generator = new Generator();
        var service = Service(scope, generator, clock);
        await Create(service, 1);
        foreach (var user in new[] { "valid", "mixed", "invalid", "missing", "pending" })
            await service.JoinAsync("g", "c", user, user);
        var valid = Yaml.Replace("Alice", "ValidPlayer");
        var mixed = Yaml.Replace("Alice", "MixedPlayer");
        await service.UploadAsync("g", "c", "valid", "valid.yaml", valid);
        await service.UploadAsync("g", "c", "mixed", "valid.yaml", mixed);
        await service.UploadAsync("g", "c", "mixed", "bad.yaml", Yaml);
        await service.UploadAsync("g", "c", "invalid", "bad.yaml", Yaml);
        await service.UploadAsync("g", "c", "pending", "pending.yaml", Yaml);
        await service.WaitForJobsAsync();
        await Db.WriteAsync(async connection => {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE PreparationFiles SET Validation='Invalid' WHERE FileName='bad.yaml'; " +
                "UPDATE PreparationFiles SET Validation='Pending' WHERE FileName='pending.yaml'; " +
                "UPDATE PreparationParticipants SET Ready=@ready";
            command.Parameters.AddWithValue("@ready", markedReady ? 1 : 0);
            await command.ExecuteNonQueryAsync();
        });
        Assert.True((await service.GetAsync("g", "c"))!.CanGenerate);
        if (automatic)
        {
            clock.Now += TimeSpan.FromHours(1);
            await service.RunSchedulesOnceAsync((room, users, due) => {
                Assert.True(due);
                Assert.Equal(new[] { "invalid", "missing", "pending" }, users.Select(user => user.UserId).OrderBy(user => user));
                Assert.Equal(new[] { "mixed", "valid" }, room.Participants.Select(user => user.UserId).OrderBy(user => user));
                return Task.CompletedTask;
            });
        }
        else await service.GenerateAsync("g", "c", "owner", false);
        await service.WaitForJobsAsync();
        Assert.Equal(1, generator.Runs);
        Assert.Equal(new[] { valid, mixed }.OrderBy(value => value), generator.Contents.OrderBy(value => value));
        var saved = (await service.GetAsync("g", "c"))!;
        Assert.Equal(PreparationState.Generated, saved.State);
        Assert.Equal(5, saved.Participants.Count); // Exclusion does not erase registrations.
        Assert.Equal(2, saved.Files.Count);
        Assert.All(saved.Files, file => Assert.Equal("Valid", file.Validation));
        await using var connection = await Db.OpenReadAsync();
        using var snapshot = connection.CreateCommand();
        snapshot.CommandText = "SELECT SnapshotJson FROM PreparationRuns";
        var frozen = JsonSerializer.Deserialize<List<PreparationFile>>((string)(await snapshot.ExecuteScalarAsync())!)!;
        Assert.Equal(2, frozen.Count);
        Assert.All(frozen, file => Assert.Equal("Valid", file.Validation));
    }

    [Fact]
    public async Task An_expired_timer_with_only_invalid_files_removes_them_without_generating()
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var generator = new Generator();
        var service = Service(scope, generator, clock);
        await Create(service, 1);
        await Ready(service);
        await Db.WriteAsync(async connection => {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE PreparationFiles SET Validation='Invalid'";
            await command.ExecuteNonQueryAsync();
        });
        clock.Now += TimeSpan.FromHours(1);
        await service.RunSchedulesOnceAsync(NoNotice);
        await service.WaitForJobsAsync();
        var room = (await service.GetAsync("g", "c"))!;
        Assert.Equal(PreparationState.Closed, room.State);
        Assert.Equal("Failed", room.Schedule!.State);
        Assert.Empty(room.Files);
        Assert.Single(room.Participants);
        Assert.Equal(0, generator.Runs);
    }

    [Fact]
    public async Task Reminders_are_targeted_persistent_and_do_not_replay_all_missed_thresholds()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); await Create(service); await Ready(service);
        await service.JoinAsync("g","c","late","late");
        await service.JoinAsync("g","c","not-ready","not-ready");
        await service.UploadAsync("g","c","not-ready","valid.yaml",Yaml);
        await service.WaitForJobsAsync();
        var reminders=new List<string[]>();
        Task Send(PreparationRoom room,IReadOnlyList<PreparationReminder> users,bool due)
        { Assert.False(due); reminders.Add(users.Select(user=>user.UserId).ToArray()); return Task.CompletedTask; }
        await service.RunSchedulesOnceAsync(Send); Assert.Empty(reminders);
        clock.Now += TimeSpan.FromHours(48); await service.RunSchedulesOnceAsync(Send);
        await Service(scope,generator,clock).RunSchedulesOnceAsync(Send); Assert.Single(reminders);
        clock.Now += TimeSpan.FromHours(23); await service.RunSchedulesOnceAsync(Send);
        Assert.Equal(2,reminders.Count); Assert.All(reminders,users=>Assert.Equal(new[]{"late"},users));
        Assert.Equal(3,(await service.GetAsync("g","c"))!.Schedule!.ReminderStage);
    }

    [Fact]
    public async Task All_three_reminder_thresholds_are_sent_once_to_players_needing_yaml_even_after_restart()
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var generator = new Generator();
        var service = Service(scope, generator, clock);
        var room = await Create(service);
        await Ready(service);
        await service.JoinAsync("g", "c", "missing", "Missing YAML");
        await service.JoinAsync("g", "c", "valid-not-ready", "Valid YAML");
        await service.UploadAsync("g", "c", "valid-not-ready", "valid.yaml", Yaml);
        await service.JoinAsync("g", "c", "invalid", "Invalid YAML");
        await service.UploadAsync("g", "c", "invalid", "invalid.yaml", Yaml);
        await service.WaitForJobsAsync();
        await Db.WriteAsync(async connection => {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE PreparationFiles SET Validation='Invalid' WHERE UserId='invalid';";
            await command.ExecuteNonQueryAsync();
        });
        var reminders = new List<TimeSpan>();
        Task Send(PreparationRoom notice, IReadOnlyList<PreparationReminder> users, bool due)
        {
            Assert.False(due);
            Assert.Equal(new[] { "invalid", "missing" }, users.Select(user => user.UserId).OrderBy(user => user));
            reminders.Add(notice.Schedule!.Deadline - clock.Now);
            return Task.CompletedTask;
        }
        foreach (var hours in new[] { 24, 6, 1 })
        {
            clock.Now = room.Schedule!.Deadline.AddHours(-hours);
            var restarted = Service(scope, generator, clock);
            await Task.WhenAll(service.RunSchedulesOnceAsync(Send), restarted.RunSchedulesOnceAsync(Send));
            await restarted.RunSchedulesOnceAsync(Send);
        }
        Assert.Equal(new[] { TimeSpan.FromHours(24), TimeSpan.FromHours(6), TimeSpan.FromHours(1) }, reminders);
        Assert.Equal(0, generator.Runs);
    }

    [Theory]
    [InlineData(24, 1)]
    [InlineData(6, 2)]
    [InlineData(1, 3)]
    public async Task Confirming_an_unchanged_deadline_does_not_consume_a_due_reminder(int hours, int expectedStage)
    {
        using var scope = new TestDatabaseScope();
        var clock = new Clock();
        var service = Service(scope, new Generator(), clock);
        var room = await Create(service);
        await service.JoinAsync("g", "c", "late", "Late YAML");
        clock.Now = room.Schedule!.Deadline.AddHours(-hours);
        await service.ScheduleAsync("g", "c", "owner", room.Schedule.Deadline);
        Assert.Equal(0, (await service.GetAsync("g", "c"))!.Schedule!.ReminderStage);
        var notices = 0;
        Task Send(PreparationRoom notice, IReadOnlyList<PreparationReminder> users, bool due)
        {
            notices++;
            Assert.False(due);
            Assert.Equal("late", Assert.Single(users).UserId);
            return Task.CompletedTask;
        }
        await service.RunSchedulesOnceAsync(Send);
        await service.RunSchedulesOnceAsync(Send);
        Assert.Equal(1, notices);
        Assert.Equal(expectedStage, (await service.GetAsync("g", "c"))!.Schedule!.ReminderStage);
    }

    [Fact]
    public async Task No_eligible_participants_closes_without_generating_and_can_be_rescheduled()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); await Create(service,1); await service.JoinAsync("g","c","late","late");
        clock.Now += TimeSpan.FromHours(1);
        await Assert.ThrowsAsync<PreparationException>(()=>service.UploadAsync("g","c","late","late.yaml",Yaml));
        await service.RunSchedulesOnceAsync(NoNotice); await service.WaitForJobsAsync();
        var room=(await service.GetAsync("g","c"))!;
        Assert.Equal(PreparationState.Closed,room.State); Assert.Equal("Failed",room.Schedule!.State);
        Assert.NotNull(room.LastError); Assert.Equal(0,generator.Runs);
        await service.RunSchedulesOnceAsync(NoNotice); Assert.Equal(0,generator.Runs);
        await service.ScheduleAsync("g","c","owner",clock.Now.AddHours(2)); await Ready(service,"late");
        clock.Now += TimeSpan.FromHours(2); await service.RunSchedulesOnceAsync(NoNotice); await service.WaitForJobsAsync();
        Assert.Equal(1,generator.Runs);
    }

    [Fact]
    public async Task Manual_generation_consumes_timer_and_failed_generation_is_not_automatically_retried()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); await Create(service,1); await Ready(service);
        generator.Fail=true;
        await service.GenerateAsync("g","c","owner",false); await service.WaitForJobsAsync();
        Assert.Equal("Consumed",(await service.GetAsync("g","c"))!.Schedule!.State);
        generator.Fail=false; clock.Now += TimeSpan.FromHours(5);
        await service.RunSchedulesOnceAsync(NoNotice); Assert.Equal(0,generator.Runs);
        await service.ScheduleAsync("g","c","owner",clock.Now.AddHours(1)); generator.Fail=true; clock.Now+=TimeSpan.FromHours(1);
        await service.RunSchedulesOnceAsync(NoNotice); await service.WaitForJobsAsync();
        Assert.Equal("Failed",(await service.GetAsync("g","c"))!.Schedule!.State);
        generator.Fail=false; await service.RunSchedulesOnceAsync(NoNotice); Assert.Equal(0,generator.Runs);
    }

    [Fact]
    public async Task Failed_discord_notice_cannot_strand_the_claimed_generation()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); await Create(service,1); await Ready(service); clock.Now+=TimeSpan.FromHours(1);
        await service.RunSchedulesOnceAsync((_,_,_)=>throw new IOException("Discord unavailable"));
        await service.WaitForJobsAsync(); Assert.Equal(1,generator.Runs);
    }

    [Fact]
    public async Task Timer_changes_cancellation_and_live_management_permissions_are_enforced()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator(); var granted=true;
        var service=Service(scope,generator,clock,(g,c,u)=>Task.FromResult(g=="g" && c=="c" && u=="manager" && granted));
        await Create(service); Assert.True(await service.CanManageAsync("g","c","manager"));
        await service.ScheduleAsync("g","c","manager",clock.Now.AddHours(24));
        Assert.Equal(clock.Now.AddHours(24),(await service.GetAsync("g","c"))!.Schedule!.Deadline);
        await service.SetStateAsync("g","c","manager",PreparationState.Closed);
        await service.SetStateAsync("g","c","manager",PreparationState.Open);
        await Assert.ThrowsAsync<PreparationException>(()=>service.ScheduleAsync("g","c","stranger",clock.Now.AddHours(1)));
        granted=false; await Assert.ThrowsAsync<PreparationException>(()=>service.ScheduleAsync("g","c","manager",clock.Now.AddHours(1)));
        await service.ScheduleAsync("g","c","owner",null); Assert.Null((await service.GetAsync("g","c"))!.Schedule);
        clock.Now+=TimeSpan.FromDays(10); await service.RunSchedulesOnceAsync(NoNotice); Assert.Equal(0,generator.Runs);
        await service.ScheduleAsync("g","c","owner",clock.Now.AddHours(1));
        await service.SetStateAsync("g","c","owner",PreparationState.Cancelled);
        Assert.Equal(0,await TestDatabaseScope.CountRowsAsync("PreparationSchedules"));
    }

    [Fact]
    public async Task Timers_defer_reminders_until_manual_cooldown_expires_and_manual_management_still_works()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock,(_,_,user)=>Task.FromResult(user=="manager"));
        await Create(service,25); await service.JoinAsync("g","c","late","late");
        clock.Now+=TimeSpan.FromMinutes(59);
        await service.RemindAsync("g","c","manager",_=>Task.CompletedTask);
        clock.Now+=TimeSpan.FromMinutes(1);
        var notices=0;
        await service.RunSchedulesOnceAsync((_,_,_)=>{notices++;return Task.CompletedTask;});
        Assert.Equal(0,notices);
        Assert.Equal(0,(await service.GetAsync("g","c"))!.Schedule!.ReminderStage);
        clock.Now+=TimeSpan.FromMinutes(4); // Five minutes after the manual reminder.
        var restarted=Service(scope,generator,clock,(_,_,user)=>Task.FromResult(user=="manager"));
        Task Send(PreparationRoom room,IReadOnlyList<PreparationReminder> users,bool due)
        {
            Assert.False(due);
            Assert.Equal("late",Assert.Single(users).UserId);
            notices++;
            return Task.CompletedTask;
        }
        await restarted.RunSchedulesOnceAsync(Send);
        await service.RunSchedulesOnceAsync(Send);
        Assert.Equal(1,notices);
        Assert.Equal(1,(await service.GetAsync("g","c"))!.Schedule!.ReminderStage);
        await service.ScheduleAsync("g","c","manager",null);
        await Ready(service,"late");
        await service.GenerateAsync("g","c","manager",false); await service.WaitForJobsAsync();
        Assert.Equal(1,generator.Runs);
    }

    [Fact]
    public async Task Restart_preserves_future_deadline_and_stops_an_interrupted_generation_from_restarting()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock); var room=await Create(service,24);
        await service.RecoverInterruptedAsync(); Assert.Equal("Scheduled",(await service.GetAsync("g","c"))!.Schedule!.State);
        await Db.WriteAsync(async connection=>{
            using var cmd=connection.CreateCommand();
            cmd.CommandText="UPDATE PreparationSchedules SET State='Started'; UPDATE RoomPreparations SET State='Validating';";
            await cmd.ExecuteNonQueryAsync();
        });
        await Service(scope,generator,clock).RecoverInterruptedAsync();
        Assert.Equal("Interrupted",(await service.GetAsync("g","c"))!.Schedule!.State);
        clock.Now+=TimeSpan.FromDays(5); await service.RunSchedulesOnceAsync(NoNotice); Assert.Equal(0,generator.Runs);
    }

    [Fact]
    public async Task Portal_managers_can_manage_the_preparation_without_access_to_other_players_yaml()
    {
        using var scope=new TestDatabaseScope(); var clock=new Clock(); var generator=new Generator();
        var service=Service(scope,generator,clock,(_,_,user)=>Task.FromResult(user=="manager"));
        await Create(service); await Ready(service);
        var previous=Declare.IsArchipelagoMode; Declare.IsArchipelagoMode=true;
        var user=DispatchProxy.Create<IGuildUser,PreparationTests.PreparationUserProxy>();
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app=builder.Build();
        PreparationWeb.Map(app,(g,c,token)=>Task.FromResult<AstPortalActor?>(g=="g" && c=="c" ?
            new(token,user,new AstAuthorizationContext(true,false,false,false,false,false,false,IsDelegatedGuildManager:token=="manager")) : null),service);
        try
        {
            await app.StartAsync();
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http=new HttpClient {BaseAddress=new Uri(address)};
            string Route(string actor)=>$"/api/portal/g/c/{actor}/preparation";
            using var view=JsonDocument.Parse(await http.GetStringAsync(Route("manager")));
            Assert.True(view.RootElement.GetProperty("canManage").GetBoolean());
            Assert.Empty(view.RootElement.GetProperty("files").EnumerateArray());
            var file=(await service.GetAsync("g","c"))!.Files.Single();
            Assert.Equal(HttpStatusCode.NotFound,(await http.GetAsync(Route("manager")+"/files/"+file.Id)).StatusCode);
            var preparation = (await service.GetAsync("g", "c"))!;
            using var schedule=new FormUrlEncodedContent(new Dictionary<string,string>{
                {"deadline",clock.Now.AddHours(48).ToOffset(TimeSpan.FromHours(-5)).ToString("O", CultureInfo.InvariantCulture)},
                {"preparationId",preparation.Id}, {"webHostUserId",Guid.NewGuid().ToString("D")} });
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsync(Route("manager")+"/schedule",schedule)).StatusCode);
            using var forged=new FormUrlEncodedContent(new Dictionary<string,string>{{"deadline",clock.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm")},{"userId","manager"}});
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsync(Route("outsider")+"/schedule",forged)).StatusCode);
            Assert.Equal(clock.Now.AddHours(48),(await service.GetAsync("g","c"))!.Schedule!.Deadline);
            using var disable = new FormUrlEncodedContent(new Dictionary<string,string>{{"deadline",""}});
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync(Route("manager")+"/schedule",disable)).StatusCode);
            Assert.Null((await service.GetAsync("g","c"))!.Schedule);
        }
        finally { await app.StopAsync(); Declare.IsArchipelagoMode=previous; }
    }

    [Theory]
    [InlineData("72")][InlineData("2026-02-30 20:00")][InlineData("2026-11-29 24:00")]
    [InlineData("29/11/2026 20:00")][InlineData("2026-11-29T20:00+25:00")][InlineData("2026-02-30T20:00:00.000Z")]
    public void Timer_rejects_invalid_deadlines(string input) => Assert.Throws<PreparationException>(()=>PreparationService.ParseTimerDeadline(input));
}
