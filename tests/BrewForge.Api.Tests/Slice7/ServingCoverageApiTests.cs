using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Common;
using BrewForge.Domain.MasterData;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Api.Tests.Slice7;

public sealed class ServingCoverageApiTests
{
    private const string Inventory = "/api/v1/branch-inventory";
    private static string Key() => Guid.NewGuid().ToString("N");
    private static JsonElement Serving(JsonElement view, long recipeId) => view.GetProperty("serving").EnumerateArray().Single(s => s.GetProperty("recipeId").GetInt64() == recipeId);

    private static async Task Supply(BrewForgeApiFactory f, long versionId)
    {
        using var bm = await f.ClientForAsync(TestUsers.BranchManager);
        var version = await f.GetVersionAsync(versionId);
        foreach (var equipment in version.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("equipmentClass").GetString()).Where(s => s != null).Distinct())
            await (await bm.PostAsJsonAsync(Inventory + "/assets", new { equipmentClass = equipment, assetCode = Key(), location = "Own coverage test" })).ShouldBeAsync(HttpStatusCode.OK);
        var ids = version.GetProperty("steps").EnumerateArray().SelectMany(s => s.GetProperty("ingredients").EnumerateArray()).Select(i => i.GetProperty("ingredientId").GetInt64()).Distinct().ToArray();
        var ingredients = await f.WithDbAsync(db => db.Ingredients.Where(i => ids.Contains(i.Id)).Select(i => new { i.Id, i.Unit }).ToListAsync());
        var today = BrewForge.Domain.Launch.TradingCalendar.DateOf(DateTimeOffset.UtcNow);
        foreach (var ingredient in ingredients)
            await (await bm.PostAsJsonAsync(Inventory + "/lots", new { ingredientId = ingredient.Id, lotCode = Key(), quantity = 100000, unit = ingredient.Unit.Code(), location = "COUNTER", receivedOn = today, expiresOn = today.AddDays(3), commandKey = Key() })).ShouldBeAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task New_drink_staff_loss_recovery_and_recertification_share_the_existing_coverage_gate_without_rewriting_launch_or_stock()
    {
        await using var f = new BrewForgeApiFactory(); await f.InitializeAsync();
        var drink = await f.NewTaughtDrinkAsync(); await Supply(f, drink.VersionId);
        using var bm = await f.ClientForAsync(TestUsers.BranchManager); using var admin = await f.ClientForAsync(TestUsers.Admin);
        var before = await (await bm.GetAsync(Inventory)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(Serving(before, drink.RecipeId).GetProperty("canServe").GetBoolean());
        var staff = await (await admin.GetAsync("/api/v1/users/" + drink.StaffIds[0])).ShouldBeAsync(HttpStatusCode.OK);
        foreach (var status in new[] { "INACTIVE", "ACTIVE" })
        {
            await (await admin.PutAsJsonAsync("/api/v1/users/" + drink.StaffIds[0], new { username = staff.GetProperty("username").GetString(), email = staff.GetProperty("email").GetString(), fullName = staff.GetProperty("fullName").GetString(), role = "TRAINEE", branchId = drink.BranchId, status })).ShouldBeAsync(HttpStatusCode.OK);
            var view = await (await bm.GetAsync(Inventory)).ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(status == "ACTIVE", Serving(view, drink.RecipeId).GetProperty("canServe").GetBoolean());
        }
        var analyzed = await f.AnalyzeAsync("RecipeVersion", drink.VersionId);
        await (await f.CommitAsync(analyzed.GetProperty("runId").GetString()!)).ShouldBeAsync(HttpStatusCode.OK);
        var after = await (await bm.GetAsync(Inventory)).ShouldBeAsync(HttpStatusCode.OK);
        var serving = Serving(after, drink.RecipeId);
        Assert.False(serving.GetProperty("canServe").GetBoolean());
        Assert.Contains(serving.GetProperty("reasons").EnumerateArray(), x => x.GetString()!.Contains("chứng chỉ SOP"));
        Assert.Equal(before.GetProperty("lots").GetRawText(), after.GetProperty("lots").GetRawText());
        Assert.Equal(before.GetProperty("assets").GetRawText(), after.GetProperty("assets").GetRawText());
        var launch = await f.LaunchStatusAsync(drink.RecipeId, "B01");
        Assert.Equal("LIVE", launch.GetProperty("status").GetString());
        Assert.False(launch.GetProperty("coverageMet").GetBoolean());
    }

    [Fact]
    public async Task Existing_drinks_keep_BR36_and_do_not_gain_a_new_certificate_gate()
    {
        await using var f = new BrewForgeApiFactory(); await f.InitializeAsync();
        var (recipeId, versionId) = await f.NewReleasedRecipeAsync(origin: "EXISTING"); await Supply(f, versionId);
        using var bm = await f.ClientForAsync(TestUsers.BranchManager);
        var view = await (await bm.GetAsync(Inventory)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(Serving(view, recipeId).GetProperty("canServe").GetBoolean());
        var launch = await f.LaunchStatusAsync(recipeId, "B01");
        Assert.False(launch.GetProperty("coverageMet").GetBoolean());
        Assert.Equal("LIVE", launch.GetProperty("status").GetString());
    }
}
