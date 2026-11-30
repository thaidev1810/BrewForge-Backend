using System.Net;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
namespace BrewForge.Api.Tests.Slice7;
[Collection(ApiCollection.Name)]
public sealed class LearningRequestApiTests(BrewForgeApiFactory factory)
{
    [Fact]
    public async Task Requests_are_owner_only_quiz_gated_deduplicated_and_never_create_an_exam_or_certificate()
    {
        var learner=await factory.NewEligibleLearnerAsync();
        using var own=await factory.ClientForAsync(learner.Username);
        using var other=await factory.ClientForAsync("trainee2");
        using var trainer=await factory.ClientForAsync(TestUsers.Trainer);
        var url=learner.Url+"/requests";
        await (await own.PostAsJsonAsync(url,new{kind="PRACTICAL"})).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await factory.AttemptQuizAsync(learner)).ShouldBeAsync(HttpStatusCode.OK);
        await (await other.PostAsJsonAsync(url,new{kind="PRACTICAL"})).ShouldBeAsync(HttpStatusCode.NotFound);
        await (await other.GetAsync(url)).ShouldBeAsync(HttpStatusCode.NotFound);
        foreach(var ignored in new[]{1,2})await (await own.PostAsJsonAsync(url,new{kind="PRACTICAL",note="Please arrange an independent exam"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var requests=await (await own.GetAsync(url)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Single(requests.EnumerateArray());Assert.Equal("PRACTICAL",requests[0].GetProperty("kind").GetString());
        Assert.Equal(0,(await (await own.GetAsync(learner.Url+"/practical-schedules")).ShouldBeAsync(HttpStatusCode.OK)).GetArrayLength());
        await (await own.PostAsJsonAsync(url,new{kind="MAKEUP",requirementId=999999})).ShouldBeAsync(HttpStatusCode.Conflict);
        var inbox=await (await trainer.GetAsync("/api/v1/me/notifications?size=100")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Contains(inbox.GetProperty("items").EnumerateArray(),n=>n.GetProperty("referenceType").GetString()=="PRACTICAL_REQUEST"&&n.GetProperty("referenceId").GetInt64()==learner.EnrollmentId);
    }
}
