using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Application.Training;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.AssessmentScenario;
using static BrewForge.Api.Tests.Infrastructure.TrainingScenario;

namespace BrewForge.Api.Tests.Infrastructure;

/// <summary>Actual API qualification; never seeds teaching permission or a certificate.</summary>
public static class TrainerQualificationScenario
{
    public const string Root = "/api/v1/trainer-qualifications";
    public static async Task<QualificationRoundView> NewQualificationAsync(this BrewForgeApiFactory factory, long courseId, params long[] userIds)
    {
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var rd = await factory.ClientForAsync(TestUsers.RdManager);
        var created = await (await tm.PostAsJsonAsync(Root, new QualificationCreateRequest(courseId, "Synthetic qualification " + Guid.NewGuid().ToString("N"), userIds,
            ["Demonstrate the SOP", "Explain each action", "Coach error correction"]))).ShouldBeAsync(HttpStatusCode.OK);
        var id = created.Id();
        await (await rd.PostAsJsonAsync($"{Root}/{id}/approve", new QualificationApprovalRequest("Reviewed exact SOP and both checklists",
            [new(await factory.UserIdAsync(TestUsers.RdSpecialist), "BOTH", "R&D SOP author and trial expert; exact round and version only")]))).ShouldBeAsync(HttpStatusCode.OK);
        return (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{id}", BrewForgeApiFactory.Json))!;
    }
    public static async Task<QualificationRoundView> PrepareQualificationAsync(this BrewForgeApiFactory factory, QualificationRoundView view, string expertUsername = TestUsers.RdSpecialist)
    {
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var expert = await factory.ClientForAsync(expertUsername);
        var id = view.Round.Id;
        var session = await (await tm.PostAsJsonAsync($"{Root}/{id}/sessions", new QualificationSessionRequest(view.Experts.Single().Id,
            DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-1), "Synthetic expert demonstration"))).ShouldBeAsync(HttpStatusCode.OK);
        var course = await factory.GetCourseAsync(view.Round.CourseId);
        var modules = course.GetProperty("modules").EnumerateArray().Select(m => m.Id()).ToArray();
        foreach (var candidate in view.Candidates)
        {
            var c = candidate.Candidate;
            var username = await factory.WithDbAsync(db => db.Users.Where(u => u.Id == c.UserId).Select(u => u.Username).SingleAsync());
            using var learner = await factory.ClientForAsync(username);
            var attempts = await (await learner.GetAsync($"{Enrollments}/{c.EnrollmentId}/quiz-attempts")).ShouldBeAsync(HttpStatusCode.OK);
            if (!attempts.EnumerateArray().Any(a => a.GetProperty("passed").GetBoolean()))
            {
                await factory.CompleteModulesAsync(username, c.EnrollmentId, modules);
                await (await learner.PostAsJsonAsync($"{Enrollments}/{c.EnrollmentId}/quiz-attempts", await factory.AnswersAsync(view.Round.CourseId))).ShouldBeAsync(HttpStatusCode.OK);
            }
            await (await expert.PostAsJsonAsync($"{Root}/{id}/sessions/{session.Id()}/candidates/{c.Id}/attendance",
                new QualificationAttendanceRequest(true, "Synthetic attendance fixture"))).ShouldBeAsync(HttpStatusCode.OK);
        }
        return (await tm.GetFromJsonAsync<QualificationRoundView>($"{Root}/{id}", BrewForgeApiFactory.Json))!;
    }
    public static async Task<long> QualificationVideoAsync(this BrewForgeApiFactory factory, long roundId, long candidateId, string username = TestUsers.RdSpecialist)
    {
        using var expert = await factory.ClientForAsync(username);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(SampleVideo), "file", "synthetic-qualification.mp4" } };
        return (await (await expert.PostAsync($"{Root}/{roundId}/candidates/{candidateId}/recordings", form)).ShouldBeAsync(HttpStatusCode.OK)).Id();
    }
    public static QualificationEvaluationRequest QualificationMarks(QualificationRoundView view, string part, long video, bool pass) =>
        new(part, video, JsonSerializer.Deserialize<string[]>(part == "PERFORMANCE" ? view.Round.PerformanceChecklistJson : view.Round.TeachingChecklistJson)!
            .Select(item => new QualificationMark(item, pass, "Synthetic criterion observation")).ToArray(), "Synthetic test assessment", Guid.NewGuid().ToString("N"));
    public static async Task QualifyWorkshopTrainerAsync(this BrewForgeApiFactory factory, long userId, long courseId)
    {
        var view = await factory.PrepareQualificationAsync(await factory.NewQualificationAsync(courseId, userId));
        var c = view.Candidates.Single().Candidate;
        var video = await factory.QualificationVideoAsync(view.Round.Id, c.Id);
        using var expert = await factory.ClientForAsync(TestUsers.RdSpecialist);
        foreach (var part in new[] { "PERFORMANCE", "TEACHING" })
            await (await expert.PostAsJsonAsync($"{Root}/{view.Round.Id}/candidates/{c.Id}/evaluations", QualificationMarks(view, part, video, true))).ShouldBeAsync(HttpStatusCode.OK);
    }
}
