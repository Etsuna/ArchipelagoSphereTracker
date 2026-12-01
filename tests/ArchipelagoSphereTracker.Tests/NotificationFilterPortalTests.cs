using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Discord;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

public sealed class NotificationFilterPortalTests
{
    private const string Yaml = "name: Alice\ngame: Hollow Knight\nHollow Knight: {}\n";
    private sealed class Generator : IPreparationGenerator
    {
        public Task<PreparationGenerationResult> RunAsync(string input, string output, bool testOnly, bool skip)
            => Task.FromResult(new PreparationGenerationResult(true,"Valid"));
    }
    private static PreparationService Service(TestDatabaseScope scope)
        => new(new Generator(),Path.Combine(scope.BaseDirectory,"preparations"));
    private static async Task Upload(PreparationService service, string user, string content = Yaml)
    {
        await service.JoinAsync("g","prep",user,user);
        await service.UploadAsync("g","prep",user,"player.yaml",content);
        await service.WaitForJobsAsync();
    }

    [Fact]
    public async Task Preparation_filters_are_private_persistent_and_only_editable_for_own_valid_games()
    {
        using var scope = new TestDatabaseScope();
        var service = Service(scope);
        await service.CreateAsync("g","parent","prep","owner","Preparation",false);
        await Upload(service,"alice");
        await Upload(service,"bob",Yaml.Replace("Hollow Knight","Other Game"));
        await service.ReadyAsync("g","prep","alice",true);
        await service.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","17");
        await service.SetNotificationFilterAsync("g","prep","bob","Other Game","31");
        await Assert.ThrowsAsync<PreparationException>(() => service.SetNotificationFilterAsync("g","prep","alice","Other Game","1"));
        await Assert.ThrowsAsync<PreparationException>(() => service.SetNotificationFilterAsync("g","prep","owner","Other Game","1"));
        await Assert.ThrowsAsync<PreparationException>(() => service.SetNotificationFilterAsync("other","prep","alice","Hollow Knight","1"));
        await Assert.ThrowsAsync<PreparationException>(() => service.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","32"));
        var restarted = Service(scope);
        var room = (await restarted.GetAsync("g","prep"))!;
        Assert.True(room.Participants.Single(player => player.UserId == "alice").Ready);
        Assert.Equal("17",room.Participants.Single(player => player.UserId == "alice").NotificationFilters["Hollow Knight"]);
        using var view = JsonDocument.Parse(JsonSerializer.Serialize(PreparationWeb.View(room,"alice",restarted)));
        var filter = Assert.Single(view.RootElement.GetProperty("notificationFilters").EnumerateArray());
        Assert.Equal("Hollow Knight",filter.GetProperty("game").GetString());
        Assert.Equal("17",filter.GetProperty("filter").GetString());
        await TrackingDeliveryAccessTests.ExecuteAsync("UPDATE PreparationFiles SET Validation='Invalid' WHERE UserId='alice';");
        await Assert.ThrowsAsync<PreparationException>(() => restarted.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","1"));
        room = (await restarted.GetAsync("g","prep"))!;
        using var invalidView = JsonDocument.Parse(JsonSerializer.Serialize(PreparationWeb.View(room,"alice",restarted)));
        Assert.Empty(invalidView.RootElement.GetProperty("notificationFilters").EnumerateArray());
        await TrackingDeliveryAccessTests.ExecuteAsync("UPDATE PreparationFiles SET Validation='Valid'; UPDATE RoomPreparations SET State='Generating';");
        await Assert.ThrowsAsync<PreparationException>(() => restarted.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","1"));
    }

    [Fact]
    public async Task Weighted_yaml_games_and_old_saved_slots_offer_the_actual_game_choices()
    {
        using var scope = new TestDatabaseScope();
        var service = Service(scope);
        await service.CreateAsync("g","parent","prep","owner","Preparation",false);
        await Upload(service,"alice","name: Alice\ngame:\n  Hollow Knight: 50\n  Another Game: 50\n");
        await service.SetNotificationFilterAsync("g","prep","alice","Another Game","21");
        // Existing databases have display-only slots without the new Games field.
        await TrackingDeliveryAccessTests.ExecuteAsync("UPDATE PreparationFiles SET SlotsJson='[{\"Name\":\"Alice\",\"Game\":\"Hollow Knight / Another Game\"}]';");
        var room = (await Service(scope).GetAsync("g","prep"))!;
        Assert.Equal(new[] {"Another Game","Hollow Knight"},PreparationService.NotificationGames(room,"alice"));
        Assert.Equal("21",room.Participants.Single().NotificationFilters["Another Game"]);
        await service.LeaveAsync("g","prep","alice");
        Assert.Equal(0,await TestDatabaseScope.CountRowsAsync("PreparationNotificationFilters"));
    }

    [Fact]
    public async Task Prepared_aliases_inherit_the_owners_game_filter_and_retries_preserve_later_edits()
    {
        using var scope = new TestDatabaseScope();
        var service = Service(scope);
        await service.CreateAsync("g","parent","prep","owner","Preparation",false);
        await Upload(service,"alice");
        await Upload(service,"bob");
        await service.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","17");
        await service.SetNotificationFilterAsync("g","prep","bob","Hollow Knight","31");
        var room = (await Service(scope).GetAsync("g","prep"))!;
        var filters = room.Participants.ToDictionary(player => player.UserId,player => player.NotificationFilters);
        var slots = new[] {(1,"ResolvedAlice","Hollow Knight"),(2,"ResolvedBob","Hollow Knight"),(3,"OtherAlice","Unconfigured Game")};
        var owners = new Dictionary<int,string> {[1]="alice",[2]="bob",[3]="alice"};
        Assert.Equal(3,await UrlClass.RegisterPreparedAliasesAsync("g","tracking",slots,owners,filters));
        Assert.Equal(new[] {new ReceiverAliasFilter("OtherAlice","0"),new ReceiverAliasFilter("ResolvedAlice","17")},
            await ReceiverAliasesCommands.GetReceiverFiltersForUserAsync("g","tracking","alice"));
        Assert.Equal("31",Assert.Single(await ReceiverAliasesCommands.GetReceiverFiltersForUserAsync("g","tracking","bob")).Flag);
        Assert.True(await ReceiverAliasesCommands.UpdateReceiverFilterForUserAsync("g","tracking","ResolvedAlice","alice","1"));
        await UrlClass.RegisterPreparedAliasesAsync("g","tracking",slots,owners,filters);
        Assert.Equal("1",(await ReceiverAliasesCommands.GetReceiverFiltersForUserAsync("g","tracking","alice")).Single(row => row.Receiver=="ResolvedAlice").Flag);
        Assert.Equal(3,await TestDatabaseScope.CountRowsAsync("RecapListTable"));
    }

    [Fact]
    public async Task Alias_filter_http_actions_use_the_authenticated_owner_and_preserve_shared_alias_recaps()
    {
        using var scope = new TestDatabaseScope();
        await ReceiverAliasesCommands.InsertReceiverAlias("g","tracking","Shared","alice","0");
        await ReceiverAliasesCommands.InsertReceiverAlias("g","tracking","Shared","bob","31");
        await ReceiverAliasesCommands.InsertReceiverAlias("g","tracking","AliceTwo","alice","21");
        await AliasChoicesCommands.AddOrReplaceAliasChoiceAsync("g","tracking",[(1,"Shared","Game A"),(2,"AliceTwo","Game B")]);
        await AliasChoicesCommands.AddOrReplaceAliasChoiceAsync("other-guild","other-room",[(1,"Shared","Unrelated game")]);
        await RecapListCommands.AddOrEditRecapListAsync("g","tracking","alice","Shared");
        await RecapListCommands.AddOrEditRecapListItemsAsync("g","tracking","alice","Shared",new List<DisplayedItem>{new() {Item="Existing Item"}});
        var before = await ReceiverAliasesCommands.GetUserAliasesWithItemsAsync("g","tracking","alice");
        var appBuilder = WebApplication.CreateBuilder();
        appBuilder.Logging.ClearProviders(); appBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = appBuilder.Build();
        var user = DispatchProxy.Create<IGuildUser,PreparationTests.PreparationUserProxy>();
        PortalAliasFilters.Map(app,(g,c,token) => Task.FromResult<AstPortalActor?>(g=="g" && c=="tracking" && token!="invalid"
            ? new(token,user,new AstAuthorizationContext(true,false,false,false,false,false,false)) : null));
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient {BaseAddress=new Uri(address)};
            string Route(string actor) => $"/api/portal/g/tracking/{actor}/alias";
            FormUrlEncodedContent Form(string flag) => new(new Dictionary<string,string> {["alias"]="Shared",["filter"]=flag,["userId"]="bob"});
            using (var form=Form("17")) Assert.Equal(HttpStatusCode.OK,(await http.PostAsync(Route("alice")+"/filter",form)).StatusCode);
            using (var form=Form("1")) Assert.Equal(HttpStatusCode.NotFound,(await http.PostAsync(Route("outsider")+"/filter",form)).StatusCode);
            using (var form=Form("1")) Assert.Equal(HttpStatusCode.NotFound,(await http.PostAsync(Route("invalid")+"/filter",form)).StatusCode);
            foreach (var flag in new[] {"-1","32","bad","", "1.5"})
                using (var form=Form(flag)) Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsync(Route("alice")+"/filter",form)).StatusCode);
            Assert.Equal("31",Assert.Single(await ReceiverAliasesCommands.GetReceiverFiltersForUserAsync("g","tracking","bob")).Flag);
            var after = await ReceiverAliasesCommands.GetUserAliasesWithItemsAsync("g","tracking","alice");
            Assert.Equal(before["Shared"],after["Shared"]);
            using var view = JsonDocument.Parse(await http.GetStringAsync(Route("alice")+"/filters"));
            var entries = view.RootElement.GetProperty("filters").EnumerateArray().ToArray();
            Assert.Equal(2,entries.Length);
            var entry = Assert.Single(entries,item => item.GetProperty("alias").GetString()=="Shared");
            Assert.Equal("Game A",entry.GetProperty("game").GetString());
            Assert.Equal("17",entry.GetProperty("filter").GetString());
            var otherGame = Assert.Single(entries,item => item.GetProperty("alias").GetString()=="AliceTwo");
            Assert.Equal("Game B",otherGame.GetProperty("game").GetString());
            Assert.Equal("21",otherGame.GetProperty("filter").GetString());
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task A_players_preparation_games_keep_independent_filters_after_restart()
    {
        using var scope = new TestDatabaseScope();
        var service = Service(scope);
        await service.CreateAsync("g","parent","prep","owner","Preparation",false);
        await Upload(service,"alice");
        await service.UploadAsync("g","prep","alice","other.yaml",Yaml.Replace("Hollow Knight","Other Game"));
        await service.WaitForJobsAsync();
        await service.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","17");
        await service.SetNotificationFilterAsync("g","prep","alice","Other Game","21");
        await service.SetNotificationFilterAsync("g","prep","alice","Hollow Knight","1");
        var room = (await Service(scope).GetAsync("g","prep"))!;
        var filters = Assert.Single(room.Participants).NotificationFilters;
        Assert.Equal(2,filters.Count);
        Assert.Equal("1",filters["Hollow Knight"]);
        Assert.Equal("21",filters["Other Game"]);
    }

    [Fact]
    public async Task Preparation_filter_http_action_rejects_another_players_game_and_forged_owner()
    {
        using var scope = new TestDatabaseScope();
        var service = Service(scope);
        await service.CreateAsync("g","parent","prep","owner","Preparation",false);
        await Upload(service,"alice");
        await Upload(service,"bob",Yaml.Replace("Hollow Knight","Other Game"));
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app=builder.Build();
        var user=DispatchProxy.Create<IGuildUser,PreparationTests.PreparationUserProxy>();
        PreparationWeb.Map(app,(g,c,token) => Task.FromResult<AstPortalActor?>(g=="g" && c=="prep"
            ? new(token,user,new AstAuthorizationContext(true,false,false,false,false,false,false,IsDelegatedGuildManager:token=="owner")) : null),service);
        var previous=Declare.IsArchipelagoMode; Declare.IsArchipelagoMode=true;
        try
        {
            await app.StartAsync();
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http=new HttpClient {BaseAddress=new Uri(address)};
            FormUrlEncodedContent Form(string game) => new(new Dictionary<string,string> {["game"]=game,["filter"]="17",["userId"]="bob"});
            using (var form=Form("Hollow Knight")) Assert.Equal(HttpStatusCode.OK,(await http.PostAsync("/api/portal/g/prep/alice/preparation/filter",form)).StatusCode);
            using (var form=Form("Other Game")) Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsync("/api/portal/g/prep/alice/preparation/filter",form)).StatusCode);
            using (var form=Form("Other Game")) Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsync("/api/portal/g/prep/owner/preparation/filter",form)).StatusCode);
            var room=(await service.GetAsync("g","prep"))!;
            Assert.Empty(room.Participants.Single(player => player.UserId=="bob").NotificationFilters);
        }
        finally { await app.StopAsync(); Declare.IsArchipelagoMode=previous; }
    }
}
