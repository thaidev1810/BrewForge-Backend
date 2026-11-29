using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using static BrewForge.Api.Tests.Infrastructure.AssessmentScenario;

namespace BrewForge.Api.Tests.Slice11;

[Collection(ApiCollection.Name)]
public sealed class ExamAndLoadTests(BrewForgeApiFactory factory)
{
    private static async Task<List<object>> AllRightAsync(BrewForgeApiFactory factory, long courseId)
    {
        var sheet = JsonSerializer.SerializeToElement(await factory.AnswersAsync(courseId), BrewForgeApiFactory.Json);
        return [.. sheet.GetProperty("answers").EnumerateArray().Select(a => (object)new
        {
            questionId = a.GetProperty("questionId").GetInt64(),
            selectedOption = a.GetProperty("selectedOption").GetString(),
        })];
    }

    [Fact]
    public async Task An_exam_keeps_answers_on_the_server_and_hands_them_in()
    {
        await factory.SetExamLockdownAsync(true);
        try
        {
            var learner = await factory.NewEligibleLearnerAsync();
            using var trainee = await factory.ClientForAsync(learner.Username);
            var answers = await AllRightAsync(factory, learner.Setup.CourseId);

            // With lockdown on, the plain hand-in is refused.
            await (await trainee.PostAsJsonAsync($"{learner.Url}/quiz-attempts", new { answers }))
                .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "EXAM-01");

            var exam = await (await trainee.PostAsJsonAsync($"{learner.Url}/exam-sessions", new { clientInfo = "test" }))
                .ShouldBeAsync(HttpStatusCode.OK);
            var id = exam.GetProperty("id").GetInt64();
            Assert.Equal("ACTIVE", exam.GetProperty("status").GetString());
            Assert.Equal(answers.Count, exam.GetProperty("quiz").GetProperty("questions").GetArrayLength());
            Assert.True(exam.GetProperty("expiresAt").GetDateTimeOffset() > exam.GetProperty("serverNow").GetDateTimeOffset());

            // Answers are saved as the learner goes, and come back when the page is opened again.
            var saved = await (await trainee.PutAsJsonAsync($"/api/v1/exam-sessions/{id}/answers", new { answers }))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(answers.Count, saved.GetProperty("answers").GetArrayLength());

            // Leaving the page counts; focus coming back does not.
            var left = await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/events", new { type = "TAB_HIDDEN" }))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(1, left.GetProperty("violationCount").GetInt32());
            await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/events", new { type = "FOCUS" }))
                .ShouldBeAsync(HttpStatusCode.OK);
            await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/events", new { type = "HACK" }))
                .ShouldBeErrorAsync(HttpStatusCode.BadRequest);

            var reopened = await (await trainee.PostAsJsonAsync($"{learner.Url}/exam-sessions", new { }))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(id, reopened.GetProperty("id").GetInt64());
            Assert.Equal(2, reopened.GetProperty("violationCount").GetInt32()); // the reload counts
            Assert.Equal(answers.Count, reopened.GetProperty("answers").GetArrayLength());

            // The supervisor sees the sitting live.
            using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
            var live = await (await trainer.GetAsync("/api/v1/exam-sessions/live")).ShouldBeAsync(HttpStatusCode.OK);
            var row = live.EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == id);
            Assert.True(row.GetProperty("online").GetBoolean());
            Assert.Equal(answers.Count, row.GetProperty("answered").GetInt32());
            Assert.Equal(2, row.GetProperty("violationCount").GetInt32());

            // Someone else cannot act on the exam.
            using var other = await factory.ClientForAsync(TestUsers.Admin);
            await (await other.GetAsync($"/api/v1/exam-sessions/{id}")).ShouldBeErrorAsync(HttpStatusCode.Forbidden);

            var done = await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/submit", new { }))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal("SUBMITTED", done.GetProperty("status").GetString());
            Assert.True(done.GetProperty("result").GetProperty("passed").GetBoolean());
            Assert.Equal(100, done.GetProperty("result").GetProperty("score").GetInt32());

            await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/events", new { type = "TAB_HIDDEN" }))
                .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "EXAM-01");

            var history = await (await trainer.GetAsync($"{learner.Url}/exam-sessions")).ShouldBeAsync(HttpStatusCode.OK);
            var events = history[0].GetProperty("events").EnumerateArray().ToList();
            Assert.Equal(2, events.Count(e => e.GetProperty("violation").GetBoolean()));
        }
        finally
        {
            await factory.SetExamLockdownAsync(false);
        }
    }

    [Fact]
    public async Task Too_many_violations_end_the_exam_and_hand_in_what_was_saved()
    {
        var learner = await factory.NewEligibleLearnerAsync();
        using var trainee = await factory.ClientForAsync(learner.Username);
        var answers = await AllRightAsync(factory, learner.Setup.CourseId);

        var exam = await (await trainee.PostAsJsonAsync($"{learner.Url}/exam-sessions", new { }))
            .ShouldBeAsync(HttpStatusCode.OK);
        var id = exam.GetProperty("id").GetInt64();
        await (await trainee.PutAsJsonAsync($"/api/v1/exam-sessions/{id}/answers", new { answers = answers.Take(1) }))
            .ShouldBeAsync(HttpStatusCode.OK);

        // While the exam is open, the plain hand-in is refused even without lockdown.
        await (await trainee.PostAsJsonAsync($"{learner.Url}/quiz-attempts", new { answers }))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "EXAM-01");

        JsonElement last = default;
        foreach (var type in new[] { "FULLSCREEN_EXIT", "COPY", "WINDOW_BLUR" })
        {
            last = await (await trainee.PostAsJsonAsync($"/api/v1/exam-sessions/{id}/events", new { type }))
                .ShouldBeAsync(HttpStatusCode.OK);
        }
        Assert.Equal("TERMINATED", last.GetProperty("status").GetString());
        Assert.False(last.GetProperty("result").GetProperty("passed").GetBoolean());
        Assert.Contains("vi phạm", last.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Health_is_public_and_load_counters_are_for_administrators()
    {
        using var anonymous = factory.CreateClient();
        var health = await (await anonymous.GetAsync("/api/v1/system/health")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("ok", health.GetProperty("parts")[0].GetProperty("status").GetString());

        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        await (await trainer.GetAsync("/api/v1/system/load")).ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var load = await (await admin.GetAsync("/api/v1/system/load")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(load.GetProperty("totalRequests").GetInt64() > 0);
        Assert.True(load.GetProperty("limits").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task A_client_going_too_fast_gets_429_with_retry_after_and_others_are_unaffected()
    {
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Overload:PerClientPerSecond", "1");
            builder.UseSetting("Overload:PerClientBurst", "5");
        });
        using var anonymous = limited.CreateClient();

        var statuses = new List<HttpResponseMessage>();
        for (var i = 0; i < 12; i++) statuses.Add(await anonymous.GetAsync("/api/v1/system/health"));

        var refused = statuses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        Assert.NotEmpty(refused);
        Assert.True(statuses.Take(5).All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.True(refused[0].Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(1));
        await refused[0].ShouldBeErrorAsync(HttpStatusCode.TooManyRequests, code: "TOO_MANY_REQUESTS");
    }

    [Fact]
    public async Task When_every_slot_and_the_queue_are_taken_the_api_answers_503()
    {
        await using var tiny = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Overload:MaxConcurrentRequests", "1");
            builder.UseSetting("Overload:QueueLimit", "0");
        });
        using var client = tiny.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetAsync("/api/v1/system/health")));
        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
        var busy = responses.FirstOrDefault(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
        Assert.NotNull(busy);
        await busy.ShouldBeErrorAsync(HttpStatusCode.ServiceUnavailable, code: "OVERLOADED");
    }
}
