using System.Net;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
using static BrewForge.Api.Tests.Infrastructure.PilotScenario;

namespace BrewForge.Api.Tests.Slice8;

public sealed class PilotExistingLiveApiTests
{
    [Fact]
    public async Task Later_pilot_can_admit_existing_live_version_once_with_current_coverage_without_reopening_launch()
    {
        await using var f = new BrewForgeApiFactory(); await f.InitializeAsync();
        using var rd = await f.ClientForAsync(TestUsers.RdManager);
        var old = await f.NewRunningPilotAsync();
        var before = await f.LaunchStatusAsync(old.RecipeId, "B01");
        await (await rd.PostAsync(old.Url + "/cancel", null)).ShouldBeAsync(HttpStatusCode.OK);
        var branch = old.BranchIds[0];
        var created = await (await rd.PostAsJsonAsync(Pilots,
            Body(old.VersionId, [branch], minCertifiedStaff: 3))).ShouldBeAsync(HttpStatusCode.Created);
        await f.StartPilotAsync(created.Id());
        await (await f.GoLiveAsync(created.Id(), branch)).ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-23");
        await (await rd.PostAsync($"{Pilots}/{created.Id()}/cancel", null)).ShouldBeAsync(HttpStatusCode.OK);
        created = await (await rd.PostAsJsonAsync(Pilots,
            Body(old.VersionId, [branch], minCertifiedStaff: 2))).ShouldBeAsync(HttpStatusCode.Created);
        await f.StartPilotAsync(created.Id());
        var joined = await (await f.GoLiveAsync(created.Id(), branch)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("LIVE", joined.GetProperty("branches")[0].GetProperty("readinessState").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.String, joined.GetProperty("branches")[0].GetProperty("wentLiveAt").ValueKind);
        await (await f.GoLiveAsync(created.Id(), branch)).ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "STATE_TRANSITION");
        Assert.Equal(before.GetRawText(), (await f.LaunchStatusAsync(old.RecipeId, "B01")).GetRawText());
    }
}
