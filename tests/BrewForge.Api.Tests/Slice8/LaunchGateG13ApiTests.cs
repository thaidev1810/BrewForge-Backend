using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Audit;
using BrewForge.Domain.MasterData;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.PilotScenario;
using static BrewForge.Api.Tests.Infrastructure.SalesScenario;

namespace BrewForge.Api.Tests.Slice8;

/// <summary>
/// G-13 of Review 2 through the API, workflow WF-04: the branch manager confirms readiness and opens the sale
/// (F-15, F-16, BR-45), a failed critical audit item suspends the sale until its corrective action closes
/// (F-16, BR-46, demo DS-05a), and DISCONTINUE also withdraws a suspended branch (F-18, demo DS-04c).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class LaunchGateG13ApiTests(BrewForgeApiFactory factory)
{
    private const string Audits = "/api/v1/branch-audits";
    private const string Actions = "/api/v1/corrective-actions";

    private static object CriticalFailure(string criterion = "Salted cream past its shelf life") =>
        new { criterion, expected = "<= 24 h", actual = "30 h", passed = false, critical = true };

    private async Task<JsonElement> FailAuditAsync(long branchId, long versionId)
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        return await (await auditor.PostAsJsonAsync(Audits,
                new { branchId, recipeVersionId = versionId, items = new[] { CriticalFailure() } }))
            .ShouldBeAsync(HttpStatusCode.Created);
    }

    private async Task CloseActionAsync(long actionId)
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        await (await auditor.PostAsJsonAsync($"{Actions}/{actionId}/close", new { note = "Re-audited, fixed" }))
            .ShouldBeAsync(HttpStatusCode.OK);
    }

    private Task<string?> StatusAsync(long recipeId, string branchCode) =>
        factory.LaunchStatusAsync(recipeId, branchCode).ContinueWith(t => t.Result.GetProperty("status").GetString());

    /// <summary>
    /// The suspension "happened" some days ago: its entry is written with that date, which only a test can do
    /// (the audit trail is append-only, so the entry of today stays and the earlier one comes first).
    /// </summary>
    private Task BackdateSuspensionAsync(long launchId, int days) =>
        factory.WithDbAsync(async db =>
        {
            db.AuditLogs.Add(new AuditLog(null, "BranchLaunchStatus", launchId, "SUSPEND", null,
                DateTimeOffset.UtcNow.AddDays(-days)));
            await db.SaveChangesAsync();
        });

    // ------------------------------------------------------------------ F-15, F-16: BR-45

    [Fact]
    public async Task TC_15_The_branch_manager_confirms_readiness_and_opens_the_sale_at_their_own_branch()
    {
        var pilot = await factory.NewPilotAsync(["B01", "B02"]);
        await factory.StartPilotAsync(pilot.PilotId);
        var (b01, b02) = (pilot.BranchIds[0], pilot.BranchIds[1]);
        var launchB01 = (await factory.LaunchStatusAsync(pilot.RecipeId, "B01")).Id();
        var launchB02 = (await factory.LaunchStatusAsync(pilot.RecipeId, "B02")).Id();
        using var branchManager = await factory.ClientForAsync(TestUsers.BranchManager);
        using var otherManager = await factory.ClientForAsync(TestUsers.BranchManagerB02);
        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);

        // DS-04b: a branch with one certified barista of the two it needs cannot confirm.
        await factory.CertifyStaffAsync(pilot, "B02", count: 1);
        await (await otherManager.PostAsync($"{LaunchStatuses}/{launchB02}/confirm-readiness", null))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-45");

        // B01 is covered, but its manager has not confirmed: the gate stays shut.
        await factory.CertifyStaffAsync(pilot, "B01", count: 2);
        await (await rdManager.PostAsync($"{pilot.Url}/branches/{b01}/go-live", null))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-45");

        // Another branch's manager neither confirms for B01 nor opens it.
        await (await otherManager.PostAsync($"{LaunchStatuses}/{launchB01}/confirm-readiness", null))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        await (await otherManager.PostAsync($"{pilot.Url}/branches/{b01}/go-live", null))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);

        var confirmed = await (await branchManager.PostAsync($"{LaunchStatuses}/{launchB01}/confirm-readiness", null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("READY", confirmed.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, confirmed.GetProperty("branchConfirmedAt").ValueKind);

        // DS-04a: the branch manager opens the sale at their branch.
        var opened = await (await branchManager.PostAsync($"{pilot.Url}/branches/{b01}/go-live", null))
            .ShouldBeAsync(HttpStatusCode.OK);
        var branches = opened.GetProperty("branches").EnumerateArray().ToDictionary(b => b.GetProperty("branchCode").GetString()!);
        Assert.Equal("LIVE", branches["B01"].GetProperty("readinessState").GetString());
        Assert.Equal("LIVE", await StatusAsync(pilot.RecipeId, "B01"));
        Assert.NotEqual(b02, b01);
    }

    // ------------------------------------------------------------------ F-16: BR-46

    [Fact]
    public async Task TC_16_A_failed_critical_item_suspends_the_sale_and_closing_the_action_resumes_it()
    {
        var drink = await factory.NewLiveDrinkAsync("B01");
        await factory.RecordSaleAsync(drink, Today.AddDays(-8), 40);

        var audit = await FailAuditAsync(drink.BranchId, drink.VersionId);
        Assert.Equal("FAILED", audit.GetProperty("result").GetString());
        var actionId = audit.GetProperty("correctiveActionId").GetInt64();
        Assert.Equal("SUSPENDED", await StatusAsync(drink.RecipeId, "B01"));

        // The branch manager is told.
        var managerId = await factory.UserIdAsync(TestUsers.BranchManager);
        Assert.True(await factory.WithDbAsync(db => db.Notifications.AnyAsync(n => n.UserId == managerId && n.Subject == "Sale suspended")));

        // Suspended five days ago: the days before it still take their sales, the days after it do not.
        var launchId = (await factory.LaunchStatusAsync(drink.RecipeId, "B01")).Id();
        await BackdateSuspensionAsync(launchId, 5);
        await factory.RecordSaleAsync(drink, Today.AddDays(-6), 35);
        await (await factory.PostSaleAsync(drink, Today.AddDays(-2), 30))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-46");
        var imported = await factory.ImportedAsync(Line(drink, Today.AddDays(-2), 30), Line(drink, Today.AddDays(-7), 30));
        Assert.Equal((1, 1), (imported.GetProperty("accepted").GetInt32(), imported.GetProperty("rejected").GetInt32()));

        // DS-05a: the action is worked on and closed after the re-audit; the sale resumes.
        using var branchManager = await factory.ClientForAsync(TestUsers.BranchManager);
        await (await branchManager.PostAsync($"{Actions}/{actionId}/start", null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("SUSPENDED", await StatusAsync(drink.RecipeId, "B01"));
        await CloseActionAsync(actionId);
        Assert.Equal("LIVE", await StatusAsync(drink.RecipeId, "B01"));

        await factory.RecordSaleAsync(drink, Today, 25);
        // The days it was suspended stay closed after it resumed.
        await (await factory.PostSaleAsync(drink, Today.AddDays(-2), 30))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "BR-46");
    }

    [Fact]
    public async Task TC_16_A_failed_audit_without_a_failed_critical_item_does_not_suspend_the_sale()
    {
        var drink = await factory.NewLiveDrinkAsync("B01");
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        var audit = await (await auditor.PostAsJsonAsync(Audits, new
        {
            branchId = drink.BranchId, recipeVersionId = drink.VersionId,
            items = new[] { new { criterion = "Garnish", expected = "2 leaves", actual = "none", passed = false, critical = false } },
        })).ShouldBeAsync(HttpStatusCode.Created);

        Assert.Equal("FAILED", audit.GetProperty("result").GetString());
        Assert.Equal("LIVE", await StatusAsync(drink.RecipeId, "B01"));
    }

    [Fact]
    public async Task TC_16_The_sale_stays_suspended_while_another_open_action_holds_the_same_drink()
    {
        var drink = await factory.NewLiveDrinkAsync("B01");
        var first = (await FailAuditAsync(drink.BranchId, drink.VersionId)).GetProperty("correctiveActionId").GetInt64();
        var second = (await FailAuditAsync(drink.BranchId, drink.VersionId)).GetProperty("correctiveActionId").GetInt64();

        await CloseActionAsync(first);
        Assert.Equal("SUSPENDED", await StatusAsync(drink.RecipeId, "B01"));

        await CloseActionAsync(second);
        Assert.Equal("LIVE", await StatusAsync(drink.RecipeId, "B01"));
    }

    // ------------------------------------------------------------------ F-18

    [Fact]
    public async Task TC_18_DISCONTINUE_withdraws_a_suspended_branch_too_and_retires_the_product()
    {
        var pilot = await factory.NewFinishedPilotAsync();
        var adminId = await factory.UserIdAsync(TestUsers.Admin);
        var productId = await factory.WithDbAsync(async db =>
        {
            var product = Product.Create($"P{pilot.RecipeId}", "Pilot drink", null, pilot.RecipeId, null, null, adminId,
                DateTimeOffset.UtcNow);
            db.Products.Add(product);
            await db.SaveChangesAsync();
            return product.Id;
        });

        // DS-04c: B02 was suspended by a failed audit before the decision.
        await FailAuditAsync(pilot.BranchIds[1], pilot.VersionId);
        Assert.Equal("SUSPENDED", await StatusAsync(pilot.RecipeId, "B02"));

        await (await factory.DecideAsync(pilot.PilotId, "DISCONTINUE")).ShouldBeAsync(HttpStatusCode.OK);

        Assert.Equal("WITHDRAWN", await StatusAsync(pilot.RecipeId, "B01"));
        Assert.Equal("WITHDRAWN", await StatusAsync(pilot.RecipeId, "B02"));
        Assert.Equal(CatalogStatus.Inactive, await factory.WithDbAsync(db =>
            db.Products.IgnoreQueryFilters().Where(p => p.Id == productId).Select(p => p.Status).SingleAsync()));
    }
}
