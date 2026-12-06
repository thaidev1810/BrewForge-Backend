using System.Net;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Application.Training;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.TrainerQualificationScenario;
using static BrewForge.Api.Tests.Infrastructure.TrainingScenario;

namespace BrewForge.Api.Tests.Slice7;

[Collection(ApiCollection.Name)]
public sealed class TrainerQualificationApiTests(BrewForgeApiFactory factory)
{
    [Fact]
    public async Task Another_RD_manager_may_approve_an_RD_manager_expert_and_concurrent_replays_issue_one_certificate()
    {
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var expert = await factory.ClientForAsync(TestUsers.RdManager);
        var name = "qualapprover" + Guid.NewGuid().ToString("N")[..12];
        await (await admin.PostAsJsonAsync("/api/v1/users", new { username = name, password = BrewForgeApiFactory.SeedPassword,
            email = name + "@example.invalid", fullName = "Qualification approval manager", role = "RD_MANAGER" })).ShouldBeAsync(HttpStatusCode.Created);
        using var approver = await factory.ClientForAsync(name);
        var course = await factory.NewPublishedCourseAsync(); var candidateUserId = await factory.UserIdAsync("trainer1");
        var round = await (await tm.PostAsJsonAsync(Root, new QualificationCreateRequest(course.Id(), "Independent approval", [candidateUserId], ["Demo", "Explain", "Correct"]))).ShouldBeAsync(HttpStatusCode.OK);
        var expertId = await factory.UserIdAsync(TestUsers.RdManager);
        await (await approver.PostAsJsonAsync($"{Root}/{round.Id()}/approve", new QualificationApprovalRequest("Independently reviewed the manager's expertise", [new(expertId, "BOTH", "R&D trial lead for this exact SOP version")]))).ShouldBeAsync(HttpStatusCode.OK);
        var view = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{round.Id()}", BrewForgeApiFactory.Json))!;
        Assert.NotEqual(view.Experts.Single().ExpertId, view.Experts.Single().ApprovedBy);
        view = await factory.PrepareQualificationAsync(view, TestUsers.RdManager);
        var c = view.Candidates.Single().Candidate;
        var video = await factory.QualificationVideoAsync(view.Round.Id, c.Id, TestUsers.RdManager);
        var url = $"{Root}/{view.Round.Id}/candidates/{c.Id}/evaluations";
        var body = QualificationMarks(view, "PERFORMANCE", video, true);
        var responses = await Task.WhenAll(expert.PostAsJsonAsync(url, body), expert.PostAsJsonAsync(url, body));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(1, await factory.WithDbAsync(db => db.Certificates.CountAsync(cert => cert.UserId == candidateUserId && cert.CourseId == course.Id())));
        await (await expert.PostAsJsonAsync(url, QualificationMarks(view, "TEACHING", video, true))).ShouldBeAsync(HttpStatusCode.OK);
        var final = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{round.Id()}", BrewForgeApiFactory.Json))!;
        Assert.True(final.Candidates.Single().CanTeach); Assert.Equal(2, final.Candidates.Single().Evaluations.Count);
    }

    [Fact]
    public async Task Three_candidates_have_independent_certification_teaching_outcomes_and_failed_part_retakes()
    {
        using var author = await factory.ClientForAsync(TestUsers.Trainer);
        using var rd = await factory.ClientForAsync(TestUsers.RdManager);
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var expert = await factory.ClientForAsync(TestUsers.RdSpecialist);
        var draft = await factory.NewCourseAsync(); var courseId = draft.Id(); var versionId = draft.GetProperty("recipeVersionId").GetInt64();
        await (await author.PostAsJsonAsync($"/api/v1/workshops/courses/{courseId}/requirements", new { name = "Mandatory first workshop", skill = "Dose", durationMinutes = 30, mandatory = true, passCriteria = "Dose correctly", criticalSkills = new[] { "Dose" } })).ShouldBeAsync(HttpStatusCode.OK);
        await factory.CompleteAuthoringAsync(courseId);
        await (await author.PostAsync($"/api/v1/courses/{courseId}/submit", null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/courses/{courseId}/approve", null)).ShouldBeAsync(HttpStatusCode.OK);
        var trainers = new[] { await factory.UserIdAsync(TestUsers.Trainer), await factory.UserIdAsync("trainer1"), await factory.UserIdAsync("trainer2") };
        var view = await factory.NewQualificationAsync(courseId, trainers);
        var expertId = await factory.UserIdAsync(TestUsers.RdSpecialist);
        Assert.False(await factory.WithDbAsync(db => db.Certificates.AnyAsync(c => c.UserId == expertId && c.RecipeVersionId == versionId)));
        var first = view.Candidates.Single(c => c.Candidate.UserId == trainers[0]).Candidate;
        await (await expert.PostAsJsonAsync($"{Root}/{view.Round.Id}/candidates/{first.Id}/evaluations", QualificationMarks(view, "PERFORMANCE", 0, true))).ShouldBeAsync(HttpStatusCode.Conflict);
        view = await factory.PrepareQualificationAsync(view);
        var ordered = trainers.Select(id => view.Candidates.Single(c => c.Candidate.UserId == id).Candidate).ToArray();
        foreach (var c in ordered)
        {
            Assert.False((await (await author.GetAsync($"/api/v1/workshops/enrollments/{c.EnrollmentId}/gate")).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("eligible").GetBoolean());
            var video = await factory.QualificationVideoAsync(view.Round.Id, c.Id);
            foreach (var part in new[] { "PERFORMANCE", "TEACHING" })
            {
                var pass = part == "PERFORMANCE" ? c.Id != ordered[2].Id : c.Id != ordered[1].Id;
                var body = QualificationMarks(view, part, video, pass);
                var url = $"{Root}/{view.Round.Id}/candidates/{c.Id}/evaluations";
                await (await expert.PostAsJsonAsync(url, body)).ShouldBeAsync(HttpStatusCode.OK);
                await (await expert.PostAsJsonAsync(url, body)).ShouldBeAsync(HttpStatusCode.Conflict);
            }
        }
        var result = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{view.Round.Id}", BrewForgeApiFactory.Json))!;
        var a = result.Candidates.Single(c => c.Candidate.Id == ordered[0].Id);
        var b = result.Candidates.Single(c => c.Candidate.Id == ordered[1].Id);
        var d = result.Candidates.Single(c => c.Candidate.Id == ordered[2].Id);
        Assert.True(a.CanTeach); Assert.NotNull(a.CertificateId);
        Assert.False(b.CanTeach); Assert.NotNull(b.CertificateId); Assert.True(b.PerformancePassed); Assert.False(b.TeachingPassed);
        Assert.False(d.CanTeach); Assert.Null(d.CertificateId); Assert.False(d.PerformancePassed); Assert.True(d.TeachingPassed);
        Assert.All(result.Candidates, c => { Assert.Equal(2, c.Evaluations.Count); Assert.Single(c.Evaluations.Select(e => e.PracticalVideoId).Distinct()); });
        // Retake only the failed part with fresh evidence, without losing the first failed result.
        foreach (var (candidate, part) in new[] { (ordered[1], "TEACHING"), (ordered[2], "PERFORMANCE") })
        {
            var video = await factory.QualificationVideoAsync(view.Round.Id, candidate.Id);
            await (await expert.PostAsJsonAsync($"{Root}/{view.Round.Id}/candidates/{candidate.Id}/evaluations", QualificationMarks(view, part, video, true))).ShouldBeAsync(HttpStatusCode.OK);
        }
        result = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{view.Round.Id}", BrewForgeApiFactory.Json))!;
        Assert.All(result.Candidates, c => Assert.True(c.CanTeach));
        Assert.Equal(3, result.Candidates.Single(c => c.Candidate.Id == ordered[1].Id).Evaluations.Count);
        Assert.Equal(3, result.Candidates.Single(c => c.Candidate.Id == ordered[2].Id).Evaluations.Count);
        Assert.Equal(3, await factory.WithDbAsync(db => db.Certificates.CountAsync(c => c.RecipeVersionId == versionId && trainers.Contains(c.UserId))));
        // Apply the existing impact workflow: archived content/stale certificates cannot confer current teaching authority.
        var impact = await factory.AnalyzeAsync("RecipeVersion", versionId);
        await (await factory.CommitAsync(impact.GetProperty("runId").GetString()!)).ShouldBeAsync(HttpStatusCode.OK);
        var archived = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{view.Round.Id}", BrewForgeApiFactory.Json))!;
        Assert.All(archived.Candidates, c => Assert.False(c.CanTeach));
        Assert.Equal(3, await factory.WithDbAsync(db => db.Certificates.CountAsync(c => c.RecipeVersionId == versionId && trainers.Contains(c.UserId))));
    }

    [Fact]
    public async Task Role_alone_self_approval_wrong_scope_revocation_and_cross_round_recordings_cannot_authorize_grading()
    {
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var rd = await factory.ClientForAsync(TestUsers.RdManager);
        using var specialist = await factory.ClientForAsync(TestUsers.RdSpecialist);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var course = await factory.NewPublishedCourseAsync();
        var trainerId = await factory.UserIdAsync(TestUsers.Trainer); var rdId = await factory.UserIdAsync(TestUsers.RdManager);
        var draft = await (await tm.PostAsJsonAsync(Root, new QualificationCreateRequest(course.Id(), "Scope test", [trainerId], ["Demo", "Explain", "Correct"]))).ShouldBeAsync(HttpStatusCode.OK);
        var id = draft.Id();
        await (await rd.PostAsJsonAsync($"{Root}/{id}/approve", new QualificationApprovalRequest("Self assignment denied", [new(rdId, "BOTH", "Expert author")]))).ShouldBeAsync(HttpStatusCode.Forbidden);
        Assert.Equal("PENDING_APPROVAL", (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{id}", BrewForgeApiFactory.Json))!.Round.State);
        await (await rd.PostAsJsonAsync($"{Root}/{id}/approve", new QualificationApprovalRequest("Scope only", [new(await factory.UserIdAsync(TestUsers.RdSpecialist), "TEACHING", "Teaching reviewer only")]))).ShouldBeAsync(HttpStatusCode.OK);
        var view = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{id}", BrewForgeApiFactory.Json))!;
        view = await factory.PrepareQualificationAsync(view);
        var c = view.Candidates.Single().Candidate;
        var url = $"{Root}/{id}/candidates/{c.Id}/evaluations";
        var body = QualificationMarks(view, "PERFORMANCE", 0, true);
        await (await rd.PostAsJsonAsync(url, body)).ShouldBeAsync(HttpStatusCode.Forbidden);
        await (await trainer.PostAsJsonAsync(url, body)).ShouldBeAsync(HttpStatusCode.Forbidden);
        await (await specialist.PostAsJsonAsync(url, body)).ShouldBeAsync(HttpStatusCode.Forbidden);
        var other = await factory.NewQualificationAsync(course.Id(), trainerId);
        var otherCandidate = other.Candidates.Single().Candidate;
        await (await specialist.PostAsJsonAsync($"{Root}/{other.Round.Id}/candidates/{c.Id}/evaluations", body)).ShouldBeAsync(HttpStatusCode.NotFound);
        var video = await factory.QualificationVideoAsync(id, c.Id);
        var wrongRecording = QualificationMarks(other, "TEACHING", video, true);
        // Other round is deliberately on the same enrollment: recording scope must still be exact.
        other = await factory.PrepareQualificationAsync(other);
        await (await specialist.PostAsJsonAsync($"{Root}/{other.Round.Id}/candidates/{otherCandidate.Id}/evaluations", wrongRecording)).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await rd.PostAsJsonAsync($"{Root}/{id}/experts/{view.Experts.Single().Id}/revoke", new QualificationReasonRequest("Reassigned expert"))).ShouldBeAsync(HttpStatusCode.OK);
        await (await specialist.PostAsJsonAsync(url, QualificationMarks(view, "TEACHING", video, true))).ShouldBeAsync(HttpStatusCode.Forbidden);
        var history = (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{id}", BrewForgeApiFactory.Json))!;
        Assert.NotNull(history.Experts.Single().RevokedAt); Assert.Empty(history.Candidates.Single().Evaluations);
    }
}
