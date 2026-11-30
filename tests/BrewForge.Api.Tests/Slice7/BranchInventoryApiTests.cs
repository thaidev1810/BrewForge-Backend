using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.SalesScenario;
namespace BrewForge.Api.Tests.Slice7;
[Collection(ApiCollection.Name)]
public sealed class BranchInventoryApiTests(BrewForgeApiFactory factory)
{
    private const string Root = "/api/v1/branch-inventory";
    private static string Key() => Guid.NewGuid().ToString("N");
    [Fact]
    public async Task Availability_uses_declared_sizes_and_omitted_ingredients_and_flags_daily_size_mix()
    {
        using var admin=await factory.ClientForAsync(TestUsers.Admin);
        using var specialist=await factory.ClientForAsync(TestUsers.RdSpecialist);
        using var rd=await factory.ClientForAsync(TestUsers.RdManager);
        using var manager=await factory.ClientForAsync(TestUsers.BranchManager);
        var code="SIZE-"+Key()[..8];
        var ingredient=(await (await admin.PostAsJsonAsync("/api/v1/ingredients",new{ingredientCode=code,name="Size milk",unit="ml",shelfLifeHours=24})).ShouldBeAsync(HttpStatusCode.Created)).Id();
        var draft=await factory.NewDraftAsync(new{steps=new[]{RecipeScenario.Step(1,"Pour milk",seconds:15,uses:[RecipeScenario.Use(code,180m,"ml")],gate:"Pour smoothly"),RecipeScenario.Step(2,"Add water",seconds:10,uses:[RecipeScenario.Use("ING-WATER",200m,"ml")],dependsOn:[1])}});
        await (await specialist.PutAsJsonAsync($"/api/v1/recipe-versions/{draft.VersionId}/variants",new{variants=new object[]{
            new{code="S",name="Nhỏ",scale=1m,ingredients=Array.Empty<object>()},
            new{code="L",name="Lớn",scale=2m,ingredients=Array.Empty<object>()},
            new{code="NO-MILK",name="Không sữa",scale=1m,ingredients=new[]{new{ingredientCode=code,scale=0m}}}
        }})).ShouldBeAsync(HttpStatusCode.OK);
        await (await specialist.PostAsync($"/api/v1/recipe-versions/{draft.VersionId}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/recipe-versions/{draft.VersionId}/release",null)).ShouldBeAsync(HttpStatusCode.OK);
        var drink=await factory.GoLiveAsync("B01",draft.RecipeId,draft.VersionId);
        var water=await factory.WithDbAsync(db=>db.Ingredients.Where(i=>i.IngredientCode=="ING-WATER").Select(i=>i.Id).SingleAsync());
        foreach(var entry in new[]{(Id:ingredient,Quantity:200m),(Id:water,Quantity:10000m)})
            await (await manager.PostAsJsonAsync(Root+"/lots",new{ingredientId=entry.Id,lotCode=Key(),expiresOn=Today.AddDays(5),receivedOn=Today,location="COUNTER",quantity=entry.Quantity,unit="ml",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK);
        var view=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        var serving=view.GetProperty("serving").EnumerateArray().Single(x=>x.GetProperty("recipeId").GetInt64()==drink.RecipeId);
        var variants=serving.GetProperty("variants").EnumerateArray().ToDictionary(v=>v.GetProperty("code").GetString()!);
        Assert.True(variants["S"].GetProperty("canServe").GetBoolean());Assert.False(variants["L"].GetProperty("canServe").GetBoolean());Assert.True(variants["NO-MILK"].GetProperty("canServe").GetBoolean());
        await (await manager.PutAsJsonAsync(Root+"/holds",new{ingredientId=ingredient,active=true,reason="Counter shortage reported"})).ShouldBeAsync(HttpStatusCode.OK);
        view=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        serving=view.GetProperty("serving").EnumerateArray().Single(x=>x.GetProperty("recipeId").GetInt64()==drink.RecipeId);
        Assert.True(serving.GetProperty("canServe").GetBoolean());
        Assert.True(serving.GetProperty("variants").EnumerateArray().Single(v=>v.GetProperty("code").GetString()=="NO-MILK").GetProperty("canServe").GetBoolean());
        var sale=(await (await manager.PostAsJsonAsync("/api/v1/sales",new{branchId=drink.BranchId,recipeId=drink.RecipeId,tradingDate=Today,cupsSold=1})).ShouldBeAsync(HttpStatusCode.Created)).Id();
        view=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Contains(view.GetProperty("entries").EnumerateArray(),e=>e.GetProperty("salesRecordId").ValueKind==JsonValueKind.Number&&e.GetProperty("salesRecordId").GetInt64()==sale&&e.GetProperty("reason").GetString()=="VARIANT_MIX_REVIEW"&&e.GetProperty("quantity").GetDecimal()==0m);
    }
    [Fact]
    public async Task K01_Manual_sales_correction_replenish_and_replay_share_one_ledger()
    {
        var d = await factory.NewTaughtDrinkAsync(1, 180m, "ml");
        using var manager = await factory.ClientForAsync(TestUsers.BranchManager);
        var receipt = new { ingredientId=d.IngredientId,lotCode=Key(),expiresOn=Today.AddDays(5),receivedOn=Today,location="COUNTER",quantity=2000m,unit="ml",commandKey=Key() };
        var lotId = (await (await manager.PostAsJsonAsync(Root+"/lots",receipt)).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        Assert.Equal(lotId,(await (await manager.PostAsJsonAsync(Root+"/lots",receipt)).ShouldBeAsync(HttpStatusCode.OK)).GetInt64());
        var storeId=(await (await manager.PostAsJsonAsync(Root+"/lots",new {ingredientId=d.IngredientId,lotCode=Key(),expiresOn=Today.AddDays(2),receivedOn=Today,location="STORE",quantity=1000m,unit="ml",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        // Water is a second SOP ingredient. Supply it and the required machine, using official APIs.
        long water=0; string equipment="";
        await factory.WithDbAsync(async db => { water=await db.Ingredients.Where(i=>i.IngredientCode=="ING-WATER").Select(i=>i.Id).SingleAsync(); equipment=await db.StandardEquipment.Where(e=>e.Id==d.EquipmentId).Select(e=>e.EquipmentClass).SingleAsync(); });
        await (await manager.PostAsJsonAsync(Root+"/lots",new {ingredientId=water,lotCode=Key(),expiresOn=Today.AddDays(5),receivedOn=Today,location="COUNTER",quantity=10000m,unit="ml",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK);
        await (await manager.PostAsJsonAsync(Root+"/assets",new {equipmentClass=equipment,assetCode=Key(),location="Quầy"})).ShouldBeAsync(HttpStatusCode.OK);
        var sale=await (await manager.PostAsJsonAsync("/api/v1/sales",new {branchId=d.BranchId,recipeId=d.RecipeId,tradingDate=Today,cupsSold=10})).ShouldBeAsync(HttpStatusCode.Created);
        var saleId=sale.GetProperty("id").GetInt64();
        await Check(200m,true);
        var csv=Csv($"B01,{d.RecipeCode},{Today:yyyy-MM-dd},10",$"B01,UNKNOWN-DRINK,{Today:yyyy-MM-dd},1");
        var importKey=Key();
        var imported=await (await factory.ImportAsync(csv,idempotencyKey:importKey)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(1,imported.GetProperty("accepted").GetInt32()); Assert.Equal(1,imported.GetProperty("rejected").GetInt32());
        Assert.True((await (await factory.ImportAsync(csv,idempotencyKey:importKey)).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("replayed").GetBoolean());
        await Check(200m,true);
        await (await manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=11})).ShouldBeAsync(HttpStatusCode.OK);
        await Check(20m,false);
        var move = new {quantity=1000m,reason="Tiếp quầy",commandKey=Key()};
        await (await manager.PostAsJsonAsync($"{Root}/lots/{storeId}/replenish",move)).ShouldBeAsync(HttpStatusCode.OK);
        await (await manager.PostAsJsonAsync($"{Root}/lots/{storeId}/replenish",move)).ShouldBeAsync(HttpStatusCode.OK);
        await Check(1020m,true);
        await (await manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=9})).ShouldBeAsync(HttpStatusCode.OK);
        await Check(1380m,true);
        var view=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        var entries=view.GetProperty("entries").EnumerateArray().Where(e=>e.GetProperty("salesRecordId").ValueKind==JsonValueKind.Number&&e.GetProperty("salesRecordId").GetInt64()==saleId&&e.GetProperty("ingredientId").GetInt64()==d.IngredientId).ToList();
        Assert.Equal(-1620m,entries.Sum(e=>e.GetProperty("quantity").GetDecimal()));
        Assert.All(entries.Where(e=>e.GetProperty("quantity").GetDecimal()>0),e=>Assert.Equal(JsonValueKind.Number,e.GetProperty("reversesId").ValueKind));
        // Replenished lot expires earlier than the original counter lot, so FEFO must prefer it despite its higher id.
        await (await manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=12})).ShouldBeAsync(HttpStatusCode.OK);
        var fefo=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(380m,fefo.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==lotId).GetProperty("lot").GetProperty("quantity").GetDecimal());
        await (await manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=9})).ShouldBeAsync(HttpStatusCode.OK);
        await Check(1380m,true);
        // Same-key imports and two absolute corrections serialize before loading the sales row.
        var corrections=await Task.WhenAll(manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=12}),manager.PutAsJsonAsync($"/api/v1/sales/{saleId}",new {cupsSold=9}));
        foreach(var response in corrections) await response.ShouldBeAsync(HttpStatusCode.OK);
        var finalSale=await factory.WithDbAsync(db=>db.SalesRecords.Where(x=>x.Id==saleId).Select(x=>x.CupsSold).SingleAsync());
        await Check(3000m-finalSale*180m,true);
        // Two equivalent machines: losing one keeps the drink available; losing the last stops it.
        await (await manager.PostAsJsonAsync(Root+"/assets",new {equipmentClass=equipment,assetCode=Key(),location="Quầy"})).ShouldBeAsync(HttpStatusCode.OK);
        var machines=(await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("assets").EnumerateArray().Where(x=>x.GetProperty("equipmentClass").GetString()==equipment).Select(x=>x.Id()).ToArray();
        await (await manager.PutAsJsonAsync($"{Root}/assets/{machines[0]}/status",new{status="BROKEN",reason="Fault confirmed"})).ShouldBeAsync(HttpStatusCode.OK);
        await Check(3000m-finalSale*180m,true);
        await (await manager.PutAsJsonAsync($"{Root}/assets/{machines[1]}/status",new{status="BROKEN",reason="Fault confirmed"})).ShouldBeAsync(HttpStatusCode.OK);
        await Check(3000m-finalSale*180m,false);
        async Task Check(decimal expected,bool canServe)
        {
            var view=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
            var lots=view.GetProperty("lots").EnumerateArray().Select(x=>x.GetProperty("lot")).Where(x=>x.GetProperty("ingredientId").GetInt64()==d.IngredientId).ToList();
            Assert.Equal(expected,lots.Where(x=>x.GetProperty("location").GetString()=="COUNTER").Sum(x=>x.GetProperty("quantity").GetDecimal()));
            Assert.Equal(canServe,view.GetProperty("serving").EnumerateArray().Single(x=>x.GetProperty("recipeId").GetInt64()==d.RecipeId).GetProperty("canServe").GetBoolean());
        }
    }
    [Fact]
    public async Task K02_K03_Shortage_reversal_count_cutoff_expiry_and_waste_are_traceable()
    {
        var d=await factory.NewTaughtDrinkAsync(1,180m,"ml"); using var m=await factory.ClientForAsync(TestUsers.BranchManager);
        var receipt=new {ingredientId=d.IngredientId,lotCode=Key(),expiresOn=Today.AddDays(3),receivedOn=Today,location="COUNTER",quantity=2000m,unit="ml",commandKey=Key()};
        var lotId=(await (await m.PostAsJsonAsync(Root+"/lots",receipt)).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        var sale=await (await m.PostAsJsonAsync("/api/v1/sales",new {branchId=d.BranchId,recipeId=d.RecipeId,tradingDate=Today,cupsSold=12})).ShouldBeAsync(HttpStatusCode.Created);
        var saleId=sale.Id();
        var view=await View();Assert.Equal(0m,Balance(view));
        Assert.Contains(view.GetProperty("entries").EnumerateArray(),x=>x.GetProperty("reason").GetString()=="UNRECONCILED"&&x.GetProperty("quantity").GetDecimal()==-160m);
        await (await m.PutAsJsonAsync($"/api/v1/sales/{saleId}",new{cupsSold=9})).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(380m,Balance(await View()));
        var expired=(await (await m.PostAsJsonAsync(Root+"/lots",new {ingredientId=d.IngredientId,lotCode=Key(),expiresOn=Today.AddDays(-1),receivedOn=Today.AddDays(-2),location="COUNTER",quantity=500m,unit="ml",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        var historical=await (await m.PostAsJsonAsync("/api/v1/sales",new{branchId=d.BranchId,recipeId=d.RecipeId,tradingDate=Today.AddDays(-1),cupsSold=1})).ShouldBeAsync(HttpStatusCode.Created);
        await (await m.PutAsJsonAsync($"/api/v1/sales/{historical.Id()}",new{cupsSold=0})).ShouldBeAsync(HttpStatusCode.OK);
        var returned=(await View()).GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==expired);
        Assert.Equal(500m,returned.GetProperty("lot").GetProperty("quantity").GetDecimal());Assert.False(returned.GetProperty("usable").GetBoolean());
        var count=new {quantity=100m,reason="Physical closing count",commandKey=Key()};
        await (await m.PostAsJsonAsync($"{Root}/lots/{lotId}/count",count)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(100m,Balance(await View()));
        await (await m.PutAsJsonAsync($"/api/v1/sales/{saleId}",new{cupsSold=10})).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(100m,Balance(await View()));
        await (await m.PutAsJsonAsync($"/api/v1/sales/{saleId}",new{cupsSold=8})).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(100m,Balance(await View()));
        view=await View();Assert.False(view.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==expired).GetProperty("usable").GetBoolean());
        var waste=new{quantity=500m,reason="Expired physical disposal",commandKey=Key()};
        await (await m.PostAsJsonAsync($"{Root}/lots/{expired}/waste",waste)).ShouldBeAsync(HttpStatusCode.OK);
        await (await m.PostAsJsonAsync($"{Root}/lots/{expired}/waste",waste)).ShouldBeAsync(HttpStatusCode.OK);
        view=await View();Assert.Single(view.GetProperty("entries").EnumerateArray(),x=>x.GetProperty("lotId").ValueKind==JsonValueKind.Number&&x.GetProperty("lotId").GetInt64()==expired&&x.GetProperty("reason").GetString()=="EXPIRED_DISPOSAL");
        decimal Balance(JsonElement v)=>v.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==lotId).GetProperty("lot").GetProperty("quantity").GetDecimal();
        async Task<JsonElement> View()=>await (await m.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
    }
    [Fact]
    public async Task K04_Transit_is_not_usable_and_destination_confirms_short_receipt_once()
    {
        var d=await factory.NewTaughtDrinkAsync(1);using var a=await factory.ClientForAsync(TestUsers.BranchManager);using var b=await factory.ClientForAsync(TestUsers.BranchManagerB02);
        var lot=(await (await a.PostAsJsonAsync(Root+"/lots",new{ingredientId=d.IngredientId,lotCode=Key(),expiresOn=Today.AddDays(3),receivedOn=Today,location="STORE",quantity=1000m,unit="g",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        var branchB=await factory.BranchIdAsync("B02");
        var transfer=(await (await a.PostAsJsonAsync($"{Root}/lots/{lot}/transfer",new{destinationBranchId=branchB,quantity=600m,reason="Branch restock",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        var before=await (await b.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.DoesNotContain(before.GetProperty("lots").EnumerateArray(),x=>x.GetProperty("lot").GetProperty("ingredientId").GetInt64()==d.IngredientId);
        await (await a.PostAsJsonAsync($"{Root}/transfers/{transfer}/receive",new{quantity=550m,reason="Short 50",commandKey=Key()})).ShouldBeAsync(HttpStatusCode.NotFound);
        var receipt=new{quantity=550m,reason="Short 50",commandKey=Key()};
        await (await b.PostAsJsonAsync($"{Root}/transfers/{transfer}/receive",receipt)).ShouldBeAsync(HttpStatusCode.OK);
        await (await b.PostAsJsonAsync($"{Root}/transfers/{transfer}/receive",receipt)).ShouldBeAsync(HttpStatusCode.OK);
        var after=await (await b.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(550m,after.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").GetProperty("ingredientId").GetInt64()==d.IngredientId).GetProperty("lot").GetProperty("quantity").GetDecimal());
    }

}
