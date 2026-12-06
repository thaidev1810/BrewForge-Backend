using System.Net;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Training;
using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrewForge.Api.Tests.Slice5;

public sealed class TrainingCalendarMigrationTests
{
    [Fact]
    public async Task Migration_029_marks_current_rule_as_inferred_when_legacy_rule_was_overwritten_without_audit()
    {
        await using var fixture = new BrewForgeApiFactory();
        await fixture.InitializeAsync();

        var key = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<LegacyEnrollment>("""
            SELECT e.id AS "Id",e.user_id AS "UserId",e.course_id AS "CourseId",
                   c.recipe_version_id AS "RecipeVersionId",e.due_date AS "DueDate",
                   e.policy_regulation_id AS "PolicyRegulationId",e.policy_due_days AS "PolicyDueDays",
                   e.policy_max_retakes AS "PolicyMaxRetakes",e.policy_min_attendance_pct AS "PolicyMinAttendancePct"
            FROM enrollment e JOIN course c ON c.id=e.course_id
            WHERE e.policy_regulation_id IS NOT NULL ORDER BY e.id LIMIT 1
            """).SingleAsync());
        var before = await SnapshotAsync(fixture, key.Id, key.UserId, key.CourseId);
        // Model an unsupported direct rule edit after assignment. There is deliberately
        // no corresponding TrainingRegulation audit event: 029 can only infer current values.
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE training_regulation SET due_days=due_days+1,max_retakes=max_retakes+1,
                min_attendance_pct=CASE WHEN min_attendance_pct=100 THEN 99 ELSE min_attendance_pct+1 END
            WHERE id={key.PolicyRegulationId}
            """));
        var changed = await fixture.WithDbAsync(async db => await db.TrainingRegulations.AsNoTracking()
            .Where(r => r.Id == key.PolicyRegulationId)
            .Select(r => new TrainingRules(r.Id,r.DueDays,r.MaxRetakes,r.MinAttendancePct)).SingleAsync());
        Assert.NotEqual(new TrainingRules(key.PolicyRegulationId,key.PolicyDueDays,key.PolicyMaxRetakes,
            key.PolicyMinAttendancePct), changed);
        // Simulate the pre-029 evaluator: it resolved the current regulation on
        // each request instead of reading enrollment snapshot columns.
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET policy_due_days={changed.DueDays},policy_max_retakes={changed.MaxRetakes},
                policy_min_attendance_pct={changed.MinAttendancePct},policy_regulation_id={changed.RegulationId}
            WHERE id={key.Id}
            """));
        using var manager = await fixture.ClientForAsync(TestUsers.TrainingManager);
        var eligibilityBefore = await (await manager.GetAsync($"/api/v1/enrollments/{key.Id}/eligibility"))
            .ShouldBeAsync(HttpStatusCode.OK);

        await fixture.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE enrollment DROP COLUMN policy_provenance,
                DROP COLUMN policy_reconciliation_status,
                DROP COLUMN policy_regulation_id,
                DROP COLUMN policy_time_zone,
                DROP COLUMN policy_assigned_on,
                DROP COLUMN policy_due_days,
                DROP COLUMN policy_max_retakes,
                DROP COLUMN policy_min_attendance_pct
            """));
        await using (var scope = fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
        await using (var scope = fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();

        var after = await SnapshotAsync(fixture,key.Id,key.UserId,key.CourseId);
        Assert.Equal(before,after);
        var readback = await fixture.WithDbAsync(async db => await db.Enrollments.AsNoTracking()
            .Where(e => e.Id == key.Id)
            .Select(e => new { e.DueDate,e.PolicyDueDays,e.PolicyMaxRetakes,e.PolicyMinAttendancePct,
                e.PolicyRegulationId,e.PolicyTimeZone,e.PolicyAssignedOn })
            .SingleAsync());
        Assert.Equal(key.DueDate,readback.DueDate);
        Assert.Equal(changed.DueDays,readback.PolicyDueDays);
        Assert.Equal(changed.MaxRetakes,readback.PolicyMaxRetakes);
        Assert.Equal(changed.MinAttendancePct,readback.PolicyMinAttendancePct);
        Assert.Equal(key.PolicyRegulationId,readback.PolicyRegulationId);
        Assert.Equal(TrainingCalendar.LegacyTimeZone,readback.PolicyTimeZone);
        Assert.Equal("LEGACY_UNVERIFIED", await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.Id == key.Id).Select(e => e.PolicyProvenance).SingleAsync()));
        Assert.Equal("REQUIRED", await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.Id == key.Id).Select(e => e.PolicyReconciliationStatus).SingleAsync()));
        var eligibilityAfter = await (await manager.GetAsync($"/api/v1/enrollments/{key.Id}/eligibility"))
            .ShouldBeAsync(HttpStatusCode.OK);
        var enrollmentReadback = await (await manager.GetAsync($"/api/v1/enrollments/{key.Id}"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("LEGACY_UNVERIFIED", enrollmentReadback.GetProperty("policy").GetProperty("provenance").GetString());
        Assert.Equal(eligibilityBefore.GetProperty("eligible").GetBoolean(), eligibilityAfter.GetProperty("eligible").GetBoolean());
        Assert.Equal(eligibilityBefore.GetProperty("minAttendancePct").GetInt32(), eligibilityAfter.GetProperty("minAttendancePct").GetInt32());
        Assert.Equal(eligibilityBefore.GetProperty("retakesLeft").GetInt32(), eligibilityAfter.GetProperty("retakesLeft").GetInt32());
        Assert.Equal(eligibilityBefore.GetProperty("state").GetString(), eligibilityAfter.GetProperty("state").GetString());
        Assert.Equal(DateOnly.FromDateTime((await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.Id == key.Id).Select(e => e.EnrolledAt).SingleAsync())).UtcDateTime),readback.PolicyAssignedOn);
    }

    [Fact]
    public async Task Migration_029_backfills_legacy_UTC_policy_without_changing_training_history()
    {
        await using var fixture = new BrewForgeApiFactory();
        await fixture.InitializeAsync();

        var key = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<LegacyEnrollment>("""
            SELECT e.id AS "Id", e.user_id AS "UserId", e.course_id AS "CourseId",
                   c.recipe_version_id AS "RecipeVersionId",e.due_date AS "DueDate",
                   e.policy_regulation_id AS "PolicyRegulationId",e.policy_due_days AS "PolicyDueDays",
                   e.policy_max_retakes AS "PolicyMaxRetakes",e.policy_min_attendance_pct AS "PolicyMinAttendancePct"
            FROM enrollment e JOIN course c ON c.id=e.course_id ORDER BY e.id LIMIT 1
            """).SingleAsync());
        var before = await SnapshotAsync(fixture, key.Id, key.UserId, key.CourseId);

        await fixture.WithDbAsync(async db =>
        {
            // Make the pre-029 fixture non-empty for both tables that may be empty in a fresh seed.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO quiz_attempt(quiz_id,enrollment_id,attempt_no,score,passed,answers_json,attempted_at)
                SELECT q.id,{key.Id},1,80,true,'null'::jsonb,e.enrolled_at + interval '1 hour'
                FROM quiz q JOIN enrollment e ON e.course_id=q.course_id WHERE e.id={key.Id}
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO certificate(user_id,course_id,recipe_version_id,issued_at,status)
                VALUES ({key.UserId},{key.CourseId},{key.RecipeVersionId},now(),'VALID')
                """);
        });
        var withHistory = await SnapshotAsync(fixture, key.Id, key.UserId, key.CourseId);

        await fixture.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE enrollment DROP COLUMN policy_provenance,
                DROP COLUMN policy_reconciliation_status,
                DROP COLUMN policy_regulation_id,
                DROP COLUMN policy_time_zone,
                DROP COLUMN policy_assigned_on,
                DROP COLUMN policy_due_days,
                DROP COLUMN policy_max_retakes,
                DROP COLUMN policy_min_attendance_pct
            """));
        await using (var scope = fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
        await using (var scope = fixture.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();

        var after = await SnapshotAsync(fixture, key.Id, key.UserId, key.CourseId);
        Assert.Equal(withHistory, after);

        var (dueDate, assignedAt, policyDate, zone, rules) = await fixture.WithDbAsync(async db =>
        {
            var row = await db.Enrollments.AsNoTracking().Where(e => e.Id == key.Id)
                .Select(e => new { e.DueDate, e.EnrolledAt, e.PolicyAssignedOn, e.PolicyTimeZone,
                    e.PolicyRegulationId, e.PolicyDueDays, e.PolicyMaxRetakes, e.PolicyMinAttendancePct, e.PolicyProvenance })
                .SingleAsync();
            return (row.DueDate!.Value, row.EnrolledAt, row.PolicyAssignedOn, row.PolicyTimeZone,
                new TrainingRules(row.PolicyRegulationId, row.PolicyDueDays, row.PolicyMaxRetakes, row.PolicyMinAttendancePct));
        });

        Assert.Equal(TrainingCalendar.LegacyTimeZone, zone);
        Assert.Equal("LEGACY_UNVERIFIED", await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.Id == key.Id).Select(e => e.PolicyProvenance).SingleAsync()));
        Assert.Equal(DateOnly.FromDateTime(assignedAt.UtcDateTime), policyDate);
        Assert.Equal(TrainingCalendar.EndExclusive(dueDate, TrainingCalendar.LegacyTimeZone),
            new DateTimeOffset(dueDate.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        Assert.True(rules.DueDays > 0);

        // The old implementation was dueDate < UTC-today; the new exclusive instant
        // crosses at exactly the same UTC midnight.
        var oldBoundary = TrainingCalendar.EndExclusive(dueDate, TrainingCalendar.LegacyTimeZone);
        var overdue = await fixture.WithDbAsync(async db =>
        {
            var enrollment = await db.Enrollments.SingleAsync(e => e.Id == key.Id);
            return (enrollment.IsOverdueAt(oldBoundary.AddTicks(-1)), enrollment.IsOverdueAt(oldBoundary));
        });
        Assert.Equal((DateOnly.FromDateTime(oldBoundary.AddTicks(-1).UtcDateTime) > dueDate,
            DateOnly.FromDateTime(oldBoundary.UtcDateTime) > dueDate), overdue);
    }

    private static Task<HistorySnapshot> SnapshotAsync(BrewForgeApiFactory fixture, long enrollmentId,
        long userId, long courseId) => fixture.WithDbAsync(async db =>
    {
        var row = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object('dueDate',due_date,'enrolledAt',enrolled_at,'completedAt',completed_at,
              'state',state,'progressPercent',progress_percent)::text AS "Value"
            FROM enrollment WHERE id={enrollmentId}
            """).SingleAsync();
        var attempts = await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(jsonb_agg(to_jsonb(a) ORDER BY a.id),'[]'::jsonb)::text AS "Value"
            FROM quiz_attempt a WHERE a.enrollment_id={enrollmentId}
            """).SingleAsync();
        var certificates = await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(jsonb_agg(to_jsonb(c) ORDER BY c.id),'[]'::jsonb)::text AS "Value"
            FROM certificate c WHERE c.user_id={userId} AND c.course_id={courseId}
            """).SingleAsync();
        var audit = await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(jsonb_agg(to_jsonb(a) ORDER BY a.id),'[]'::jsonb)::text AS "Value"
            FROM audit_log a WHERE a.entity_type='Enrollment' AND a.entity_id={enrollmentId}
            """).SingleAsync();
        return new HistorySnapshot(row, attempts, certificates, audit);
    });

    private sealed record LegacyEnrollment(long Id, long UserId, long CourseId, long? RecipeVersionId,
        DateOnly DueDate, long? PolicyRegulationId, int PolicyDueDays, int PolicyMaxRetakes,
        int PolicyMinAttendancePct);
    private sealed record HistorySnapshot(string Enrollment, string Attempts, string Certificates, string Audit);
}
