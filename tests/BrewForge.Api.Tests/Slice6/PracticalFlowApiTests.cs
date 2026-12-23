using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.AssessmentScenario;

namespace BrewForge.Api.Tests.Slice6;

/// <summary>
/// The practical after the quiz, end to end: the trainee hands it in
/// (self-assessment and/or video), a trainer grades it, the Training Manager
/// approves it, and only then is the certificate issued. Every step notifies
/// the next person.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PracticalFlowApiTests(BrewForgeApiFactory factory)
{
    private static object SelfAssessment(IReadOnlyList<long> checklist, string? note = null) => new
    {
        note,
        selfAssessment = checklist.Select(stepId => new { recipeStepId = stepId, done = true, note = (string?)null }),
    };

    private async Task<string> StageAsync(EligibleLearner learner) =>
        (await factory.PracticalStatusAsync(learner)).GetProperty("stage").GetString()!;

    private Task<List<string>> SubjectsAsync(string username, DateTimeOffset since) =>
        factory.WithDbAsync(async db =>
        {
            var userId = await db.Users.IgnoreQueryFilters().Where(u => u.Username == username).Select(u => u.Id).SingleAsync();
            return await db.Notifications.Where(n => n.UserId == userId && n.CreatedAt >= since)
                .OrderBy(n => n.Id).Select(n => n.Subject).ToListAsync();
        });

    private async Task<long> GradeAsync(EligibleLearner learner, long submissionId, bool passed, string? comment = null)
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var checklist = await factory.ChecklistAsync(learner.Setup.CourseId);
        var evaluation = await (await trainer.PostAsJsonAsync($"{learner.Url}/practical-evaluation", new
        {
            submissionId,
            comment,
            items = checklist.Select((stepId, index) => new { recipeStepId = stepId, passed = passed || index > 0 }),
        })).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(submissionId, evaluation.GetProperty("submissionId").GetInt64());
        return evaluation.Id();
    }

    [Fact]
    public async Task Quiz_then_submission_then_grading_then_approval_issues_the_certificate()
    {
        var since = DateTimeOffset.UtcNow.AddSeconds(-1);
        var learner = await factory.NewEligibleLearnerAsync();
        var checklist = await factory.ChecklistAsync(learner.Setup.CourseId);
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var manager = await factory.ClientForAsync(TestUsers.TrainingManager);

        // Before the quiz nothing can be handed in.
        Assert.Equal("QUIZ", await StageAsync(learner));
        await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment(checklist)))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "PRACTICAL_SUBMISSION");

        // The quiz passed is not the end: the practical is next.
        var quiz = await (await factory.AttemptQuizAsync(learner)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("ELIGIBLE", quiz.GetProperty("enrollmentState").GetString());
        Assert.Equal("PRACTICAL", await StageAsync(learner));
        Assert.Contains("Quiz passed", await SubjectsAsync(TestUsers.Trainee, since));

        // The trainee films themselves and hands it in with the self-assessment.
        var video = await (await factory.UploadPracticalVideoAsync(learner, uploader: TestUsers.Trainee))
            .ShouldBeAsync(HttpStatusCode.Created);
        Assert.Equal(learner.UserId, video.GetProperty("uploadedBy").GetInt64());
        var submission = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", new
        {
            practicalVideoId = video.Id(),
            note = "Lần đầu",
            selfAssessment = checklist.Select(stepId => new { recipeStepId = stepId, done = true }),
        })).ShouldBeAsync(HttpStatusCode.Created);
        Assert.Equal(("SUBMITTED", video.Id()), (submission.GetProperty("status").GetString(),
            submission.GetProperty("practicalVideoId").GetInt64()));
        Assert.Equal("GRADING", await StageAsync(learner));
        Assert.Contains("Practical submitted", await SubjectsAsync(TestUsers.Trainer, since));

        // One submission waits at a time.
        await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment(checklist)))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "PRACTICAL_SUBMISSION");

        // It is in the trainer's grading queue, and the trainer fails it with feedback.
        var queue = (await (await trainer.GetAsync("/api/v1/practical-submissions")).ShouldBeAsync(HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Contains(queue, item => item.GetProperty("submission").Id() == submission.Id());
        await GradeAsync(learner, submission.Id(), passed: false, comment: "Rót sữa quá nhanh");
        Assert.Equal("PRACTICAL", await StageAsync(learner));
        Assert.Contains("Practical not passed", await SubjectsAsync(TestUsers.Trainee, since));

        // Handed in again, with the self-assessment only; passed, it waits for the Training Manager.
        var second = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment(checklist)))
            .ShouldBeAsync(HttpStatusCode.Created);
        var firstPass = await GradeAsync(learner, second.Id(), passed: true, comment: "Đạt");
        Assert.Equal("REVIEW", await StageAsync(learner));
        Assert.Contains("Practical awaiting approval", await SubjectsAsync(TestUsers.TrainingManager, since));
        Assert.Equal(0, await factory.WithDbAsync(db => db.Certificates.CountAsync(c => c.UserId == learner.UserId && c.CourseId == learner.Setup.CourseId)));
        var pending = (await (await manager.GetAsync("/api/v1/practical-reviews")).ShouldBeAsync(HttpStatusCode.OK)).EnumerateArray().ToList();
        Assert.Contains(pending, item => item.GetProperty("evaluation").Id() == firstPass);

        // A rejection needs a reason, and sends the trainee back.
        await (await factory.ReviewPracticalAsync(firstPass, approve: false)).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        var rejected = await (await factory.ReviewPracticalAsync(firstPass, approve: false, note: "Video thiếu bước cuối"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("REJECTED", rejected.GetProperty("evaluation").GetProperty("reviewStatus").GetString());
        Assert.Equal("PRACTICAL", await StageAsync(learner));
        Assert.Contains("Practical not approved", await SubjectsAsync(TestUsers.Trainee, since));

        // Third time: passed and approved. Now, and only now, the certificate is issued.
        var third = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment(checklist)))
            .ShouldBeAsync(HttpStatusCode.Created);
        var finalPass = await GradeAsync(learner, third.Id(), passed: true);
        var approved = await (await factory.ReviewPracticalAsync(finalPass, note: "OK")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("CERTIFIED", approved.GetProperty("stage").GetString());

        var status = await factory.PracticalStatusAsync(learner);
        Assert.Equal("CERTIFIED", status.GetProperty("stage").GetString());
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("certificateId").ValueKind);
        Assert.Equal("PASSED", (await factory.GetEnrollmentAsync(learner.EnrollmentId)).GetProperty("state").GetString());
        Assert.Contains("Certificate issued", await SubjectsAsync(TestUsers.Trainee, since));
        Assert.Contains("Practical approved", await SubjectsAsync(TestUsers.Trainer, since));
    }

    [Fact]
    public async Task Trainee_reads_their_own_practical_but_never_grades_or_approves_it()
    {
        var learner = await factory.NewEligibleLearnerAsync();
        var checklist = await factory.ChecklistAsync(learner.Setup.CourseId);
        await (await factory.AttemptQuizAsync(learner)).ShouldBeAsync(HttpStatusCode.OK);
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);
        var submission = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment(checklist)))
            .ShouldBeAsync(HttpStatusCode.Created);

        var mine = await (await trainee.GetAsync($"{learner.Url}/practical")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(checklist.Count, mine.GetProperty("checklist").GetArrayLength());
        Assert.Equal(submission.Id(), mine.GetProperty("submissions")[0].Id());

        await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-evaluation", new { submissionId = submission.Id(), items = Array.Empty<object>() }))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        using var colleague = await factory.ClientForAsync("trainee2");
        await (await colleague.GetAsync($"{learner.Url}/practical")).ShouldBeErrorAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Submission_needs_a_self_assessment_of_the_whole_checklist_or_a_recording()
    {
        var learner = await factory.NewEligibleLearnerAsync();
        var checklist = await factory.ChecklistAsync(learner.Setup.CourseId);
        await (await factory.AttemptQuizAsync(learner)).ShouldBeAsync(HttpStatusCode.OK);
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);

        var empty = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", new { note = "x" }))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        var partial = await (await trainee.PostAsJsonAsync($"{learner.Url}/practical-submissions", SelfAssessment([checklist[0]])))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);

        Assert.Contains("selfAssessment", empty.DetailFields());
        Assert.Contains("selfAssessment", partial.DetailFields());
        Assert.Equal("PRACTICAL", await StageAsync(learner));
    }
}
