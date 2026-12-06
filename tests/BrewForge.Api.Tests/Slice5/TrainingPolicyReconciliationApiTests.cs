using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Api.Tests.Slice5;

public sealed class TrainingPolicyReconciliationApiTests
{
    private const string Base = "/api/v1/enrollments";

    [MonorepoFact]
    public async Task Retained_schema032_browser_runtime_is_owned_by_this_test_run()
    {
        const int apiPort = 5114;
        const int frontendPort = 5176;
        var runId = $"policy-ui-{Guid.NewGuid():N}";
        var evidenceRoot = Path.Combine(FindRepositoryRoot(), ".artifacts", "schema032-browser");
        Directory.CreateDirectory(evidenceRoot);
        var manifestPath = Path.Combine(evidenceRoot, $"runtime-manifest-{runId}.json");
        var stopPath = Path.Combine(evidenceRoot, $"stop-{runId}.txt");
        if (File.Exists(stopPath)) File.Delete(stopPath);

        await using var fixture = new BrewForgeApiFactory();
        fixture.EnableBrowserHost(apiPort, frontendPort);
        fixture.RetainStandaloneEvidence();
        await fixture.InitializeAsync();
        var cycle = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<Cycle>("""
            SELECT e.id AS "Id",e.course_id AS "CourseId",e.enrolled_at AS "EnrolledAt",
                   e.policy_assigned_on AS "AssignedOn",e.due_date AS "DueDate",
                   e.policy_regulation_id AS "RegulationId",e.policy_due_days AS "DueDays",
                   e.policy_max_retakes AS "MaxRetakes",e.policy_min_attendance_pct AS "MinAttendancePct",
                   c.course_type AS "CourseType"
            FROM enrollment e JOIN course c ON c.id=e.course_id JOIN app_user u ON u.id=e.user_id
            JOIN quiz q ON q.course_id=e.course_id
            WHERE e.policy_regulation_id IS NOT NULL AND u.username='trainee'
            ORDER BY e.id LIMIT 1
            """).SingleAsync());
        await SeedAuditHistoryAsync(fixture, cycle, new Rules(cycle.DueDays, 0, 100));
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET policy_provenance='LEGACY_UNVERIFIED',policy_reconciliation_status='REQUIRED',
                state='ELIGIBLE' WHERE id={cycle.Id};
            UPDATE module_progress SET completed_at=now() WHERE enrollment_id={cycle.Id}
            """));
        await AddRetainedHistoryAsync(fixture, cycle);

        using var manager = await fixture.ClientForAsync(TestUsers.TrainingManager);
        var identity = await (await manager.GetAsync("/api/v1/system/info")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("Testing", identity.GetProperty("environment").GetString());
        Assert.True(identity.GetProperty("ready").GetBoolean());
        Assert.Equal("032_training_policy_transition_exception.sql",
            identity.GetProperty("database").GetProperty("latestScript").GetString());
        var preview = await (await manager.PostAsync($"{Base}/{cycle.Id}/policy-reconciliation/preview", null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(preview.GetProperty("evidenceComplete").GetBoolean());
        Assert.True(preview.GetProperty("rightsImpact").GetProperty("wouldReduceRights").GetBoolean());

        var diff = new System.Diagnostics.ProcessStartInfo("git")
        { WorkingDirectory = FindRepositoryRoot(), RedirectStandardOutput = true, UseShellExecute = false };
        diff.ArgumentList.Add("diff"); diff.ArgumentList.Add("--binary");
        using var diffProcess = System.Diagnostics.Process.Start(diff)!;
        var diffText = await diffProcess.StandardOutput.ReadToEndAsync();
        await diffProcess.WaitForExitAsync();
        var diffHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(diffText))).ToLowerInvariant();
        var manifest = new
        {
            runId, database = fixture.TestDatabaseName, apiPort, frontendPort,
            apiPid = Environment.ProcessId,
            stopMarker = stopPath,
            command = "dotnet test BrewForge.Api.Tests --filter Retained_schema032_browser_runtime_is_owned_by_this_test_run (Testing; Kestrel 5114)",
            gitCommit = GetGitCommit(FindRepositoryRoot()), localDiffSha256 = diffHash,
            schema = identity.GetProperty("database"), startedAtUtc = DateTimeOffset.UtcNow,
            enrollmentId = cycle.Id, previewHash = preview.GetProperty("previewHash").GetString(),
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        var expires = DateTimeOffset.UtcNow.AddMinutes(45);
        while (!File.Exists(stopPath) && DateTimeOffset.UtcNow < expires)
            await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.True(File.Exists(stopPath), $"Browser host stop marker not received. Manifest: {manifestPath}");
    }

    [MonorepoFact]
    public async Task Attached_schema032_browser_runtime_supports_reconciliation_ui_regression()
    {
        // Create the retained database in this run, then attach without reapplying schema or seed.
        // A UUID from a previous machine/run is not a reproducible fixture.
        await using var source = new BrewForgeApiFactory();
        source.RetainStandaloneEvidence();
        await source.InitializeAsync();
        var course = await source.NewPublishedCourseAsync();
        var trainee = await source.WithDbAsync(db => db.Database.SqlQueryRaw<long>(
            "SELECT id AS \"Value\" FROM app_user WHERE username = 'trainee'").SingleAsync());
        using (var trainer = await source.ClientForAsync(TestUsers.Trainer))
            await (await trainer.PostAsJsonAsync("/api/v1/assignments", new
            { courseId = course.Id(), branchId = 1, employeeIds = new[] { trainee } })).ShouldBeAsync(HttpStatusCode.Created);
        var database = source.TestDatabaseName;
        const int apiPort = 5114;
        const int frontendPort = 5176;
        var runId = $"policy-ui-regression-{Guid.NewGuid():N}";
        var evidenceRoot = Path.Combine(FindRepositoryRoot(), ".artifacts", "schema032-browser");
        Directory.CreateDirectory(evidenceRoot);
        var manifestPath = Path.Combine(evidenceRoot, $"runtime-manifest-{runId}.json");
        var stopPath = Path.Combine(evidenceRoot, $"stop-{runId}.txt");

        await using var fixture = new BrewForgeApiFactory();
        fixture.EnableBrowserHost(apiPort, frontendPort);
        fixture.RetainStandaloneEvidence();
        fixture.UseExistingDatabase(database);
        await fixture.InitializeAsync();
        using var manager = await fixture.ClientForAsync(TestUsers.TrainingManager);
        var identity = await (await manager.GetAsync("/api/v1/system/info")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("Testing", identity.GetProperty("environment").GetString());
        Assert.True(identity.GetProperty("ready").GetBoolean());
        Assert.Equal("032_training_policy_transition_exception.sql",
            identity.GetProperty("database").GetProperty("latestScript").GetString());

        var cycle = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<Cycle>("""
            SELECT e.id AS "Id",e.course_id AS "CourseId",e.enrolled_at AS "EnrolledAt",
                   e.policy_assigned_on AS "AssignedOn",e.due_date AS "DueDate",
                   e.policy_regulation_id AS "RegulationId",e.policy_due_days AS "DueDays",
                   e.policy_max_retakes AS "MaxRetakes",e.policy_min_attendance_pct AS "MinAttendancePct",
                   c.course_type AS "CourseType"
            FROM enrollment e JOIN course c ON c.id=e.course_id JOIN app_user u ON u.id=e.user_id
            JOIN quiz q ON q.course_id=e.course_id
            WHERE e.policy_provenance='ASSIGNED' AND u.username='trainee'
            ORDER BY e.enrolled_at DESC LIMIT 1
            """).SingleAsync());
        await SeedAuditHistoryAsync(fixture, cycle, new Rules(cycle.DueDays, 0, 100));
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET policy_provenance='LEGACY_UNVERIFIED',policy_reconciliation_status='REQUIRED'
            WHERE id={cycle.Id}
            """));
        var preview = await (await manager.PostAsync($"{Base}/{cycle.Id}/policy-reconciliation/preview", null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(preview.GetProperty("evidenceComplete").GetBoolean());
        Assert.True(preview.GetProperty("rightsImpact").GetProperty("wouldReduceRights").GetBoolean());

        var manifest = new
        {
            runId, database, apiPort, frontendPort, apiPid = Environment.ProcessId,
            command = "dotnet test BrewForge.Api.Tests --filter Attached_schema032_browser_runtime_supports_reconciliation_ui_regression (attach; no migration/seed)",
            gitCommit = GetGitCommit(FindRepositoryRoot()), cycleId = cycle.Id,
            schema = identity.GetProperty("database"), startedAtUtc = DateTimeOffset.UtcNow,
            preflightPreviewHash = preview.GetProperty("previewHash").GetString(), stopMarker = stopPath,
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        var expires = DateTimeOffset.UtcNow.AddMinutes(25);
        while (!File.Exists(stopPath) && DateTimeOffset.UtcNow < expires)
            await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.True(File.Exists(stopPath), $"Regression browser host stop marker not received. Manifest: {manifestPath}");
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        while (dir is not null && (!File.Exists(Path.Combine(dir.FullName, ".gitmodules"))
            || !Directory.Exists(Path.Combine(dir.FullName, "backend")))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string GetGitCommit(string root)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git")
        { WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add("rev-parse"); info.ArgumentList.Add("HEAD");
        using var process = System.Diagnostics.Process.Start(info)!;
        var result = process.StandardOutput.ReadToEnd().Trim(); process.WaitForExit(); return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Full_audit_preview_requires_manager_approval_and_never_changes_deadline_or_history(
        bool decreaseRights)
    {
        await using var fixture = new BrewForgeApiFactory();
        await fixture.InitializeAsync();
        var cycle = await fixture.WithDbAsync(async db => await db.Database.SqlQueryRaw<Cycle>("""
            SELECT e.id AS "Id",e.course_id AS "CourseId",e.enrolled_at AS "EnrolledAt",
                   e.policy_assigned_on AS "AssignedOn",e.due_date AS "DueDate",
                   e.policy_regulation_id AS "RegulationId",e.policy_due_days AS "DueDays",
                   e.policy_max_retakes AS "MaxRetakes",e.policy_min_attendance_pct AS "MinAttendancePct",
                   c.course_type AS "CourseType"
            FROM enrollment e JOIN course c ON c.id=e.course_id JOIN app_user u ON u.id=e.user_id
            JOIN quiz q ON q.course_id=e.course_id
            WHERE e.policy_regulation_id IS NOT NULL AND u.username='trainee' ORDER BY e.id LIMIT 1
            """).SingleAsync());
        var candidate = decreaseRights
            ? new Rules(cycle.DueDays, 0, 100)
            : new Rules(cycle.DueDays, Math.Max(5, cycle.MaxRetakes + 2), 0);
        await SeedAuditHistoryAsync(fixture, cycle, candidate);
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET policy_provenance='LEGACY_UNVERIFIED',policy_reconciliation_status='REQUIRED' WHERE id={cycle.Id}
            """));
        await AddRetainedHistoryAsync(fixture, cycle);
        var state = decreaseRights ? "IN_PROGRESS" : "PASSED";
        DateTimeOffset? completedAt = decreaseRights ? null : cycle.EnrolledAt.AddDays(1);
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET state={state},completed_at={completedAt} WHERE id={cycle.Id}
            """));
        var before = await ReadHistoryAsync(fixture, cycle.Id, cycle.CourseId);

        using var manager = await fixture.ClientForAsync(TestUsers.TrainingManager);
        var previewResponse = await manager.PostAsync($"{Base}/{cycle.Id}/policy-reconciliation/preview", null);
        var preview = await previewResponse.ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(preview.GetProperty("evidenceComplete").GetBoolean());
        Assert.Equal(candidate.MaxRetakes, preview.GetProperty("reconstructed").GetProperty("maxRetakes").GetInt32());
        Assert.Equal(candidate.MinAttendancePct, preview.GetProperty("reconstructed").GetProperty("minAttendancePct").GetInt32());
        Assert.Equal(decreaseRights, preview.GetProperty("rightsImpact").GetProperty("wouldReduceRights").GetBoolean());
        var hash = preview.GetProperty("previewHash").GetString();
        Assert.False(string.IsNullOrWhiteSpace(hash));

        var stale = await manager.PostAsJsonAsync($"{Base}/{cycle.Id}/policy-reconciliation/approve",
            new { previewHash = "stale-preview", approvalNote = "Stale preview must be rejected." });
        await stale.ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "POLICY_PREVIEW_STALE");

        JsonElement approval;
        if (decreaseRights)
        {
            var simultaneous = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => manager.PostAsJsonAsync(
                $"{Base}/{cycle.Id}/policy-reconciliation/approve",
                new { previewHash = hash, approvalNote = "Approved after reviewing the complete audit chain." })));
            if (simultaneous.Any(response => (int)response.StatusCode >= 500))
                Assert.Fail("Concurrent approval returned server error(s): " + string.Join(" | ", await Task.WhenAll(
                    simultaneous.Select(async response => $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}"))));
            Assert.Single(simultaneous, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Single(simultaneous, response => response.StatusCode == HttpStatusCode.Conflict);
            approval = await simultaneous.Single(response => response.StatusCode == HttpStatusCode.OK).Content.ReadFromJsonAsync<JsonElement>();
        }
        else
        {
            approval = await (await manager.PostAsJsonAsync($"{Base}/{cycle.Id}/policy-reconciliation/approve",
                new { previewHash = hash, approvalNote = "Approved after reviewing the complete audit chain." }))
                .ShouldBeAsync(HttpStatusCode.OK);
        }
        Assert.Equal(!decreaseRights, approval.GetProperty("applied").GetBoolean());
        Assert.Equal(decreaseRights, approval.GetProperty("transitionExceptionRecorded").GetBoolean());
        var after = await ReadHistoryAsync(fixture, cycle.Id, cycle.CourseId);
        Assert.Equal(before.DueDate, after.DueDate);
        Assert.Equal(before.State, after.State);
        Assert.Equal(before.CompletedAt, after.CompletedAt);
        Assert.Equal(before.Attempts, after.Attempts);
        Assert.Equal(before.Certificates, after.Certificates);
        if (decreaseRights)
        {
            Assert.Equal("LEGACY_UNVERIFIED", after.Provenance);
            Assert.Equal("TRANSITION_EXCEPTION", after.ReconciliationStatus);
            Assert.Equal(before.MaxRetakes, after.MaxRetakes);
            Assert.Equal(before.MinAttendancePct, after.MinAttendancePct);
            var trainee = await fixture.ClientForAsync(TestUsers.Trainee);
            var readback = await (await trainee.GetAsync($"{Base}/{cycle.Id}")).ShouldBeAsync(HttpStatusCode.OK);
            var policy = readback.GetProperty("policy");
            Assert.Equal(before.MaxRetakes, policy.GetProperty("effectiveMaxRetakes").GetInt32());
            Assert.Equal(before.MinAttendancePct, policy.GetProperty("effectiveMinAttendancePct").GetInt32());
            Assert.Equal(cycle.EnrolledAt, policy.GetProperty("transitionException").GetProperty("cycleStartedAt").GetDateTimeOffset());
            Assert.Equal(candidate.MaxRetakes, policy.GetProperty("transitionException").GetProperty("reconstructedMaxRetakes").GetInt32());
            var eligibility = await (await trainee.GetAsync($"/api/v1/enrollments/{cycle.Id}/eligibility"))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(before.MinAttendancePct, eligibility.GetProperty("minAttendancePct").GetInt32());
            Assert.Equal(before.MaxRetakes, eligibility.GetProperty("retakesLeft").GetInt32());
            var attempts = await (await trainee.GetAsync($"{Base}/{cycle.Id}/quiz-attempts"))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(before.MaxRetakes,
                attempts[0].GetProperty("retakesLeft").GetInt32());
            await (await manager.PostAsJsonAsync($"{Base}/{cycle.Id}/policy-reconciliation/approve",
                new { previewHash = hash, approvalNote = "Must not approve the same cycle twice." }))
                .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "POLICY_RECONCILIATION_ALREADY_APPROVED");
        }
        else
        {
            Assert.Equal("AUDIT_RECONSTRUCTED", after.Provenance);
            Assert.Equal("CORRECTED", after.ReconciliationStatus);
            Assert.Equal(candidate.MaxRetakes, after.MaxRetakes);
            Assert.Equal(candidate.MinAttendancePct, after.MinAttendancePct);
        }

        var auditAction = decreaseRights
            ? "POLICY_RECON_TRANSITION"
            : "POLICY_RECON_APPROVED";
        Assert.Equal(1, await fixture.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.EntityType == "Enrollment"
            && a.EntityId == cycle.Id && a.Action == auditAction)));
        Assert.Equal(1, after.Attempts);
        Assert.Equal(1, after.Certificates);
        if (decreaseRights)
        {
            await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE enrollment SET state='LOCKED' WHERE id={cycle.Id}"));
            var reset = await (await manager.PostAsync($"{Base}/{cycle.Id}/reset", null))
                .ShouldBeAsync(HttpStatusCode.OK);
            var resetPolicy = reset.GetProperty("policy");
            Assert.Null(resetPolicy.GetProperty("transitionException").GetString());
            Assert.Equal("NOT_REQUIRED", resetPolicy.GetProperty("reconciliationStatus").GetString());
            Assert.Equal("ASSIGNED", resetPolicy.GetProperty("provenance").GetString());
            var resetHistory = await ReadHistoryAsync(fixture, cycle.Id, cycle.CourseId);
            Assert.Equal(1, resetHistory.Attempts);
            Assert.Equal(1, resetHistory.Certificates);
            Assert.Equal(1, await fixture.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.EntityType == "Enrollment"
                && a.EntityId == cycle.Id && a.Action == "POLICY_RECON_TRANSITION")));
            var history = await (await manager.GetAsync($"{Base}/{cycle.Id}/policy-reconciliation/history?page=1&size=10"))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(2, history.GetProperty("total").GetInt32());
            Assert.True(history.GetProperty("items")[0].GetProperty("active").GetBoolean());
            var prior = history.GetProperty("items")[1];
            Assert.False(prior.GetProperty("active").GetBoolean());
            Assert.Equal("TRANSITION_EXCEPTION", prior.GetProperty("reconciliationStatus").GetString());
            Assert.Equal(candidate.MaxRetakes, prior.GetProperty("reconstructed").GetProperty("maxRetakes").GetInt32());
            Assert.Equal(before.MaxRetakes, prior.GetProperty("effective").GetProperty("maxRetakes").GetInt32());
            using var traineeAfterReset = await fixture.ClientForAsync(TestUsers.Trainee);
            await (await traineeAfterReset.GetAsync($"{Base}/{cycle.Id}/policy-reconciliation/history"))
                .ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Missing_regulation_audit_is_not_treated_as_direct_edit_or_approved_evidence()
    {
        await using var fixture = new BrewForgeApiFactory();
        await fixture.InitializeAsync();
        var enrollmentId = await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.PolicyRegulationId != null).Select(e => e.Id).FirstAsync());
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE enrollment SET policy_provenance='LEGACY_UNVERIFIED',policy_reconciliation_status='REQUIRED' WHERE id={enrollmentId}
            """));

        using var manager = await fixture.ClientForAsync(TestUsers.TrainingManager);
        using var trainee = await fixture.ClientForAsync(TestUsers.Trainee);
        await (await trainee.PostAsync($"{Base}/{enrollmentId}/policy-reconciliation/preview", null))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        var preview = await (await manager.PostAsync($"{Base}/{enrollmentId}/policy-reconciliation/preview", null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(preview.GetProperty("evidenceComplete").GetBoolean());
        Assert.Null(preview.GetProperty("previewHash").GetString());
        Assert.NotEmpty(preview.GetProperty("evidenceGaps").EnumerateArray());
        var history = await (await manager.GetAsync($"{Base}/{enrollmentId}/policy-reconciliation/history"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(history.GetProperty("items")[0].GetProperty("snapshotAvailable").GetBoolean());
        Assert.Equal("Không đủ dữ liệu lịch sử.", history.GetProperty("items")[0].GetProperty("message").GetString());

        await (await manager.PostAsJsonAsync($"{Base}/{enrollmentId}/policy-reconciliation/approve",
            new { previewHash = "anything", approvalNote = "Must remain blocked." }))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict, rule: "POLICY_EVIDENCE_INCOMPLETE");
        Assert.Equal("LEGACY_UNVERIFIED", await fixture.WithDbAsync(db => db.Enrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId).Select(e => e.PolicyProvenance).SingleAsync()));
    }

    private static async Task SeedAuditHistoryAsync(BrewForgeApiFactory fixture, Cycle cycle, Rules historical)
    {
        var courseType = Enum.Parse<CourseType>(cycle.CourseType[..1] + cycle.CourseType[1..].ToLowerInvariant());
        var regulations = await fixture.WithDbAsync(async db => await db.TrainingRegulations.AsNoTracking()
            .Where(r => r.CourseType == courseType)
            .Select(r => new Regulation(r.Id, r.CourseType.ToString(), r.MandatoryForRole,
                r.PrerequisiteType, r.EffectiveFrom,
                r.DueDays, r.MaxRetakes, r.MinAttendancePct)).ToListAsync());
        var createdAt = cycle.EnrolledAt.AddMinutes(-1);
        foreach (var regulation in regulations)
        {
            var createRule = regulation.Id == cycle.RegulationId
                ? historical
                : new Rules(regulation.DueDays, regulation.MaxRetakes, regulation.MinAttendancePct);
            await InsertAuditAsync(fixture, regulation, "CREATE", createRule, createdAt);
            var currentRule = new Rules(regulation.DueDays, regulation.MaxRetakes, regulation.MinAttendancePct);
            await InsertAuditAsync(fixture, regulation, "UPDATE", currentRule, cycle.EnrolledAt.AddMinutes(1));
        }
        const string cyclePayload = "{}";
        await fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO audit_log(user_id,entity_type,entity_id,action,payload_json,created_at)
            VALUES (NULL,'Enrollment',{cycle.Id},'ASSIGN',{cyclePayload}::jsonb,{cycle.EnrolledAt})
            """));
    }

    private static Task InsertAuditAsync(BrewForgeApiFactory fixture, Regulation regulation, string action,
        Rules rules, DateTimeOffset at)
    {
        var payload = JsonSerializer.Serialize(new
        {
            id = regulation.Id, courseType = regulation.CourseType, effectiveFrom = regulation.EffectiveFrom,
            mandatoryForRole = regulation.MandatoryForRole?.ToString(),
            prerequisiteType = regulation.PrerequisiteType?.ToString(),
            dueDays = rules.DueDays, maxRetakes = rules.MaxRetakes, minAttendancePct = rules.MinAttendancePct,
        }, BrewForgeApiFactory.Json);
        return fixture.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO audit_log(user_id,entity_type,entity_id,action,payload_json,created_at)
            VALUES (NULL,'TrainingRegulation',{regulation.Id},{action},{payload}::jsonb,{at})
            """));
    }

    private static Task AddRetainedHistoryAsync(BrewForgeApiFactory fixture, Cycle cycle) =>
        fixture.WithDbAsync(async db =>
        {
            const string emptyJson = "{\"answers\":{},\"perModule\":[]}";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO quiz_attempt(quiz_id,enrollment_id,attempt_no,score,passed,answers_json,attempted_at)
                SELECT q.id,e.id,COALESCE(max(a.attempt_no),0)+1,70,false,{emptyJson}::jsonb,now()
                FROM enrollment e JOIN quiz q ON q.course_id=e.course_id
                LEFT JOIN quiz_attempt a ON a.enrollment_id=e.id
                WHERE e.id={cycle.Id} GROUP BY q.id,e.id
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO certificate(user_id,course_id,recipe_version_id,status)
                SELECT e.user_id,e.course_id,c.recipe_version_id,'VALID'
                FROM enrollment e JOIN course c ON c.id=e.course_id
                WHERE e.id={cycle.Id} AND NOT EXISTS (
                    SELECT 1 FROM certificate cert WHERE cert.user_id=e.user_id
                      AND cert.course_id=e.course_id AND cert.recipe_version_id=c.recipe_version_id)
                """);
        });

    private static Task<History> ReadHistoryAsync(BrewForgeApiFactory fixture, long enrollmentId, long courseId) =>
        fixture.WithDbAsync(async db =>
        {
            var result = await db.Database.SqlQuery<History>($"""
                SELECT e.due_date AS "DueDate",e.state AS "State",e.completed_at AS "CompletedAt",
                       e.policy_max_retakes AS "MaxRetakes",e.policy_min_attendance_pct AS "MinAttendancePct",
                       e.policy_provenance AS "Provenance",e.policy_reconciliation_status AS "ReconciliationStatus",
                       (SELECT count(*)::int FROM quiz_attempt a WHERE a.enrollment_id=e.id) AS "Attempts",
                       (SELECT count(*)::int FROM certificate c WHERE c.course_id=e.course_id AND c.user_id=e.user_id) AS "Certificates"
                FROM enrollment e WHERE e.id={enrollmentId} AND e.course_id={courseId}
                """).SingleAsync();
            return result;
        });

    private sealed record Cycle(long Id, long CourseId, DateTimeOffset EnrolledAt, DateOnly AssignedOn,
        DateOnly DueDate, long RegulationId, int DueDays, int MaxRetakes, int MinAttendancePct, string CourseType);
    private sealed record Regulation(long Id, string CourseType, RoleName? MandatoryForRole,
        CourseType? PrerequisiteType, DateOnly EffectiveFrom,
        int DueDays, int MaxRetakes, int MinAttendancePct);
    private sealed record Rules(int DueDays, int MaxRetakes, int MinAttendancePct);
    private sealed record History(DateOnly DueDate, string State, DateTimeOffset? CompletedAt, int MaxRetakes,
        int MinAttendancePct, string Provenance, string ReconciliationStatus, int Attempts, int Certificates);
}

/// <summary>
/// A test that drives the web app in a browser from the team monorepo (backend and frontend side by side,
/// found by its <c>.gitmodules</c> and <c>backend</c> folder). In the backend repository alone, such as
/// on CI, there is no frontend to drive, so the test is reported as skipped instead of failing.
/// </summary>
internal sealed class MonorepoFactAttribute : FactAttribute
{
    public MonorepoFactAttribute()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && (!File.Exists(Path.Combine(dir.FullName, ".gitmodules"))
            || !Directory.Exists(Path.Combine(dir.FullName, "backend")))) dir = dir.Parent;
        if (dir is null) Skip = "Needs the team monorepo (backend + frontend); not available in the backend repository alone.";
    }
}
