using System.Net;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.PilotScenario;

namespace BrewForge.Api.Tests.Slice8;

public sealed class PilotDemoApiTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    [Fact]
    public async Task Disabled_is_default_and_server_rejects_direct_demo_creation()
    {
        await using var f = new BrewForgeApiFactory(); await f.InitializeAsync();
        using var rd = await f.ClientForAsync(TestUsers.RdManager);
        var capability = await (await rd.GetAsync(Pilots + "/capabilities")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(capability.GetProperty("demoTenMinutes").GetBoolean());
        var (_, version) = await f.NewReleasedRecipeAsync();
        await (await rd.PostAsJsonAsync(Pilots, DemoBody(version, await f.BranchIdAsync("B01"))))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "DEMO_DISABLED");
    }

    [Fact]
    public async Task Server_deadline_lazy_end_races_and_decision_are_single_and_normal_pilot_is_unchanged()
    {
        var clock = new Clock(new DateTimeOffset(2026,11,26,9,0,0,TimeSpan.Zero));
        await using var prep = new BrewForgeApiFactory(); await prep.InitializeAsync();
        var rdManagerToken = (await prep.LoginAsync(TestUsers.RdManager)).AccessToken;
        var rdSpecialistToken = (await prep.LoginAsync(TestUsers.RdSpecialist)).AccessToken;
        var traineeToken = (await prep.LoginAsync(TestUsers.Trainee)).AccessToken;
        await using var f = new BrewForgeApiFactory(); f.UseExistingDatabase(prep.TestDatabaseName); f.EnablePilotDemo(); f.UsePilotClock(clock); await f.InitializeAsync();
        f.SeedAccessToken(TestUsers.RdManager, rdManagerToken); f.SeedAccessToken(TestUsers.RdSpecialist, rdSpecialistToken); f.SeedAccessToken(TestUsers.Trainee, traineeToken);
        using var rd = await f.ClientForAsync(TestUsers.RdManager); using var other = await f.ClientForAsync(TestUsers.RdManager);
        using var trainee = await f.ClientForAsync(TestUsers.Trainee);
        var (_, version) = await f.NewReleasedRecipeAsync(); var branch = await f.BranchIdAsync("B01");
        await (await trainee.PostAsJsonAsync(Pilots, DemoBody(version,branch))).ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        var created = await (await rd.PostAsJsonAsync(Pilots, DemoBody(version,branch))).ShouldBeAsync(HttpStatusCode.Created);
        var id = created.Id(); var url = Pilots + "/" + id;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, created.GetProperty("demoEndsAt").ValueKind);
        clock.Now = clock.Now.AddMinutes(7); // Waiting in DRAFT does not use the presentation window.
        var started = await (await rd.PostAsync(url+"/start",null)).ShouldBeAsync(HttpStatusCode.OK);
        var end = started.GetProperty("demoEndsAt").GetDateTimeOffset();
        Assert.Equal(clock.Now.AddMinutes(10),end);
        await (await rd.PutAsJsonAsync(url,DemoBody(version,branch))).ShouldBeErrorAsync(HttpStatusCode.Conflict,rule:"BR-26");
        clock.Now=end.AddTicks(-10);
        var before=await(await rd.GetAsync(url)).ShouldBeAsync(HttpStatusCode.OK);Assert.Equal("RUNNING",before.GetProperty("state").GetString());
        await(await rd.PostAsJsonAsync(url+"/decision",new{decision="ROLLOUT"})).ShouldBeErrorAsync(HttpStatusCode.Conflict,rule:"BR-27");
        clock.Now=end;
        var endedReads=await Task.WhenAll(rd.GetAsync(url),other.GetAsync(url));
        foreach(var response in endedReads)Assert.Equal("ENDED",(await response.ShouldBeAsync(HttpStatusCode.OK)).GetProperty("state").GetString());
        var race=await Task.WhenAll(rd.PostAsJsonAsync(url+"/decision",new{decision="ROLLOUT"}),other.PostAsJsonAsync(url+"/decision",new{decision="ROLLOUT"}));
        Assert.Single(race,r=>r.StatusCode==HttpStatusCode.OK);Assert.Single(race,r=>r.StatusCode==HttpStatusCode.Conflict);
        clock.Now=end.AddMinutes(1);
        await(await rd.PostAsJsonAsync(url+"/decision",new{decision="REVISE"})).ShouldBeErrorAsync(HttpStatusCode.Conflict,rule:"BR-27");
        Assert.Equal(1,await f.WithDbAsync(db=>db.AuditLogs.CountAsync(a=>a.EntityType=="PilotProgram"&&a.EntityId==id&&a.Action=="END")));
        Assert.Equal(1,await f.WithDbAsync(db=>db.AuditLogs.CountAsync(a=>a.EntityType=="PilotProgram"&&a.EntityId==id&&a.Action=="DECIDE")));
        var normal=await f.NewPilotAsync();var normalStarted=await(await rd.PostAsync(normal.Url+"/start",null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(normalStarted.GetProperty("isDemo").GetBoolean());Assert.Equal(System.Text.Json.JsonValueKind.Null,normalStarted.GetProperty("demoEndsAt").ValueKind);
        var date=normalStarted.GetProperty("endDate").GetDateTime();clock.Now=new DateTimeOffset(date,TimeSpan.FromHours(7)).AddHours(23).AddMinutes(59);
        Assert.Equal("RUNNING",(await(await rd.GetAsync(normal.Url)).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("state").GetString());
        clock.Now=new DateTimeOffset(date.AddDays(1),TimeSpan.FromHours(7));
        Assert.Equal("ENDED",(await(await rd.GetAsync(normal.Url)).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("state").GetString());
        // Updating a draft and starting it share a lock: an update cannot read DRAFT,
        // wait for Start to freeze it, then overwrite its criteria after Start commits.
        var (_, concurrentVersion) = await f.NewReleasedRecipeAsync();
        var concurrent = await(await rd.PostAsJsonAsync(Pilots,DemoBody(concurrentVersion,branch))).ShouldBeAsync(HttpStatusCode.Created);
        var concurrentUrl = Pilots + "/" + concurrent.Id();
        var startRace = rd.PostAsync(concurrentUrl+"/start",null);
        var updateRace = other.PutAsJsonAsync(concurrentUrl,new{recipeVersionId=concurrentVersion,name="Concurrent criteria9",startDate="2026-11-26",endDate="2026-11-26",minCertifiedStaff=1,branchIds=new[]{branch},criteria=new[]{Absolute(9)},demoTenMinutes=true});
        var frozenAtStart = await(await startRace).ShouldBeAsync(HttpStatusCode.OK);
        var updated = await updateRace;
        Assert.Contains(updated.StatusCode,new[]{HttpStatusCode.OK,HttpStatusCode.Conflict});
        var frozen = await(await rd.GetAsync(concurrentUrl)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("RUNNING",frozen.GetProperty("state").GetString());
        Assert.Equal(frozenAtStart.GetProperty("criteria").GetRawText(),frozen.GetProperty("criteria").GetRawText());
        await(await other.PutAsJsonAsync(concurrentUrl,DemoBody(concurrentVersion,branch))).ShouldBeErrorAsync(HttpStatusCode.Conflict,rule:"BR-26");
    }

    [Fact]
    public async Task Draft_is_not_ended_by_the_demo_deadline_and_a_failed_start_has_no_partial_effects()
    {
        // Ten minutes would cross the UTC+7 business-day boundary, so Start must
        // reject before changing state, planning launches, or writing a START audit.
        var clock = new Clock(new DateTimeOffset(2026, 11, 26, 16, 55, 0, TimeSpan.Zero));
        await using var prep = new BrewForgeApiFactory(); await prep.InitializeAsync();
        var rdManagerToken = (await prep.LoginAsync(TestUsers.RdManager)).AccessToken;
        var rdSpecialistToken = (await prep.LoginAsync(TestUsers.RdSpecialist)).AccessToken;
        await using var f = new BrewForgeApiFactory(); f.UseExistingDatabase(prep.TestDatabaseName); f.EnablePilotDemo(); f.UsePilotClock(clock); await f.InitializeAsync();
        f.SeedAccessToken(TestUsers.RdManager, rdManagerToken); f.SeedAccessToken(TestUsers.RdSpecialist, rdSpecialistToken);
        using var rd = await f.ClientForAsync(TestUsers.RdManager);
        var (_, version) = await f.NewReleasedRecipeAsync();
        var branch = await f.BranchIdAsync("B01");
        var created = await (await rd.PostAsJsonAsync(Pilots, DemoBody(version, branch))).ShouldBeAsync(HttpStatusCode.Created);
        var id = created.Id(); var url = Pilots + "/" + id;

        var failed = await rd.PostAsync(url + "/start", null);
        await failed.ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "DEMO_DAY_BOUNDARY");
        var afterFailure = await (await rd.GetAsync(url)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("DRAFT", afterFailure.GetProperty("state").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, afterFailure.GetProperty("demoStartedAt").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, afterFailure.GetProperty("demoEndsAt").ValueKind);
        Assert.Empty(await f.LaunchStatusesAsync(created.GetProperty("recipeId").GetInt64()));
        Assert.Equal(0, await f.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.EntityType == "PilotProgram" && a.EntityId == id && a.Action == "START")));

        // Even after the business date and an entire demo window have passed,
        // only RUNNING pilots are eligible for lazy end processing.
        clock.Now = clock.Now.AddDays(2);
        var stillDraft = await (await rd.GetAsync(url)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("DRAFT", stillDraft.GetProperty("state").GetString());
        Assert.Equal(0, await f.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.EntityType == "PilotProgram" && a.EntityId == id && a.Action == "END")));
    }

    private static object DemoBody(long version,long branch)=>new{recipeVersionId=version,name="Ten minute isolated test",startDate="2026-11-26",endDate="2026-11-26",minCertifiedStaff=1,branchIds=new[]{branch},criteria=new[]{Absolute(5)},demoTenMinutes=true};
}
