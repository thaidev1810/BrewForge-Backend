using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Audit;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.PilotScenario;
using static BrewForge.Api.Tests.Infrastructure.SalesScenario;

namespace BrewForge.Api.Tests.Slice8;

/// <summary>
/// WF-04 (open a new drink at a branch), the points of the flow the earlier slices did not pin down: a pilot is
/// cancelled only as a DRAFT, the branch managers are told when it starts and see the pilot to open the sale
/// through, only the R&amp;D manager withdraws, a non-critical action does not hold a resumed sale, the days a
/// branch could not sell are not counted against it, the R&amp;D manager is told when the pilot ends, and the
/// decision is taken once (BR-28 of the flow).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class Wf04FlowApiTests(BrewForgeApiFactory factory)
{
    private const string Audits = "/api/v1/branch-audits";
    private const string Actions = "/api/v1/corrective-actions";

    private async Task<JsonElement> AuditAsync(long branchId, long versionId, bool critical)
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        return await (await auditor.PostAsJsonAsync(Audits, new
        {
            branchId, recipeVersionId = versionId,
            items = new[] { new { criterion = critical ? "Cream past shelf life" : "Garnish", expected = "ok", actual = "not ok", passed = false, critical } },
        })).ShouldBeAsync(HttpStatusCode.Created);
    }

    private Task LogLaunchChangeAsync(long launchId, string action, int daysAgo) =>
        factory.WithDbAsync(async db =>
        {
            db.AuditLogs.Add(new AuditLog(null, "BranchLaunchStatus", launchId, action, null,
                DateTimeOffset.UtcNow.AddDays(-daysAgo)));
            await db.SaveChangesAsync();
        });

    [Fact]
    public async Task Stage1_only_a_draft_pilot_is_cancelled()
    {
        using var manager = await factory.ClientForAsync(TestUsers.RdManager);
        var running = await factory.NewRunningPilotAsync(["B01"]);

        await (await manager.PostAsync($"{running.Url}/cancel", null))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "STATE_TRANSITION");
        Assert.Equal("RUNNING", (await factory.GetPilotAsync(running.PilotId)).GetProperty("state").GetString());

        var draft = await factory.NewPilotAsync(["B01"]);
        var cancelled = await (await manager.PostAsync($"{draft.Url}/cancel", null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("CANCELLED", cancelled.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Stage2_and_3_branch_managers_are_told_and_see_the_pilot_that_opens_their_drink()
    {
        var pilot = await factory.NewPilotAsync(["B01", "B02"]);
        await factory.CertifyStaffAsync(pilot, "B01");
        await factory.StartPilotAsync(pilot.PilotId);

        var b01Manager = await factory.UserIdAsync(TestUsers.BranchManager);
        var b02Manager = await factory.UserIdAsync(TestUsers.BranchManagerB02);
        var notices = await factory.WithDbAsync(db => db.Notifications
            .Where(n => n.Subject == "Pilot started" && (n.UserId == b01Manager || n.UserId == b02Manager))
            .Select(n => new { n.UserId, n.Message }).ToListAsync());
        Assert.Contains(notices, n => n.UserId == b01Manager && n.Message.Contains("confirm readiness"));
        Assert.Contains(notices, n => n.UserId == b02Manager && n.Message.Contains("needs"));

        // The branch manager sees, on the launch status of their branch, the pilot through which it opens.
        var row = await factory.LaunchStatusAsync(pilot.RecipeId, "B01");
        Assert.Equal(pilot.PilotId, row.GetProperty("pilotId").GetInt64());
        Assert.Equal("RUNNING", row.GetProperty("pilotState").GetString());
        Assert.Equal("READY", row.GetProperty("status").GetString());
        Assert.Equal("PREPARING", (await factory.LaunchStatusAsync(pilot.RecipeId, "B02")).GetProperty("status").GetString());

        // The readiness view names the branch and says that it still waits for its manager.
        var readiness = await (await (await factory.ClientForAsync(TestUsers.RdManager)).GetAsync($"{pilot.Url}/readiness"))
            .ShouldBeAsync(HttpStatusCode.OK);
        var first = readiness.GetProperty("branches")[0];
        Assert.False(string.IsNullOrEmpty(first.GetProperty("branchName").GetString()));
        Assert.True(first.GetProperty("hasManager").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("branchConfirmedAt").ValueKind);
    }

    [Fact]
    public async Task Stage5_only_the_RD_manager_withdraws_and_a_suspended_drink_can_be_withdrawn()
    {
        var drink = await factory.NewLiveDrinkAsync("B01");
        var launchId = (await factory.LaunchStatusAsync(drink.RecipeId, "B01")).Id();
        await AuditAsync(drink.BranchId, drink.VersionId, critical: true);
        Assert.Equal("SUSPENDED", (await factory.LaunchStatusAsync(drink.RecipeId, "B01")).GetProperty("status").GetString());

        using var branchManager = await factory.ClientForAsync(TestUsers.BranchManager);
        await (await branchManager.PostAsync($"{LaunchStatuses}/{launchId}/withdraw", null))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);

        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);
        var withdrawn = await (await rdManager.PostAsync($"{LaunchStatuses}/{launchId}/withdraw", null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("WITHDRAWN", withdrawn.GetProperty("status").GetString());

        var managerId = await factory.UserIdAsync(TestUsers.BranchManager);
        Assert.True(await factory.WithDbAsync(db => db.Notifications.AnyAsync(n => n.UserId == managerId && n.Subject == "Drink withdrawn")));
    }

    [Fact]
    public async Task Stage5_an_open_non_critical_action_does_not_hold_the_sale_once_the_critical_one_closes()
    {
        var drink = await factory.NewLiveDrinkAsync("B01");
        var critical = (await AuditAsync(drink.BranchId, drink.VersionId, critical: true)).GetProperty("correctiveActionId").GetInt64();
        var minor = (await AuditAsync(drink.BranchId, drink.VersionId, critical: false)).GetProperty("correctiveActionId").GetInt64();
        Assert.NotEqual(critical, minor);

        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        await (await auditor.PostAsJsonAsync($"{Actions}/{critical}/close", new { note = "Retrained" })).ShouldBeAsync(HttpStatusCode.OK);

        Assert.Equal("LIVE", (await factory.LaunchStatusAsync(drink.RecipeId, "B01")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Stage6_days_the_branch_could_not_sell_are_not_held_against_it_and_the_end_is_announced()
    {
        var pilot = await factory.NewRunningPilotAsync(["B01", "B02"], [Absolute(40)]);
        await factory.TimePassesAsync(pilot);
        // B01 was suspended ten days ago and resumed eight days ago: nine days ago it sold nothing.
        var launchB01 = (await factory.LaunchStatusAsync(pilot.RecipeId, "B01")).Id();
        await LogLaunchChangeAsync(launchB01, "SUSPEND", 10);
        await LogLaunchChangeAsync(launchB01, "RESUME", 8);

        await factory.SellAsync(pilot.DrinkAt("B01"), Today.AddDays(-14), Today.AddDays(-10), 50);
        await factory.SellAsync(pilot.DrinkAt("B01"), Today.AddDays(-8), Today.AddDays(-1), 50);
        await factory.SellAsync(pilot.DrinkAt("B02"), Today.AddDays(-14), Today.AddDays(-1), 45);

        var evaluation = await factory.EvaluationAsync(pilot.PilotId);
        Assert.Equal("ENDED", evaluation.GetProperty("state").GetString());
        var b01 = evaluation.GetProperty("byBranch").EnumerateArray().Single(b => b.GetProperty("branchId").GetInt64() == pilot.BranchIds[0]);
        Assert.Equal((13, 13, true, "PASS"), (b01.GetProperty("expectedDays").GetInt32(), b01.GetProperty("tradingDays").GetInt32(),
            b01.GetProperty("coverageComplete").GetBoolean(), b01.GetProperty("verdict").GetString()));
        Assert.Equal("PASS", evaluation.GetProperty("overall").GetString());

        var rdManager = await factory.UserIdAsync(TestUsers.RdManager);
        Assert.True(await factory.WithDbAsync(db => db.Notifications.AnyAsync(n => n.UserId == rdManager && n.Subject == "Pilot ended")));

        // Decided once; the second attempt is refused (BR-28 of WF-04).
        await (await factory.DecideAsync(pilot.PilotId, "ROLLOUT")).ShouldBeAsync(HttpStatusCode.OK);
        await (await factory.DecideAsync(pilot.PilotId, "DISCONTINUE")).ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-28");
    }

    [Fact]
    public async Task Stage6_a_branch_missing_a_selling_day_is_incomplete_and_left_out_of_the_score()
    {
        var pilot = await factory.NewRunningPilotAsync(["B01", "B02"], [Absolute(40)]);
        await factory.TimePassesAsync(pilot);
        await factory.SellAsync(pilot.DrinkAt("B01"), Today.AddDays(-14), Today.AddDays(-1), 50);
        // B02 reports 13 of its 14 days, at a level that would fail the criterion.
        await factory.SellAsync(pilot.DrinkAt("B02"), Today.AddDays(-14), Today.AddDays(-2), 10);

        var evaluation = await factory.EvaluationAsync(pilot.PilotId);
        var b02 = evaluation.GetProperty("byBranch").EnumerateArray().Single(b => b.GetProperty("branchId").GetInt64() == pilot.BranchIds[1]);
        Assert.Equal("INCOMPLETE", b02.GetProperty("verdict").GetString());
        Assert.False(evaluation.GetProperty("coverageComplete").GetBoolean());
        Assert.Equal("PASS", evaluation.GetProperty("overall").GetString());
        Assert.Equal(50m, evaluation.GetProperty("criteria")[0].GetProperty("actual").GetDecimal());
    }
}
