using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Api.Tests.Slice1;

[Collection(ApiCollection.Name)]
public sealed class OwnAccountApiTests(BrewForgeApiFactory factory)
{
    [Fact]
    public async Task Own_profile_preserves_role_scope_and_password_change_revokes_old_sessions_without_auditing_secrets()
    {
        using var admin=await factory.ClientForAsync(TestUsers.Admin);var suffix=Guid.NewGuid().ToString("N")[..12];
        var created=await(await admin.PostAsJsonAsync("/api/v1/users",new{username="own"+suffix,email=suffix+"@example.invalid",password=BrewForgeApiFactory.SeedPassword,fullName="Own profile",role="TRAINEE",branchId=await factory.BranchIdAsync("B01")})).ShouldBeAsync(HttpStatusCode.Created);
        using var own=factory.CreateClient();var login=await(await own.PostAsJsonAsync("/api/v1/auth/login",new{username="own"+suffix,password=BrewForgeApiFactory.SeedPassword})).ShouldBeAsync(HttpStatusCode.OK);own.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",login.GetProperty("accessToken").GetString());
        await(await own.PutAsJsonAsync("/api/v1/auth/me",new{fullName="Rejected",email=suffix+"@example.invalid",currentPassword="wrong"})).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        var updated=await(await own.PutAsJsonAsync("/api/v1/auth/me",new{fullName="Edited",email="edited"+suffix+"@example.invalid",currentPassword=BrewForgeApiFactory.SeedPassword,role="ADMIN",branchId=2,id=1})).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("TRAINEE",updated.GetProperty("role").GetString());Assert.Equal(created.GetProperty("branchId").GetInt64(),updated.GetProperty("branchId").GetInt64());Assert.Equal(created.Id(),updated.Id());
        const string changed="Owned-New-Password-Only-123";
        await(await own.PutAsJsonAsync("/api/v1/auth/me",new{fullName="Edited",email="edited"+suffix+"@example.invalid",currentPassword=BrewForgeApiFactory.SeedPassword,newPassword="x"})).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        await(await own.PutAsJsonAsync("/api/v1/auth/me",new{fullName="Edited",email="edited"+suffix+"@example.invalid",currentPassword=BrewForgeApiFactory.SeedPassword,newPassword=changed})).ShouldBeAsync(HttpStatusCode.OK);
        await(await own.GetAsync("/api/v1/auth/me")).ShouldBeErrorAsync(HttpStatusCode.Unauthorized);
        using var fresh=factory.CreateClient();await(await fresh.PostAsJsonAsync("/api/v1/auth/login",new{username="own"+suffix,password=BrewForgeApiFactory.SeedPassword})).ShouldBeErrorAsync(HttpStatusCode.Unauthorized);await(await fresh.PostAsJsonAsync("/api/v1/auth/login",new{username="own"+suffix,password=changed})).ShouldBeAsync(HttpStatusCode.OK);
        var audits=await factory.WithDbAsync(db=>db.AuditLogs.Where(a=>a.EntityType=="User"&&a.EntityId==created.Id()&&a.Action=="UPDATE_OWN_PROFILE").Select(a=>a.PayloadJson).ToListAsync());Assert.Equal(2,audits.Count);Assert.All(audits,p=>{Assert.DoesNotContain(changed,p);Assert.DoesNotContain(BrewForgeApiFactory.SeedPassword,p);});
    }
}
