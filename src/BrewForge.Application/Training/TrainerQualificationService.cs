using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Courses;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Recipes;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

public sealed record QualificationCreateRequest(long CourseId, string Name, IReadOnlyList<long> CandidateIds,
    IReadOnlyList<string> TeachingChecklist);
public sealed record QualificationExpertRequest(long ExpertId, string Scope, string Rationale);
public sealed record QualificationApprovalRequest(string Reason, IReadOnlyList<QualificationExpertRequest> Experts);
public sealed record QualificationReasonRequest(string Reason);
public sealed record QualificationSessionRequest(long ExpertAssignmentId, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, string Location);
public sealed record QualificationAttendanceRequest(bool Present, string Note);
public sealed record QualificationMark(string Item, bool Passed, string Note);
public sealed record QualificationEvaluationRequest(string Part, long PracticalVideoId,
    IReadOnlyList<QualificationMark> Marks, string Comment, string SubmissionKey);
public sealed record QualificationPerson(long Id, string Name, string Role);
public sealed record QualificationCourse(long Id, string Title, long RecipeVersionId, string RecipeName, int VersionNo);
public sealed record QualificationSop(long RecipeId, string RecipeName, string RecipeCode, int VersionNo);
public sealed record QualificationChecklistItem(string Item, int StepOrder, string ActionText);
public sealed record QualificationOptions(IReadOnlyList<QualificationCourse> Courses,
    IReadOnlyList<QualificationPerson> Candidates, IReadOnlyList<QualificationPerson> Experts);
public sealed record QualificationCandidateView(TrainerQualificationCandidate Candidate, string Name,
    bool TheoryComplete, bool QuizPassed, bool Attended, bool PerformancePassed, bool TeachingPassed,
    long? CertificateId, bool CanTeach, bool CurrentCycle, IReadOnlyList<PracticalVideoDto> Recordings,
    IReadOnlyList<TrainerQualificationEvaluation> Evaluations);
public sealed record QualificationRoundView(TrainerQualificationRound Round, string CourseTitle,
    IReadOnlyList<TrainerExpertAssignment> Experts, IReadOnlyList<TrainerQualificationSession> Sessions,
    IReadOnlyList<TrainerQualificationAttendance> Attendance, IReadOnlyList<QualificationCandidateView> Candidates,
    QualificationSop Sop, IReadOnlyList<QualificationChecklistItem> PerformanceItems, IReadOnlyList<QualificationPerson> People);

/// <summary>All writes share a transaction lock. Approvals, attendance corrections and attempts retain their history.</summary>
public sealed class TrainerQualificationService(IBrewForgeDbContext db, ICurrentUser user, TimeProvider clock,
    CourseService courses, AssignmentService assignments, AssessmentService assessments, IPracticalVideoStorage videos)
{
    private long Me => user.RequireUserId();
    private DateTimeOffset Now => clock.GetUtcNow();
    private static void Require(bool condition, string message)
    { if (!condition) throw DomainException.RuleViolation("TRAINER_QUALIFICATION", message); }
    private void Role(RoleName role)
    { if (user.Role != role) throw DomainException.Forbidden("TRAINER_QUALIFICATION", "This operation requires " + role + "."); }
    private static string Text(string? value, string field, int max = 2000)
    {
        var text = value?.Trim() ?? "";
        new FieldErrors().Check(text.Length > 0 && text.Length <= max, field, $"requires 1–{max} characters").ThrowIfAny();
        return text;
    }
    private Task<T> Write<T>(Func<Task<T>> action, CancellationToken ct) => db.InTransactionAsync(async () =>
    { await db.AdvisoryLockAsync("trainer-qualification", ct); return await action(); }, ct);
    private async Task<TrainerQualificationRound> Round(long id, CancellationToken ct) =>
        await db.TrainerQualificationRounds.SingleOrDefaultAsync(r => r.Id == id, ct)
        ?? throw DomainException.NotFound("Trainer qualification", id);
    private async Task<Course> CurrentCourse(TrainerQualificationRound round, CancellationToken ct)
    {
        var course = await courses.FindAsync(round.CourseId, ct);
        Require(course.CourseType == CourseType.Product && course.State == CourseState.Published && course.RecipeVersionId == round.RecipeVersionId
            && await db.RecipeVersions.AnyAsync(v => v.Id == round.RecipeVersionId && v.State == VersionState.Released, ct),
            "The PRODUCT course must be published and its exact SOP version still released.");
        return course;
    }
    private async Task<TrainerQualificationCandidate> Candidate(long roundId, long id, CancellationToken ct) =>
        await db.TrainerQualificationCandidates.SingleOrDefaultAsync(c => c.Id == id && c.RoundId == roundId, ct)
        ?? throw DomainException.NotFound("Qualification candidate", id);
    private async Task<Enrollment> Enrollment(TrainerQualificationCandidate candidate, CancellationToken ct)
    {
        var e = await db.Enrollments.IgnoreQueryFilters().Include(e => e.Modules).Include(e => e.Lessons)
            .Include(e => e.QuizAttempts).Include(e => e.PracticalVideos).Include(e => e.PracticalEvaluations)
            .SingleAsync(e => e.Id == candidate.EnrollmentId, ct);
        Require(e.UserId == candidate.UserId && e.EnrolledAt == candidate.CycleStartedAt
            && !await db.Enrollments.IgnoreQueryFilters().AnyAsync(n => n.UserId == e.UserId && n.CourseId == e.CourseId
                && n.EnrolledAt > e.EnrolledAt, ct), "This candidate belongs to an earlier enrollment cycle. Create a new round for the current cycle.");
        Require(await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == e.UserId && u.Status == UserStatus.Active
            && u.Role.RoleName == RoleName.Trainer, ct), "The candidate must remain an active trainer.");
        return e;
    }
    private async Task<TrainerExpertAssignment> Expert(long roundId, long candidateUserId, string? part, CancellationToken ct)
    {
        var active = await db.TrainerExpertAssignments.Where(a => a.RoundId == roundId && a.ExpertId == Me && a.RevokedAt == null
            && (part == null || a.Scope == "BOTH" || a.Scope == part)).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
        if (active is null || candidateUserId == Me || !await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == Me
                && u.Status == UserStatus.Active && (u.Role.RoleName == RoleName.RdSpecialist || u.Role.RoleName == RoleName.RdManager), ct))
            throw DomainException.Forbidden("QUALIFICATION_EXPERT_SCOPE", "An active approved expert assignment for this round and evaluation scope is required. Self-assessment is forbidden.");
        return active;
    }

    public async Task<QualificationOptions> OptionsAsync(CancellationToken ct)
    {
        if (user.Role is not (RoleName.TrainingManager or RoleName.RdManager))
            throw DomainException.Forbidden("TRAINER_QUALIFICATION", "Only qualification managers may browse people.");
        var available = await (from c in db.Courses join v in db.RecipeVersions on c.RecipeVersionId equals v.Id
            join recipe in db.Recipes on v.RecipeId equals recipe.Id
            where c.CourseType == CourseType.Product && c.State == CourseState.Published && v.State == VersionState.Released
            orderby c.Title select new QualificationCourse(c.Id, c.Title, v.Id, recipe.Name, v.VersionNo)).ToListAsync(ct);
        var people = await db.Users.IgnoreQueryFilters().Where(u => u.Status == UserStatus.Active
            && (u.Role.RoleName == RoleName.Trainer || u.Role.RoleName == RoleName.RdSpecialist || u.Role.RoleName == RoleName.RdManager))
            .OrderBy(u => u.FullName).Select(u => new { u.Id, u.FullName, u.Role.RoleName }).ToListAsync(ct);
        return new(available, people.Where(p => p.RoleName == RoleName.Trainer).Select(p => new QualificationPerson(p.Id, p.FullName, p.RoleName.Code())).ToList(),
            people.Where(p => p.RoleName != RoleName.Trainer).Select(p => new QualificationPerson(p.Id, p.FullName, p.RoleName.Code())).ToList());
    }

    public Task<TrainerQualificationRound> CreateAsync(QualificationCreateRequest request, CancellationToken ct) => Write(async () =>
    {
        Role(RoleName.TrainingManager);
        var round = new TrainerQualificationRound { CourseId = request.CourseId, Name = Text(request.Name, "name", 200), CreatedBy = Me, CreatedAt = Now };
        var course = await courses.FindAsync(request.CourseId, ct);
        Require(course.RecipeVersionId is not null, "Choose a version-bound PRODUCT course.");
        round.RecipeVersionId = course.RecipeVersionId!.Value;
        await CurrentCourse(round, ct);
        var ids = request.CandidateIds ?? [];
        new FieldErrors().Check(ids.Count is > 0 and <= 100 && ids.Distinct().Count() == ids.Count, "candidateIds", "choose 1–100 distinct trainers").ThrowIfAny();
        var candidates = await db.Users.IgnoreQueryFilters().Include(u => u.Role).Where(u => ids.Contains(u.Id)).ToListAsync(ct);
        Require(candidates.Count == ids.Count && candidates.All(u => u.IsActive && u.Role.RoleName == RoleName.Trainer), "Every candidate must be an active trainer.");
        var teaching = (request.TeachingChecklist ?? []).Select(x => Text(x, "teachingChecklist", 300)).ToList();
        new FieldErrors().Check(teaching.Count is >= 3 and <= 30 && teaching.Distinct().Count() == teaching.Count,
            "teachingChecklist", "define 3–30 distinct criteria covering demonstration, explanation and error correction").ThrowIfAny();
        var checklist = course.PracticalChecklistItemIds();
        Require(checklist.Count > 0, "The SOP must have a performance checklist.");
        round.PerformanceChecklistJson = JsonSerializer.Serialize(checklist.Select(x => x.ToString()).Order().ToList());
        round.TeachingChecklistJson = JsonSerializer.Serialize(teaching);
        db.TrainerQualificationRounds.Add(round);
        db.Audit("TrainerQualificationRound", () => round.Id, "CREATE", new { round.CourseId, round.RecipeVersionId, candidates = ids, teaching });
        await db.SaveChangesAsync(ct);
        var enrolled = await assignments.AssignToAsync(course, candidates, null, "New SOP trainer qualification: " + round.Name, ct, retakePassed: true);
        foreach (var item in enrolled)
        {
            var e = await db.Enrollments.IgnoreQueryFilters().SingleAsync(e => e.Id == item.EnrollmentId, ct);
            db.TrainerQualificationCandidates.Add(new() { RoundId = round.Id, UserId = item.UserId, EnrollmentId = e.Id, CycleStartedAt = e.EnrolledAt });
        }
        await db.SaveChangesAsync(ct);
        return round;
    }, ct);

    private async Task AddExperts(TrainerQualificationRound round, IReadOnlyList<QualificationExpertRequest>? requests, CancellationToken ct)
    {
        Require(requests is { Count: > 0 and <= 20 }, "Approve at least one expert assignment.");
        foreach (var request in requests!)
        {
            Require(request.Scope is "PERFORMANCE" or "TEACHING" or "BOTH", "Unknown expert scope.");
            if (request.ExpertId == Me) throw DomainException.Forbidden("QUALIFICATION_SELF_APPROVAL", "Another RD_MANAGER must approve your own expert assignment.");
            Require(await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == request.ExpertId && u.Status == UserStatus.Active
                && (u.Role.RoleName == RoleName.RdSpecialist || u.Role.RoleName == RoleName.RdManager), ct), "Choose an active R&D expert.");
            Require(!await db.TrainerExpertAssignments.AnyAsync(a => a.RoundId == round.Id && a.ExpertId == request.ExpertId && a.Scope == request.Scope && a.RevokedAt == null, ct)
                && !db.TrainerExpertAssignments.Local.Any(a => a.RoundId == round.Id && a.ExpertId == request.ExpertId && a.Scope == request.Scope && a.RevokedAt == null), "This expert scope is already assigned.");
            var assignment = new TrainerExpertAssignment { RoundId = round.Id, ExpertId = request.ExpertId, Scope = request.Scope,
                Rationale = Text(request.Rationale, "rationale"), ApprovedBy = Me, ApprovedAt = Now };
            db.TrainerExpertAssignments.Add(assignment);
            db.Audit("TrainerExpertAssignment", () => assignment.Id, "APPROVE", new { round.Id, round.RecipeVersionId, assignment.ExpertId, assignment.Scope, assignment.Rationale });
        }
    }
    public Task<TrainerQualificationRound> ApproveAsync(long id, QualificationApprovalRequest request, CancellationToken ct) => Write(async () =>
    {
        Role(RoleName.RdManager); var round = await Round(id, ct); await CurrentCourse(round, ct);
        Require(round.State == "PENDING_APPROVAL", "This round has already been approved.");
        round.ApprovalReason = Text(request.Reason, "reason");
        await AddExperts(round, request.Experts, ct);
        round.State = "APPROVED"; round.ApprovedBy = Me; round.ApprovedAt = Now;
        db.Audit("TrainerQualificationRound", () => id, "APPROVE", new { round.ApprovalReason, round.PerformanceChecklistJson, round.TeachingChecklistJson });
        await db.SaveChangesAsync(ct); return round;
    }, ct);
    public Task<bool> AssignExpertAsync(long id, QualificationExpertRequest request, CancellationToken ct) => Write(async () =>
    {
        Role(RoleName.RdManager); var round = await Round(id, ct); await CurrentCourse(round, ct);
        Require(round.State == "APPROVED", "Approve the round content first."); await AddExperts(round, [request], ct);
        await db.SaveChangesAsync(ct); return true;
    }, ct);
    public Task<bool> RevokeAsync(long id, long assignmentId, QualificationReasonRequest request, CancellationToken ct) => Write(async () =>
    {
        Role(RoleName.RdManager);
        var assignment = await db.TrainerExpertAssignments.SingleOrDefaultAsync(a => a.Id == assignmentId && a.RoundId == id, ct)
            ?? throw DomainException.NotFound("Expert assignment", assignmentId);
        Require(assignment.RevokedAt is null, "This assignment has already been revoked.");
        assignment.RevokedBy = Me; assignment.RevokedAt = Now; assignment.RevocationReason = Text(request.Reason, "reason");
        db.Audit("TrainerExpertAssignment", () => assignmentId, "REVOKE", new { assignment.RevocationReason });
        await db.SaveChangesAsync(ct); return true;
    }, ct);

    public Task<TrainerQualificationSession> SessionAsync(long id, QualificationSessionRequest request, CancellationToken ct) => Write(async () =>
    {
        Role(RoleName.TrainingManager); var round = await Round(id, ct); await CurrentCourse(round, ct);
        Require(round.State == "APPROVED", "Approve the round before scheduling its expert demonstration.");
        Require(request.EndsAt > request.StartsAt && request.EndsAt - request.StartsAt <= TimeSpan.FromHours(12), "The session requires a valid interval of at most 12 hours.");
        Require(await db.TrainerExpertAssignments.AnyAsync(a => a.Id == request.ExpertAssignmentId && a.RoundId == id && a.RevokedAt == null, ct), "The session expert assignment is not active in this round.");
        var session = new TrainerQualificationSession { RoundId = id, ExpertAssignmentId = request.ExpertAssignmentId,
            StartsAt = request.StartsAt.ToUniversalTime(), EndsAt = request.EndsAt.ToUniversalTime(), Location = Text(request.Location, "location", 500), CreatedBy = Me };
        db.TrainerQualificationSessions.Add(session);
        db.Audit("TrainerQualificationSession", () => session.Id, "CREATE", request);
        await db.SaveChangesAsync(ct); return session;
    }, ct);
    public Task<TrainerQualificationAttendance> AttendAsync(long id, long sessionId, long candidateId, QualificationAttendanceRequest request, CancellationToken ct) => Write(async () =>
    {
        var round = await Round(id, ct); await CurrentCourse(round, ct); Require(round.State == "APPROVED", "The round is not approved.");
        var c = await Candidate(id, candidateId, ct); await Enrollment(c, ct);
        await Expert(id, c.UserId, null, ct);
        var session = await db.TrainerQualificationSessions.SingleOrDefaultAsync(s => s.Id == sessionId && s.RoundId == id, ct)
            ?? throw DomainException.NotFound("Expert session", sessionId);
        Require(session.EndsAt <= Now && await db.TrainerExpertAssignments.AnyAsync(a => a.Id == session.ExpertAssignmentId && a.ExpertId == Me && a.RevokedAt == null, ct),
            "Only the assigned demonstration expert can attest attendance after the session ends.");
        var attendance = new TrainerQualificationAttendance { SessionId = sessionId, CandidateId = candidateId, Present = request.Present,
            Note = Text(request.Note, "note"), MarkedBy = Me, MarkedAt = Now };
        db.TrainerQualificationAttendances.Add(attendance);
        db.Audit("TrainerQualificationAttendance", () => attendance.Id, "RECORD", new { candidateId, request.Present, attendance.Note });
        await db.SaveChangesAsync(ct); return attendance;
    }, ct);

    private async Task RequirePath(TrainerQualificationRound round, TrainerQualificationCandidate c, Enrollment e, CancellationToken ct)
    {
        Require(round.State == "APPROVED" && e.CourseId == round.CourseId, "The candidate must belong to the approved round and exact course.");
        Require(e.ProgressPercent == 100 && e.HasPassedQuiz && e.State is EnrollmentState.Eligible or EnrollmentState.Passed,
            "Complete the PRODUCT theory and quiz before the qualification assessment.");
        Require(await AttendedAsync(db, c.Id, ct), "Attendance at this round's expert demonstration is required.");
    }
    public Task<PracticalVideoDto> UploadAsync(long id, long candidateId, string? fileName, long length, Stream content, CancellationToken ct) => Write(async () =>
    {
        var round = await Round(id, ct); var course = await CurrentCourse(round, ct); var c = await Candidate(id, candidateId, ct);
        var assignment = await Expert(id, c.UserId, null, ct); var e = await Enrollment(c, ct); await RequirePath(round, c, e, ct);
        var (extension, contentType) = PracticalVideo.Format(fileName); PracticalVideo.EnsureSize(length);
        var header = new byte[PracticalVideo.SignatureBytes];
        var count = await content.ReadAtLeastAsync(header, header.Length, false, ct);
        PracticalVideo.EnsureContent(fileName, header.AsSpan(0, count));
        using var inspected = new PrefixReadStream(header.AsMemory(0, count), content);
        var stored = await videos.SaveAsync(inspected, extension, PracticalVideo.MaxBytes, ct);
        if (stored is null) throw DomainException.Validation("The recording exceeds the maximum size.");
        try
        {
            using (var recording = videos.OpenRead(stored.Key))
            {
                if (recording is null) throw DomainException.Validation("The stored recording could not be verified.");
                VideoContainerValidator.Validate(recording, extension);
            }
            var video = e.AddQualificationRecording(course, Me, Path.GetFileName(fileName!.Trim()), contentType, stored.SizeBytes, stored.Sha256, stored.Key, Now);
            await db.SaveChangesAsync(ct);
            db.TrainerQualificationRecordings.Add(new() { CandidateId = c.Id, ExpertAssignmentId = assignment.Id, PracticalVideoId = video.Id });
            db.Audit("TrainerQualificationCandidate", () => c.Id, "UPLOAD_RECORDING", new { video.Id, video.FileName, video.Sha256, assignmentId = assignment.Id });
            await db.SaveChangesAsync(ct);
            return new PracticalVideoDto(video.Id, e.Id, Me, video.FileName, contentType, video.SizeBytes, video.Sha256, video.UploadedAt, null);
        }
        catch { await videos.DeleteAsync(stored.Key, CancellationToken.None); throw; }
    }, ct);

    public Task<TrainerQualificationEvaluation> EvaluateAsync(long id, long candidateId, QualificationEvaluationRequest request, CancellationToken ct) => Write(async () =>
    {
        Require(request.Part is "PERFORMANCE" or "TEACHING", "Choose PERFORMANCE or TEACHING.");
        var round = await Round(id, ct); var course = await CurrentCourse(round, ct); var c = await Candidate(id, candidateId, ct);
        var expert = await Expert(id, c.UserId, request.Part, ct); var e = await Enrollment(c, ct); await RequirePath(round, c, e, ct);
        var key = Text(request.SubmissionKey, "submissionKey", 100);
        Require(!await db.TrainerQualificationEvaluations.AnyAsync(a => a.SubmissionKey == key
            || a.CandidateId == candidateId && a.Part == request.Part && a.PracticalVideoId == request.PracticalVideoId, ct), "This submission or recording has already been evaluated for this part.");
        Require(!await db.TrainerQualificationEvaluations.AnyAsync(a => a.CandidateId == candidateId && a.Part == request.Part && a.Passed, ct), "This part has already passed. Only a failed part may be assessed again.");
        Require(await db.TrainerQualificationRecordings.AnyAsync(r => r.CandidateId == candidateId && r.PracticalVideoId == request.PracticalVideoId, ct), "Choose a recording from this candidate and round.");
        var video = e.PracticalVideos.SingleOrDefault(v => v.Id == request.PracticalVideoId && v.UploadedAt >= c.CycleStartedAt);
        Require(video is not null && video.UploadedBy == Me, "The evaluating expert must have run and uploaded this recording.");
        var expected = JsonSerializer.Deserialize<string[]>(request.Part == "PERFORMANCE" ? round.PerformanceChecklistJson : round.TeachingChecklistJson)!;
        var marks = request.Marks ?? [];
        new FieldErrors().Check(marks.Count == expected.Length && marks.Select(m => m.Item).Distinct().Count() == marks.Count
            && marks.All(m => expected.Contains(m.Item)), "marks", "mark every approved checklist item exactly once").ThrowIfAny();
        foreach (var mark in marks) Text(mark.Note, "marks.note", 500);
        var result = new TrainerQualificationEvaluation { CandidateId = c.Id, ExpertAssignmentId = expert.Id, Part = request.Part,
            PracticalVideoId = request.PracticalVideoId, MarksJson = JsonSerializer.Serialize(marks), Comment = Text(request.Comment, "comment"),
            Passed = marks.All(m => m.Passed), EvaluatedBy = Me, EvaluatedAt = Now, SubmissionKey = key };
        if (request.Part == "PERFORMANCE")
        {
            var checklist = course.PracticalChecklistItemIds();
            Require(expected.Order().SequenceEqual(checklist.Select(x => x.ToString()).Order()), "The approved performance checklist no longer matches this course.");
            var practical = e.EvaluatePractical(course, Me, marks.Select(m => new ChecklistMark(long.Parse(m.Item), m.Passed, m.Note)).ToList(), checklist, video, Now);
            await assessments.CertifyAsync(e, course, ct);
            result.PracticalEvaluationId = practical.Id;
        }
        db.TrainerQualificationEvaluations.Add(result);
        db.Audit("TrainerQualificationCandidate", () => candidateId, "EVALUATE_" + request.Part,
            new { roundId = id, assignmentId = expert.Id, result.Passed, result.PracticalVideoId, result.Comment, marks });
        await db.SaveChangesAsync(ct); return result;
    }, ct);

    internal static async Task<bool> AttendedAsync(IBrewForgeDbContext db, long candidateId, CancellationToken ct)
    {
        var records = await db.TrainerQualificationAttendances.Where(a => a.CandidateId == candidateId).OrderByDescending(a => a.Id).ToListAsync(ct);
        return records.GroupBy(a => a.SessionId).Any(g => g.First().Present);
    }
    /// <summary>Only this exact current cycle may replace workshop. Ordinary learners never enter this query.</summary>
    internal static async Task<bool> ReplacesWorkshopAsync(IBrewForgeDbContext db, Enrollment e, CancellationToken ct)
    {
        var ids = await (from c in db.TrainerQualificationCandidates join r in db.TrainerQualificationRounds on c.RoundId equals r.Id
            join course in db.Courses on r.CourseId equals course.Id
            where c.EnrollmentId == e.Id && c.UserId == e.UserId && c.CycleStartedAt == e.EnrolledAt && r.CourseId == e.CourseId
                && r.State == "APPROVED" && course.RecipeVersionId == r.RecipeVersionId
                && db.TrainerQualificationEvaluations.Any(a => a.CandidateId == c.Id && a.Part == "PERFORMANCE" && a.Passed)
            select c.Id).ToListAsync(ct);
        foreach (var id in ids) if (await AttendedAsync(db, id, ct)) return true;
        return false;
    }
    internal static async Task<HashSet<long>> TeachingQualifiedAsync(IBrewForgeDbContext db, long versionId, CancellationToken ct)
    {
        var candidates = await (from c in db.TrainerQualificationCandidates join r in db.TrainerQualificationRounds on c.RoundId equals r.Id
            join e in db.Enrollments.IgnoreQueryFilters() on c.EnrollmentId equals e.Id
            join course in db.Courses on r.CourseId equals course.Id
            join version in db.RecipeVersions on r.RecipeVersionId equals version.Id
            where r.State == "APPROVED" && r.RecipeVersionId == versionId && c.CycleStartedAt == e.EnrolledAt && e.State == EnrollmentState.Passed
                && course.State == CourseState.Published && course.RecipeVersionId == r.RecipeVersionId && version.State == VersionState.Released
                && db.Users.IgnoreQueryFilters().Any(u => u.Id == c.UserId && u.Status == UserStatus.Active && u.Role.RoleName == RoleName.Trainer)
                && !db.Enrollments.IgnoreQueryFilters().Any(n => n.UserId == c.UserId && n.CourseId == e.CourseId && n.EnrolledAt > e.EnrolledAt)
                && db.TrainerQualificationEvaluations.Any(a => a.CandidateId == c.Id && a.Part == "PERFORMANCE" && a.Passed)
                && db.TrainerQualificationEvaluations.Any(a => a.CandidateId == c.Id && a.Part == "TEACHING" && a.Passed)
            select new { c.Id, c.UserId }).ToListAsync(ct);
        var ids = new HashSet<long>();
        foreach (var c in candidates) if (await AttendedAsync(db, c.Id, ct)) ids.Add(c.UserId);
        return ids;
    }

    private IQueryable<TrainerQualificationRound> Visible() => user.Role is RoleName.TrainingManager or RoleName.RdManager
        ? db.TrainerQualificationRounds : db.TrainerQualificationRounds.Where(r =>
            db.TrainerQualificationCandidates.Any(c => c.RoundId == r.Id && c.UserId == user.UserId)
            || db.TrainerExpertAssignments.Any(a => a.RoundId == r.Id && a.ExpertId == user.UserId && a.RevokedAt == null));
    public async Task<IReadOnlyList<TrainerQualificationRound>> ListAsync(CancellationToken ct) =>
        await Visible().AsNoTracking().OrderByDescending(r => r.Id).ToListAsync(ct);
    public async Task<QualificationRoundView> GetAsync(long id, CancellationToken ct)
    {
        var round = await Visible().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw DomainException.NotFound("Trainer qualification", id);
        var experts = await db.TrainerExpertAssignments.AsNoTracking().Where(a => a.RoundId == id).OrderBy(a => a.Id).ToListAsync(ct);
        var sessions = await db.TrainerQualificationSessions.AsNoTracking().Where(s => s.RoundId == id).OrderBy(s => s.StartsAt).ToListAsync(ct);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var attendance = await db.TrainerQualificationAttendances.AsNoTracking().Where(a => sessionIds.Contains(a.SessionId)).OrderBy(a => a.Id).ToListAsync(ct);
        var candidates = await db.TrainerQualificationCandidates.AsNoTracking().Where(c => c.RoundId == id
            && (user.Role != RoleName.Trainer || c.UserId == user.UserId)).OrderBy(c => c.Id).ToListAsync(ct);
        var rows = new List<QualificationCandidateView>();
        var teach = await TeachingQualifiedAsync(db, round.RecipeVersionId, ct);
        foreach (var c in candidates)
        {
            var e = await db.Enrollments.IgnoreQueryFilters().AsNoTracking().Include(e => e.Modules).Include(e => e.QuizAttempts).SingleAsync(e => e.Id == c.EnrollmentId, ct);
            var evaluations = await db.TrainerQualificationEvaluations.AsNoTracking().Where(a => a.CandidateId == c.Id).OrderBy(a => a.Id).ToListAsync(ct);
            var videoIds = await db.TrainerQualificationRecordings.Where(r => r.CandidateId == c.Id).Select(r => r.PracticalVideoId).ToListAsync(ct);
            var recordings = await db.PracticalVideos.AsNoTracking().Where(v => videoIds.Contains(v.Id)).OrderByDescending(v => v.Id)
                .Select(v => new PracticalVideoDto(v.Id, v.EnrollmentId, v.UploadedBy, v.FileName, v.ContentType, v.SizeBytes, v.Sha256, v.UploadedAt, null)).ToListAsync(ct);
            var certificate = await db.Certificates.AsNoTracking().Where(cert => cert.UserId == c.UserId && cert.RecipeVersionId == round.RecipeVersionId && cert.Status == CertificateStatus.Valid).Select(cert => (long?)cert.Id).FirstOrDefaultAsync(ct);
            var current = e.EnrolledAt == c.CycleStartedAt && !await db.Enrollments.IgnoreQueryFilters().AnyAsync(n => n.UserId == c.UserId && n.CourseId == e.CourseId && n.EnrolledAt > e.EnrolledAt, ct);
            rows.Add(new(c, await db.Users.IgnoreQueryFilters().Where(u => u.Id == c.UserId).Select(u => u.FullName).SingleAsync(ct),
                e.ProgressPercent == 100, e.HasPassedQuiz, await AttendedAsync(db, c.Id, ct), evaluations.Any(a => a.Part == "PERFORMANCE" && a.Passed),
                evaluations.Any(a => a.Part == "TEACHING" && a.Passed), certificate, certificate is not null && teach.Contains(c.UserId), current, recordings, evaluations));
        }
        var sop = await (from version in db.RecipeVersions join recipe in db.Recipes on version.RecipeId equals recipe.Id
            where version.Id == round.RecipeVersionId
            select new QualificationSop(recipe.Id, recipe.Name, recipe.RecipeCode, version.VersionNo)).SingleAsync(ct);
        var checklistIds = JsonSerializer.Deserialize<string[]>(round.PerformanceChecklistJson)!.Select(long.Parse).ToArray();
        var steps = await db.RecipeVersions.Where(v => v.Id == round.RecipeVersionId).SelectMany(v => v.Steps)
            .Where(s => checklistIds.Contains(s.Id)).OrderBy(s => s.StepOrder)
            .Select(s => new { s.Id, s.StepOrder, s.ActionText }).ToListAsync(ct);
        var peopleIds = experts.Select(a => a.ExpertId).Concat(experts.Select(a => a.ApprovedBy))
            .Concat(experts.Where(a => a.RevokedBy != null).Select(a => a.RevokedBy!.Value))
            .Concat(rows.Select(c => c.Candidate.UserId)).Append(round.CreatedBy).Append(round.ApprovedBy ?? round.CreatedBy).Distinct().ToArray();
        var people = await db.Users.IgnoreQueryFilters().Where(u => peopleIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Role.RoleName }).ToListAsync(ct);
        return new(round, await db.Courses.Where(c => c.Id == round.CourseId).Select(c => c.Title).SingleAsync(ct), experts, sessions, attendance, rows,
            sop, steps.Select(s => new QualificationChecklistItem(s.Id.ToString(), s.StepOrder, s.ActionText)).ToList(),
            people.Select(p => new QualificationPerson(p.Id, p.FullName, p.RoleName.Code())).ToList());
    }
    public async Task<PracticalVideoContent> OpenAsync(long id, long candidateId, long videoId, CancellationToken ct)
    {
        var view = await GetAsync(id, ct);
        var c = view.Candidates.SingleOrDefault(c => c.Candidate.Id == candidateId);
        if (c is null || !c.Recordings.Any(v => v.Id == videoId)) throw DomainException.NotFound("Qualification recording", videoId);
        var v = await db.PracticalVideos.AsNoTracking().SingleAsync(v => v.Id == videoId, ct);
        return new(videos.OpenRead(v.StorageKey) ?? throw DomainException.NotFound("Qualification recording", videoId), v.ContentType, v.FileName);
    }
}
