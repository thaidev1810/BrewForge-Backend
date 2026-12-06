using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;
using static BrewForge.Api.Tests.Infrastructure.CourseScenario;
using static BrewForge.Api.Tests.Infrastructure.TrainingScenario;

namespace BrewForge.Api.Tests.Slice5;

[Collection(ApiCollection.Name)]
public sealed class TrainingCalendarApiTests
{
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DateTimeOffset VietnamMidnight(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();

    [Fact]
    public async Task Assignment_uses_Vietnam_day_and_a_date_deadline_expires_at_the_next_Vietnam_midnight()
    {
        await using var prep = new BrewForgeApiFactory(); await prep.InitializeAsync();
        var course = await prep.NewPublishedCourseAsync(); var userId = await prep.UserIdAsync(TestUsers.Trainee);
        var branch = await prep.BranchIdAsync("B01"); var database = prep.TestDatabaseName;
        var now = DateTimeOffset.UtcNow;
        var todayVn = TrainingCalendar.DateOf(now);
        var assignmentAt = VietnamMidnight(todayVn).AddMinutes(30);
        if (assignmentAt > now) assignmentAt = assignmentAt.AddDays(-1);
        var clock = new MutableClock(assignmentAt);
        var trainerToken = (await prep.LoginAsync(TestUsers.Trainer)).AccessToken;
        var managerToken = (await prep.LoginAsync(TestUsers.TrainingManager)).AccessToken;

        await using var factory = new BrewForgeApiFactory();
        factory.UseExistingDatabase(database); factory.UsePilotClock(clock); await factory.InitializeAsync();
        factory.SeedAccessToken(TestUsers.Trainer, trainerToken);
        factory.SeedAccessToken(TestUsers.TrainingManager, managerToken);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var due = todayVn.AddDays(7);
        var assigned = await (await trainer.PostAsJsonAsync("/api/v1/assignments", new
        { courseId = course.Id(), branchId = branch, employeeIds = new[] { userId }, deadline = due.ToString("yyyy-MM-dd") }))
            .ShouldBeAsync(HttpStatusCode.Created);
        var id = assigned.GetProperty("enrollmentIds")[0].GetInt64();
        var enrollment = await factory.GetEnrollmentAsync(id);
        Assert.Equal(TrainingCalendar.DateOf(assignmentAt).ToString("yyyy-MM-dd"), enrollment.GetProperty("policy").GetProperty("assignedOn").GetString());
        Assert.Equal("Asia/Ho_Chi_Minh", enrollment.GetProperty("policy").GetProperty("timeZone").GetString());
        Assert.Equal("ASSIGNED", enrollment.GetProperty("policy").GetProperty("provenance").GetString());
        Assert.Equal("NOT_REQUIRED", enrollment.GetProperty("policy").GetProperty("reconciliationStatus").GetString());
        Assert.Equal(due.ToString("yyyy-MM-dd"), enrollment.GetProperty("dueDate").GetString());
        var exclusive = VietnamMidnight(due.AddDays(1));
        Assert.Equal(exclusive, enrollment.GetProperty("policy").GetProperty("dueExclusiveAt").GetDateTimeOffset());
        Assert.Equal(assignmentAt, enrollment.GetProperty("enrolledAt").GetDateTimeOffset());

        clock.Now = exclusive.AddTicks(-1);
        Assert.False((await factory.GetEnrollmentAsync(id)).GetProperty("overdue").GetBoolean());
        clock.Now = exclusive;
        Assert.True((await factory.GetEnrollmentAsync(id)).GetProperty("overdue").GetBoolean());
        using var manager = await factory.ClientForAsync(TestUsers.TrainingManager);
        var rows = await (await manager.GetAsync($"/api/v1/assignments?courseId={course.Id()}&overdue=true")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Contains(rows.GetProperty("items").EnumerateArray(), row => row.GetProperty("enrollmentId").GetInt64() == id);
    }

    [Fact]
    public async Task Regulation_midnight_selects_new_rules_only_for_new_cycles_and_preserves_existing_policy()
    {
        await using var prep = new BrewForgeApiFactory(); await prep.InitializeAsync();
        var course = await prep.NewPublishedCourseAsync(); var branch = await prep.BranchIdAsync("B01");
        var database = prep.TestDatabaseName; var now = DateTimeOffset.UtcNow;
        var todayVn = TrainingCalendar.DateOf(now);
        var beforeBoundary = VietnamMidnight(todayVn).AddTicks(-1);
        if (beforeBoundary > now) todayVn = todayVn.AddDays(-1);
        beforeBoundary = VietnamMidnight(todayVn).AddTicks(-1);
        var effectiveDay = todayVn.AddDays(1);
        var afterBoundary = VietnamMidnight(effectiveDay);
        var oldUserId = await prep.UserIdAsync(TestUsers.Trainee);
        var newUserId = await prep.UserIdAsync("trainee2");
        var trainerToken = (await prep.LoginAsync(TestUsers.Trainer)).AccessToken;
        var managerToken = (await prep.LoginAsync(TestUsers.TrainingManager)).AccessToken;

        await using var factory = new BrewForgeApiFactory();
        var clock = new MutableClock(beforeBoundary);
        factory.UseExistingDatabase(database); factory.UsePilotClock(clock); await factory.InitializeAsync();
        factory.SeedAccessToken(TestUsers.Trainer, trainerToken);
        factory.SeedAccessToken(TestUsers.TrainingManager, managerToken);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var manager = await factory.ClientForAsync(TestUsers.TrainingManager);

        var first = await (await trainer.PostAsJsonAsync("/api/v1/assignments", new
        { courseId = course.Id(), branchId = branch, employeeIds = new[] { oldUserId } })).ShouldBeAsync(HttpStatusCode.Created);
        var oldId = first.GetProperty("enrollmentIds")[0].GetInt64();
        var oldBefore = await factory.GetEnrollmentAsync(oldId);
        var existingRules = await (await manager.GetAsync(Regulations)).ShouldBeAsync(HttpStatusCode.OK);
        var priorRule = existingRules.EnumerateArray().Single(r => r.GetProperty("courseType").GetString() == "PRODUCT");

        clock.Now = afterBoundary;
        var newRule = await (await manager.PostAsJsonAsync(Regulations, new
        { courseType = "PRODUCT", dueDays = 3, maxRetakes = 0, minAttendancePct = 80, effectiveFrom = effectiveDay.ToString("yyyy-MM-dd") }))
            .ShouldBeAsync(HttpStatusCode.Created);
        var second = await (await trainer.PostAsJsonAsync("/api/v1/assignments", new
        { courseId = course.Id(), branchId = branch, employeeIds = new[] { newUserId } })).ShouldBeAsync(HttpStatusCode.Created);
        var freshId = second.GetProperty("enrollmentIds")[0].GetInt64();
        var fresh = await factory.GetEnrollmentAsync(freshId);
        Assert.Equal(priorRule.GetProperty("id").GetInt64(), oldBefore.GetProperty("policy").GetProperty("regulationId").GetInt64());
        Assert.Equal(newRule.GetProperty("id").GetInt64(), fresh.GetProperty("policy").GetProperty("regulationId").GetInt64());
        Assert.Equal(oldBefore.GetProperty("dueDate").GetString(), (await factory.GetEnrollmentAsync(oldId)).GetProperty("dueDate").GetString());
        Assert.Equal(effectiveDay.AddDays(3).ToString("yyyy-MM-dd"), fresh.GetProperty("dueDate").GetString());

    }
}
