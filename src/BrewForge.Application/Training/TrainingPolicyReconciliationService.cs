using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Audit;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

public sealed record PolicyRulesView(long? RegulationId, int DueDays, int MaxRetakes, int MinAttendancePct);
public sealed record PolicyRightsImpact(int AttemptsUsedThisCycle, int RetakesLeftBefore, int RetakesLeftAfter,
    int AttendancePercent, int AttendanceMinimumBefore, int AttendanceMinimumAfter,
    bool AttendanceMetBefore, bool AttendanceMetAfter, bool CurrentlyEligible, bool WouldReduceRights);
public sealed record TrainingPolicyReconciliationPreviewDto(long EnrollmentId, bool EvidenceComplete,
    string Provenance, string ReconciliationStatus, string? PreviewHash, DateTimeOffset PreviewedAt, PolicyRulesView Current,
    PolicyRulesView? Reconstructed, DateOnly? DueDate, IReadOnlyList<long> SourceAuditIds,
    IReadOnlyList<string> EvidenceGaps, PolicyRightsImpact? RightsImpact);
public sealed record ApproveTrainingPolicyCorrectionRequest(string? PreviewHash, string? ApprovalNote);
public sealed record TrainingPolicyCorrectionResultDto(long EnrollmentId, bool Applied,
    bool TransitionExceptionRecorded, string Provenance, string ReconciliationStatus, string Message, PolicyRulesView Current,
    PolicyRulesView? Reconstructed, DateOnly? DueDate, PolicyRightsImpact RightsImpact,
    IReadOnlyList<long> SourceAuditIds);
public sealed record TrainingPolicyCycleHistoryDto(DateTimeOffset? CycleStartedAt, DateTimeOffset? ResetAt,
    bool Active, bool SnapshotAvailable, string? CalendarTimeZone, string? Provenance, string? ReconciliationStatus,
    PolicyRulesView? Effective, PolicyRulesView? Reconstructed, string? ExceptionReason,
    long? ApprovedBy, DateTimeOffset? ApprovedAt, IReadOnlyList<long> SourceAuditIds, string Message);
public sealed record TrainingPolicyCycleHistoryPageDto(IReadOnlyList<TrainingPolicyCycleHistoryDto> Items,
    int Page, int Size, int Total);

/// <summary>
/// Reconstructs the policy in force when a legacy cycle began from a complete,
/// internally consistent CREATE/UPDATE audit chain. Preview never changes data.
/// </summary>
public sealed class TrainingPolicyReconciliationService(IBrewForgeDbContext db, TimeProvider clock, ICurrentUser currentUser)
{
    private const string EnrollmentEntity = "Enrollment";
    private const string RegulationEntity = "TrainingRegulation";
    private static readonly JsonSerializerOptions HashJson = new(JsonSerializerDefaults.Web);

    public async Task<TrainingPolicyReconciliationPreviewDto> PreviewAsync(long enrollmentId,
        CancellationToken cancellationToken)
    {
        var enrollment = await FindAsync(enrollmentId, cancellationToken);
        var now = clock.GetUtcNow();
        var source = await ReconstructAsync(enrollment, now, cancellationToken);
        if (source.Rules is null)
            return new(enrollment.Id, false, enrollment.PolicyProvenance, enrollment.PolicyReconciliationStatus,
                null, now, View(enrollment.AppliedRules), null, enrollment.DueDate, source.AuditIds, source.Gaps, null);

        var rules = source.Rules.Value;
        var impact = await ImpactAsync(enrollment, rules, cancellationToken);
        var hashPayload = new
        {
            enrollment.Id, enrollment.EnrolledAt, enrollment.PolicyAssignedOn,
            enrollment.State, enrollment.CompletedAt, enrollment.PolicyReconciliationStatus,
            current = View(enrollment.AppliedRules), reconstructed = View(rules),
            dueDate = enrollment.DueDate, sourceAuditIds = source.AuditIds, impact,
        };
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(hashPayload, HashJson)))).ToLowerInvariant();
        return new(enrollment.Id, true, enrollment.PolicyProvenance, enrollment.PolicyReconciliationStatus,
            hash, now, View(enrollment.AppliedRules),
            View(rules), enrollment.DueDate, source.AuditIds, [], impact);
    }

    public async Task<TrainingPolicyCycleHistoryPageDto> CycleHistoryAsync(long enrollmentId, PageQuery paging,
        CancellationToken cancellationToken)
    {
        var enrollment = await FindAsync(enrollmentId, cancellationToken);
        var resetEvents = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == EnrollmentEntity && a.EntityId == enrollmentId
                && a.Action == AuditActions.Reset)
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).ToListAsync(cancellationToken);
        var page = Math.Max(1, paging.Page);
        var size = Math.Clamp(paging.Size, 1, 100);
        var offset = Math.Max(0, (page - 1) * size - 1);
        var selected = resetEvents.Skip(offset).Take(Math.Max(0, size - (page == 1 ? 1 : 0))).ToList();
        var transitions = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == EnrollmentEntity && a.EntityId == enrollmentId
                && a.Action == AuditActions.PolicyReconciliationTransitionException)
            .ToListAsync(cancellationToken);
        var items = new List<TrainingPolicyCycleHistoryDto>(selected.Count + 1);
        if (page == 1)
        {
            var activeStart = enrollment.EnrolledAt;
            var activeTransition = transitions.Select(a => Parse(a.PayloadJson))
                .FirstOrDefault(payload => ReadInstant(payload, "cycleStartedAt") == activeStart);
            var activeHasSnapshot = enrollment.PolicyProvenance != "LEGACY_UNVERIFIED"
                || enrollment.PolicyReconciliationStatus == "TRANSITION_EXCEPTION";
            var reconstructed = enrollment.TransitionReconstructedDueDays is { } dueDays
                && enrollment.TransitionReconstructedMaxRetakes is { } retakes
                && enrollment.TransitionReconstructedMinAttendancePct is { } attendance
                ? new PolicyRulesView(enrollment.PolicyRegulationId, dueDays, retakes, attendance) : null;
            items.Add(new(activeStart, resetEvents.FirstOrDefault()?.CreatedAt, true, activeHasSnapshot,
                enrollment.PolicyTimeZone, enrollment.PolicyProvenance, enrollment.PolicyReconciliationStatus,
                activeHasSnapshot ? View(enrollment.AppliedRules) : null, reconstructed,
                enrollment.TransitionReason, enrollment.TransitionApprovedBy, enrollment.TransitionApprovedAt,
                enrollment.TransitionSourceAuditIds ?? [], activeHasSnapshot
                    ? "Policy snapshot của chu kỳ hiện tại." : "Không đủ dữ liệu lịch sử."));
        }
        foreach (var cycleEvent in selected)
        {
            var payload = Parse(cycleEvent.PayloadJson);
            var previousStart = ReadInstant(payload, "previousCycle", "enrolledAt");
            var policy = ReadRules(payload, "previousCycle", "policy");
            var transition = transitions.Select(a => Parse(a.PayloadJson))
                .FirstOrDefault(item => ReadInstant(item, "cycleStartedAt") == previousStart);
            items.Add(new(previousStart, cycleEvent.CreatedAt, false, policy is not null,
                ReadString(payload, "previousCycle", "policy", "timeZone"),
                ReadString(payload, "previousCycle", "policy", "provenance"),
                ReadString(payload, "previousCycle", "policy", "reconciliationStatus"), policy,
                transition.ValueKind == JsonValueKind.Undefined ? null : ReadRules(transition, "after"),
                ReadString(transition, "reason"), ReadLong(transition, "approvedBy"),
                ReadInstant(transition, "approvedAt"), ReadLongs(transition, "sourceAuditIds"),
                policy is null ? "Không đủ dữ liệu lịch sử." : "Policy snapshot được giữ trong audit reset."));
        }
        return new(items, page, size, resetEvents.Count + 1);
    }

    private static JsonElement Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return default;
        try { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }
        catch (JsonException) { return default; }
    }

    private static JsonElement Property(JsonElement root, params string[] path)
    {
        foreach (var part in path)
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(part, out root)) return default;
        return root;
    }

    private static string? ReadString(JsonElement root, params string[] path)
    { var value = Property(root, path); return value.ValueKind == JsonValueKind.String ? value.GetString() : null; }
    private static long? ReadLong(JsonElement root, params string[] path)
    { var value = Property(root, path); return value.TryGetInt64(out var number) ? number : null; }
    private static DateTimeOffset? ReadInstant(JsonElement root, params string[] path)
    { var value = Property(root, path); return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date) ? date : null; }
    private static IReadOnlyList<long> ReadLongs(JsonElement root, params string[] path)
    { var value = Property(root, path); return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(x => x.TryGetInt64(out _)).Select(x => x.GetInt64()).ToArray() : []; }
    private static PolicyRulesView? ReadRules(JsonElement root, params string[] path)
    {
        var value = Property(root, path);
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("dueDays", out var days)
            || !days.TryGetInt32(out var dueDays) || !value.TryGetProperty("maxRetakes", out var retakes)
            || !retakes.TryGetInt32(out var maxRetakes) || !value.TryGetProperty("minAttendancePct", out var attendance)
            || !attendance.TryGetInt32(out var minAttendance)) return null;
        long? id = value.TryGetProperty("regulationId", out var regulation) && regulation.TryGetInt64(out var parsed) ? parsed : null;
        return new(id, dueDays, maxRetakes, minAttendance);
    }

    public async Task<TrainingPolicyCorrectionResultDto> ApproveAsync(long enrollmentId,
        ApproveTrainingPolicyCorrectionRequest request, CancellationToken cancellationToken)
        => await db.InTransactionAsync(async () =>
        {
            return await ApproveCoreAsync(enrollmentId, request, cancellationToken);
        }, cancellationToken);

    private async Task<TrainingPolicyCorrectionResultDto> ApproveCoreAsync(long enrollmentId,
        ApproveTrainingPolicyCorrectionRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors()
            .Check(!string.IsNullOrWhiteSpace(request.PreviewHash), "previewHash", "is required")
            .Check(!string.IsNullOrWhiteSpace(request.ApprovalNote), "approvalNote", "is required")
            .Check(request.ApprovalNote is null || request.ApprovalNote.Trim().Length <= 500,
                "approvalNote", "must be no more than 500 characters")
            .ThrowIfAny();

        var enrollment = await FindAsync(enrollmentId, cancellationToken);
        if (enrollment.PolicyProvenance != "LEGACY_UNVERIFIED")
            throw DomainException.RuleViolation("POLICY_RECONCILIATION_STATE",
                "This cycle is no longer awaiting reconciliation.");
        if (enrollment.PolicyReconciliationStatus == "TRANSITION_EXCEPTION")
            throw DomainException.RuleViolation("POLICY_RECONCILIATION_ALREADY_APPROVED",
                "A cycle-scoped rights-preserving transition exception is already active.");

        var preview = await PreviewAsync(enrollmentId, cancellationToken);
        if (!preview.EvidenceComplete || preview.Reconstructed is null || preview.RightsImpact is null)
            throw DomainException.RuleViolation("POLICY_EVIDENCE_INCOMPLETE",
                "The regulation audit chain is incomplete or inconsistent; the legacy policy was not changed.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(preview.PreviewHash!),
                Encoding.UTF8.GetBytes(request.PreviewHash!.Trim().ToLowerInvariant())))
            throw DomainException.RuleViolation("POLICY_PREVIEW_STALE",
                "The source audit, policy, attendance, attempts, or preview time changed. Generate a new preview.");

        var previousApprovals = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == EnrollmentEntity && a.EntityId == enrollmentId
                        && a.Action == AuditActions.PolicyReconciliationApproved)
            .Select(a => a.PayloadJson).ToListAsync(cancellationToken);
        var alreadyRecorded = previousApprovals.Any(payload => payload?.Contains(preview.PreviewHash!,
            StringComparison.Ordinal) == true);
        if (alreadyRecorded)
            throw DomainException.RuleViolation("POLICY_RECONCILIATION_ALREADY_APPROVED",
                "This preview has already been approved.");

        var before = View(enrollment.AppliedRules);
        var after = preview.Reconstructed;
        var audit = new
        {
            preview.PreviewHash,
            preview.PreviewedAt,
            ApprovalNote = request.ApprovalNote!.Trim(),
            Before = before,
            After = after,
            preview.DueDate,
            preview.SourceAuditIds,
            preview.RightsImpact,
            Applied = !preview.RightsImpact.WouldReduceRights,
            TransitionExceptionRecorded = preview.RightsImpact.WouldReduceRights,
            CycleStartedAt = enrollment.EnrolledAt,
            EffectiveRules = before,
            Reason = request.ApprovalNote!.Trim(),
            ApprovedBy = currentUser.RequireUserId(),
            ApprovedAt = clock.GetUtcNow(),
        };

        if (preview.RightsImpact.WouldReduceRights)
        {
            // Preserve exact-cycle gate values in the legacy policy columns. Store
            // reconstructed rules and the exception separately for transparent UI/audit.
            var claimed = await db.Enrollments.Where(e => e.Id == enrollmentId &&
                    (e.PolicyReconciliationStatus == "REQUIRED" || e.PolicyReconciliationStatus == "PENDING_RIGHTS_REVIEW"))
                .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.PolicyReconciliationStatus,
                    "APPROVAL_IN_PROGRESS"), cancellationToken);
            if (claimed != 1)
                throw DomainException.RuleViolation("POLICY_RECONCILIATION_CONCURRENT",
                    "This cycle changed while approval was in progress. Refresh and review its current state.");
            var actorId = currentUser.RequireUserId();
            var approvedAt = clock.GetUtcNow();
            enrollment.ApproveTransitionRightsException(
                new TrainingRules(after.RegulationId, after.DueDays, after.MaxRetakes, after.MinAttendancePct),
                request.ApprovalNote!, preview.SourceAuditIds, actorId, approvedAt);
            db.Audit(EnrollmentEntity, () => enrollment.Id,
                AuditActions.PolicyReconciliationTransitionException, audit);
            await db.SaveChangesAsync(cancellationToken);
            return new(enrollment.Id, false, true, enrollment.PolicyProvenance,
                enrollment.PolicyReconciliationStatus,
                "The reconstructed rule is recorded with a cycle-scoped exception. The effective retake and attendance values remain the existing cycle values; reset starts a new cycle under current policy.",
                before, after, preview.DueDate, preview.RightsImpact, preview.SourceAuditIds);
        }

        enrollment.ApplyAuditedPolicyCorrection(new TrainingRules(after.RegulationId, after.DueDays,
            after.MaxRetakes, after.MinAttendancePct));
        db.Audit(EnrollmentEntity, () => enrollment.Id, AuditActions.PolicyReconciliationApproved, audit);
        await db.SaveChangesAsync(cancellationToken);
        return new(enrollment.Id, true, false, enrollment.PolicyProvenance,
            enrollment.PolicyReconciliationStatus,
            "The evidence-backed policy fields were corrected. The existing deadline and training history were retained.",
            before, after, preview.DueDate, preview.RightsImpact, preview.SourceAuditIds);
    }

    private async Task<Reconstruction> ReconstructAsync(Enrollment enrollment, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (enrollment.PolicyProvenance != "LEGACY_UNVERIFIED")
            return new(null, [], ["Only LEGACY_UNVERIFIED cycles are eligible for this preview."]);

        var courseType = await db.Courses.AsNoTracking().Where(c => c.Id == enrollment.CourseId)
            .Select(c => c.CourseType).SingleAsync(cancellationToken);
        var cycleEvent = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == EnrollmentEntity && a.EntityId == enrollment.Id
                        && (a.Action == AuditActions.Assign || a.Action == AuditActions.Reset))
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var gaps = new List<string>();
        var usedIds = new HashSet<long>();
        if (cycleEvent is null)
            gaps.Add("The current assignment/reset cycle has no matching enrollment audit event.");
        else if ((cycleEvent.CreatedAt - enrollment.EnrolledAt).Duration() > TimeSpan.FromMinutes(2))
            gaps.Add("The latest assignment/reset audit timestamp does not match the current cycle start.");
        else
            usedIds.Add(cycleEvent.Id);

        var regulations = await db.TrainingRegulations.AsNoTracking()
            .Where(r => r.CourseType == courseType).ToListAsync(cancellationToken);
        var ids = regulations.Select(r => r.Id).ToList();
        var auditRows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == RegulationEntity && ids.Contains(a.EntityId))
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(cancellationToken);
        var versionsAtAssignment = new List<HistoricalRule>();

        foreach (var regulation in regulations)
        {
            var chain = auditRows.Where(a => a.EntityId == regulation.Id).ToList();
            if (chain.Count == 0 || chain[0].Action != AuditActions.Create)
            {
                gaps.Add($"Regulation {regulation.Id}: the audit chain does not begin with CREATE.");
                continue;
            }

            var parsed = new List<(AuditLog Audit, HistoricalRule Rule)>();
            foreach (var audit in chain)
            {
                if (audit.Action is not (AuditActions.Create or AuditActions.Update)
                    || !TryReadRule(audit.PayloadJson, regulation.Id, out var rule))
                {
                    gaps.Add($"Regulation {regulation.Id}: audit {audit.Id} lacks a complete policy payload.");
                    break;
                }
                parsed.Add((audit, rule));
            }
            if (parsed.Count != chain.Count) continue;

            var last = parsed[^1].Rule;
            if (last.CourseType != regulation.CourseType || last.MandatoryForRole != regulation.MandatoryForRole
                || last.PrerequisiteType != regulation.PrerequisiteType || last.EffectiveFrom != regulation.EffectiveFrom
                || last.DueDays != regulation.DueDays || last.MaxRetakes != regulation.MaxRetakes
                || last.MinAttendancePct != regulation.MinAttendancePct)
            {
                gaps.Add($"Regulation {regulation.Id}: current values differ from the latest audit payload.");
                continue;
            }
            foreach (var entry in parsed) usedIds.Add(entry.Audit.Id);

            var asOf = parsed.Where(p => p.Audit.CreatedAt <= enrollment.EnrolledAt).ToList();
            if (asOf.Count == 0)
            {
                if (last.EffectiveFrom <= enrollment.PolicyAssignedOn)
                    gaps.Add($"Regulation {regulation.Id}: an effective rule was first audited after this cycle began.");
                continue;
            }
            var selected = asOf[^1];
            if (selected.Rule.CourseType != courseType)
            {
                gaps.Add($"Regulation {regulation.Id}: audit course type does not match the course.");
                continue;
            }
            versionsAtAssignment.Add(selected.Rule);
        }

        if (gaps.Count > 0) return new(null, [.. usedIds.Order()], gaps);
        var selectedRule = versionsAtAssignment.Where(r => r.EffectiveFrom <= enrollment.PolicyAssignedOn)
            .OrderByDescending(r => r.EffectiveFrom).ThenByDescending(r => r.Id).FirstOrDefault();
        var reconstructed = selectedRule is null
            ? TrainingRules.Default
            : new TrainingRules(selectedRule.Id, selectedRule.DueDays, selectedRule.MaxRetakes,
                selectedRule.MinAttendancePct);
        return new(reconstructed, [.. usedIds.Order()], []);
    }

    private async Task<PolicyRightsImpact> ImpactAsync(Enrollment enrollment, TrainingRules candidate,
        CancellationToken cancellationToken)
    {
        var attendance = await new EnrollmentEvaluator(db).AttendanceAsync(enrollment, cancellationToken);
        var attempts = enrollment.CurrentAttempts().Count;
        var before = enrollment.AppliedRules;
        var beforeLeft = enrollment.RetakesLeft(before);
        var afterLeft = enrollment.RetakesLeft(candidate);
        var beforeAttendance = attendance.Meets(before.MinAttendancePct);
        var afterAttendance = attendance.Meets(candidate.MinAttendancePct);
        var modulesComplete = enrollment.Modules.All(m => m.IsComplete);
        var currentlyEligible = enrollment.State == EnrollmentState.Eligible && modulesComplete && beforeAttendance;
        var cycleCanStillGrantAssessment = enrollment.State is EnrollmentState.Assigned
            or EnrollmentState.InProgress or EnrollmentState.Eligible;
        var losesRetake = cycleCanStillGrantAssessment && !enrollment.HasPassedQuiz && afterLeft < beforeLeft;
        var losesAttendanceGate = cycleCanStillGrantAssessment && modulesComplete
            && beforeAttendance && !afterAttendance;
        var reduces = losesRetake || losesAttendanceGate;
        return new(attempts, beforeLeft, afterLeft, attendance.Percent, before.MinAttendancePct,
            candidate.MinAttendancePct, beforeAttendance, afterAttendance, currentlyEligible, reduces);
    }

    private async Task<Enrollment> FindAsync(long id, CancellationToken cancellationToken) =>
        await db.Enrollments.Include(e => e.Modules).Include(e => e.QuizAttempts)
            .SingleOrDefaultAsync(e => e.Id == id, cancellationToken)
        ?? throw DomainException.NotFound("Enrollment", id);

    private static PolicyRulesView View(TrainingRules r) =>
        new(r.RegulationId, r.DueDays, r.MaxRetakes, r.MinAttendancePct);

    private static bool TryReadRule(string? payload, long id, out HistoricalRule rule)
    {
        rule = default!;
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (!TryInt(root, "dueDays", out var dueDays) || !TryInt(root, "maxRetakes", out var maxRetakes)
                || !TryInt(root, "minAttendancePct", out var attendance)
                || !root.TryGetProperty("effectiveFrom", out var effectiveElement)
                || effectiveElement.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(effectiveElement.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var effectiveFrom)
                || !root.TryGetProperty("courseType", out var courseElement)
                || !TryEnum(courseElement, out CourseType courseType)
                || !TryNullableEnum(root, "mandatoryForRole", out RoleName? mandatoryForRole)
                || !TryNullableEnum(root, "prerequisiteType", out CourseType? prerequisiteType)) return false;
            rule = new(id, courseType, mandatoryForRole, prerequisiteType, effectiveFrom, dueDays, maxRetakes, attendance);
            return dueDays > 0 && maxRetakes >= 0 && attendance is >= 0 and <= 100;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        if (root.TryGetProperty(name, out var element) && element.TryGetInt32(out value)) return true;
        value = 0;
        return false;
    }

    private static bool TryEnum<T>(JsonElement element, out T value) where T : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.String
            && Enum.TryParse(element.GetString(), true, out value)) return true;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number)
            && Enum.IsDefined(typeof(T), number))
        {
            value = (T)Enum.ToObject(typeof(T), number);
            return true;
        }
        value = default;
        return false;
    }

    private static bool TryNullableEnum<T>(JsonElement root, string name, out T? value) where T : struct, Enum
    {
        value = null;
        if (!root.TryGetProperty(name, out var element)) return false;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (!TryEnum(element, out T parsed)) return false;
        value = parsed;
        return true;
    }

    private sealed record HistoricalRule(long Id, CourseType CourseType, RoleName? MandatoryForRole,
        CourseType? PrerequisiteType, DateOnly EffectiveFrom,
        int DueDays, int MaxRetakes, int MinAttendancePct);
    private sealed record Reconstruction(TrainingRules? Rules, IReadOnlyList<long> AuditIds,
        IReadOnlyList<string> Gaps);
}
