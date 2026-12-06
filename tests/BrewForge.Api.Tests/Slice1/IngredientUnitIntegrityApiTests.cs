using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.MasterData;
using Microsoft.EntityFrameworkCore;
namespace BrewForge.Api.Tests.Slice1;
[Collection(ApiCollection.Name)]
public sealed class IngredientUnitIntegrityApiTests(BrewForgeApiFactory factory)
{
    private static string Code() => "U" + Guid.NewGuid().ToString("N")[..15];
    private async Task<JsonElement> Create(HttpClient admin) => await (await admin.PostAsJsonAsync("/api/v1/ingredients", new { ingredientCode=Code(),name="Own unit integrity",unit="ml",shelfLifeHours=72 })).ShouldBeAsync(HttpStatusCode.Created);
    private static object Edit(JsonElement item,string unit) => new { ingredientCode=item.GetProperty("ingredientCode").GetString(),name="Renamed safely",unit,shelfLifeHours=96,storageRule="Own test" };
    [Fact]
    public async Task Lot_history_freezes_unit_but_name_shelf_life_and_unused_units_remain_editable()
    {
        using var admin=await factory.ClientForAsync(TestUsers.Admin);using var bm=await factory.ClientForAsync("branchmgr2");var item=await Create(admin);var today=BrewForge.Domain.Launch.TradingCalendar.DateOf(DateTimeOffset.UtcNow);
        var lot=await(await bm.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=item.Id(),lotCode=Code(),quantity=1000,unit="ml",location="COUNTER",receivedOn=today,expiresOn=today.AddDays(1),commandKey=Code()})).ShouldBeAsync(HttpStatusCode.OK);
        var refusal=await(await admin.PutAsJsonAsync("/api/v1/ingredients/"+item.Id(),Edit(item,"g"))).ShouldBeErrorAsync(HttpStatusCode.Conflict);Assert.Equal("CATALOG_UNIT_IN_USE",refusal.GetProperty("rule").GetString());
        await(await admin.PutAsJsonAsync("/api/v1/ingredients/"+item.Id(),Edit(item,"ml"))).ShouldBeAsync(HttpStatusCode.OK);
        var stored=await factory.WithDbAsync(db=>db.StockLots.IgnoreQueryFilters().Where(l=>l.Id==lot.GetInt64()).Select(l=>l.Quantity).SingleAsync());Assert.Equal(1000m,stored);
        var unused=await Create(admin);var changed=await(await admin.PutAsJsonAsync("/api/v1/ingredients/"+unused.Id(),Edit(unused,"g"))).ShouldBeAsync(HttpStatusCode.OK);Assert.Equal("g",changed.GetProperty("unit").GetString());
    }
    [Fact]
    public async Task Recipe_reference_and_legacy_count_also_freeze_base_unit_without_a_lot()
    {
        using var admin=await factory.ClientForAsync(TestUsers.Admin);using var rd=await factory.ClientForAsync(TestUsers.RdSpecialist);using var bm=await factory.ClientForAsync(TestUsers.BranchManager);var item=await Create(admin);
        var recipe=await(await rd.PostAsJsonAsync("/api/v1/recipes",new{recipeCode=Code(),name="Unit reference",category="TEA",origin="NEW"})).ShouldBeAsync(HttpStatusCode.Created);var version=await(await rd.PostAsJsonAsync($"/api/v1/recipes/{recipe.Id()}/versions",new{})).ShouldBeAsync(HttpStatusCode.Created);
        await(await rd.PutAsJsonAsync("/api/v1/recipe-versions/"+version.Id(),new{steps=new[]{new{stepOrder=1,actionText="Measure the fluid",durationSeconds=10,ingredients=new[]{new{ingredientId=item.Id(),quantity=100,unit="ml"}},dependsOn=Array.Empty<object>()}}})).ShouldBeAsync(HttpStatusCode.OK);
        await(await admin.PutAsJsonAsync("/api/v1/ingredients/"+item.Id(),Edit(item,"pcs"))).ShouldBeErrorAsync(HttpStatusCode.Conflict);
        var counted=await Create(admin);await(await bm.PostAsJsonAsync("/api/v1/stock/counts",new{ingredientId=counted.Id(),quantity=0,unit="ml",countedOn=BrewForge.Domain.Launch.TradingCalendar.DateOf(DateTimeOffset.UtcNow)})).ShouldBeAsync(HttpStatusCode.Created);
        await(await admin.PutAsJsonAsync("/api/v1/ingredients/"+counted.Id(),Edit(counted,"g"))).ShouldBeErrorAsync(HttpStatusCode.Conflict);
    }
    [Fact]
    public async Task Concurrent_first_receipt_and_unit_change_never_commit_a_mislabelled_quantity()
    {
        using var admin=await factory.ClientForAsync(TestUsers.Admin);using var bm=await factory.ClientForAsync(TestUsers.BranchManager);var today=BrewForge.Domain.Launch.TradingCalendar.DateOf(DateTimeOffset.UtcNow);
        for(var attempt=0;attempt<3;attempt++)
        {
            var item=await Create(admin);var results=await Task.WhenAll(admin.PutAsJsonAsync("/api/v1/ingredients/"+item.Id(),Edit(item,"g")),bm.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=item.Id(),lotCode=Code(),quantity=1000,unit="ml",location="COUNTER",receivedOn=today,expiresOn=today.AddDays(1),commandKey=Code()}));
            Assert.True(results[0].StatusCode==HttpStatusCode.OK&&results[1].StatusCode==HttpStatusCode.BadRequest || results[0].StatusCode==HttpStatusCode.Conflict&&results[1].StatusCode==HttpStatusCode.OK);
            var state=await factory.WithDbAsync(async db=>new{Unit=await db.Ingredients.Where(i=>i.Id==item.Id()).Select(i=>i.Unit).SingleAsync(),Lots=await db.StockLots.IgnoreQueryFilters().Where(l=>l.IngredientId==item.Id()).Select(l=>l.Quantity).ToListAsync()});
            if(state.Unit==IngredientUnit.Gram)Assert.Empty(state.Lots);else{Assert.Equal(IngredientUnit.Millilitre,state.Unit);Assert.Equal(new[]{1000m},state.Lots);}
        }
    }
}
