using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrewForge.Api.Tests.Slice5;

public sealed class WorkshopMigrationTests
{
    [Fact]
    public async Task Migration_028_preserves_sessions_and_participants_and_is_repeatable()
    {
        await using var fixture = new BrewForgeApiFactory();
        await fixture.InitializeAsync();

        var references = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<FixtureReferences>("""
            SELECT c.id AS "CourseId", c.recipe_version_id AS "VersionId",
                   (SELECT id FROM branch ORDER BY id LIMIT 1) AS "BranchId",
                   (SELECT id FROM app_user WHERE username='admin') AS "AdminId",
                   (SELECT id FROM enrollment ORDER BY id LIMIT 1) AS "EnrollmentId",
                   (SELECT enrolled_at FROM enrollment ORDER BY id LIMIT 1) AS "CycleStartedAt"
            FROM course c WHERE c.id=2
            """).SingleAsync());

        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workshop_requirement(course_id,recipe_version_id,name,skill,duration_minutes,mandatory,
                pass_criteria,critical_skills_json,preparation_module_ids_json)
            VALUES ({references.CourseId},{references.VersionId},'WATERFALL_MIGRATION028_FIXTURE','Practice',30,true,
                'Complete the practice','[]','[]')
            """));
        var requirementId = await fixture.WithDbAsync(db => db.WorkshopRequirements
            .Where(row => row.Name == "WATERFALL_MIGRATION028_FIXTURE").Select(row => row.Id).SingleAsync());

        // Restore the pre-028 rule, then create representative historical rows under it.
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE workshop_session DROP CONSTRAINT ck_workshop_confirmed_time;
            ALTER TABLE workshop_session ADD CONSTRAINT ck_workshop_confirmed_time
                CHECK(state='DRAFT' OR (starts_at IS NOT NULL AND ends_at IS NOT NULL));
            """));

        var draftId = await AddSessionAsync(fixture, references, requirementId, "DRAFT", null);
        var cancelledId = await AddSessionAsync(fixture, references, requirementId, "CANCELLED", DateTimeOffset.UtcNow.AddDays(-2));
        _ = await AddSessionAsync(fixture, references, requirementId, "WAITING_TRAINER", DateTimeOffset.UtcNow.AddDays(2));
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workshop_participant(session_id,enrollment_id,cycle_started_at,attendance,skills_json,reason,
                confirmed_by,updated_at)
            VALUES ({cancelledId},{references.EnrollmentId},{references.CycleStartedAt},'EXCUSED','[]',
                'Historical cancelled session participant',{references.AdminId},now())
            """));

        var before = await SnapshotAsync(fixture, draftId, cancelledId);
        await ApplyScriptsAsync(fixture);
        await ApplyScriptsAsync(fixture);
        var after = await SnapshotAsync(fixture, draftId, cancelledId);
        Assert.Equal(before, after);

        var definition = await fixture.WithDbAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT pg_get_constraintdef(oid) AS "Value" FROM pg_constraint
            WHERE conname='ck_workshop_confirmed_time' AND conrelid='workshop_session'::regclass
            """).SingleAsync());
        Assert.Contains("CANCELLED", definition, StringComparison.Ordinal);

        // Cancellation can retain an originally incomplete schedule. Active states cannot.
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workshop_session(requirement_id,course_id,recipe_version_id,branch_id,starts_at,ends_at,
                time_zone,room,address,capacity,trainer_id,state,equipment_class,asset_id,reason,created_by,updated_at)
            VALUES ({requirementId},{references.CourseId},{references.VersionId},{references.BranchId},NULL,NULL,
                'Asia/Ho_Chi_Minh','Cancelled incomplete draft','Test fixture',1,NULL,'CANCELLED',NULL,NULL,
                'Migration regression', {references.AdminId},now())
            """));
        var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workshop_session(requirement_id,course_id,recipe_version_id,branch_id,starts_at,ends_at,
                time_zone,room,address,capacity,trainer_id,state,equipment_class,asset_id,reason,created_by,updated_at)
            VALUES ({requirementId},{references.CourseId},{references.VersionId},{references.BranchId},NULL,NULL,
                'Asia/Ho_Chi_Minh','Invalid active session','Test fixture',1,NULL,'WAITING_TRAINER',NULL,NULL,
                'Must have a schedule', {references.AdminId},now())
            """)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
    }

    private static async Task<long> AddSessionAsync(BrewForgeApiFactory fixture, FixtureReferences references,
        long requirementId, string state, DateTimeOffset? start)
    {
        var room = $"WATERFALL_MIGRATION028_{state}_{Guid.NewGuid():N}";
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workshop_session(requirement_id,course_id,recipe_version_id,branch_id,starts_at,ends_at,
                time_zone,room,address,capacity,trainer_id,state,equipment_class,asset_id,reason,created_by,updated_at)
            VALUES ({requirementId},{references.CourseId},{references.VersionId},{references.BranchId},{start},
                {start?.AddHours(1)},'Asia/Ho_Chi_Minh',{room},'Migration fixture',1,NULL,{state},NULL,NULL,
                'Migration 028 fixture',{references.AdminId},now())
            """));
        return await fixture.WithDbAsync(db => db.WorkshopSessions.Where(row => row.Room == room)
            .Select(row => row.Id).SingleAsync());
    }

    private static Task<Snapshot> SnapshotAsync(BrewForgeApiFactory fixture, long draftId, long cancelledId) =>
        fixture.WithDbAsync(async db => new Snapshot(
            await db.Database.SqlQuery<string>($"""
                SELECT COALESCE(jsonb_agg(to_jsonb(s) ORDER BY s.id),'[]'::jsonb)::text AS "Value"
                FROM workshop_session s WHERE s.id IN ({draftId},{cancelledId})
                """).SingleAsync(),
            await db.Database.SqlQuery<string>($"""
                SELECT COALESCE(jsonb_agg(to_jsonb(p) ORDER BY p.id),'[]'::jsonb)::text AS "Value"
                FROM workshop_participant p WHERE p.session_id={cancelledId}
                """).SingleAsync()));

    private static async Task ApplyScriptsAsync(BrewForgeApiFactory fixture)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
    }

    private sealed record FixtureReferences(long CourseId, long VersionId, long BranchId, long AdminId,
        long EnrollmentId, DateTimeOffset CycleStartedAt);
    private sealed record Snapshot(string Sessions, string Participants);
}
