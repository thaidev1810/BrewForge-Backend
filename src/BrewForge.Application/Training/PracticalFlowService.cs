using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Courses;
using BrewForge.Application.Notifications;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

/// <summary>The subjects of the notifications of the practical flow; <see cref="NotificationCatalog"/> classifies them.</summary>
public static class PracticalNotices
{
    public const string QuizPassed = "Quiz passed";
    public const string Submitted = "Practical submitted";
    public const string Graded = "Practical passed";
    public const string Failed = "Practical not passed";
    public const string AwaitingApproval = "Practical awaiting approval";
    public const string Approved = "Practical approved";
    public const string Rejected = "Practical not approved";
    public const string RejectedForTrainer = "Graded practical not approved";
}

// ---------------------------------------------------------------- contract

public sealed record SelfAssessmentItemRequest(long? RecipeStepId, long? LessonId, bool? Done, string? Note);

/// <summary><c>{ practicalVideoId?, note?, selfAssessment: [ { recipeStepId | lessonId, done, note } ] }</c>.</summary>
public sealed record PracticalSubmissionRequest(long? PracticalVideoId, string? Note,
    IReadOnlyList<SelfAssessmentItemRequest>? SelfAssessment);

public sealed record PracticalReviewRequest(string? Note);

public sealed record PracticalSubmissionDto(long Id, long EnrollmentId, DateTimeOffset SubmittedAt, string? Note,
    IReadOnlyList<SelfAssessmentItem> SelfAssessment, long? PracticalVideoId, PracticalSubmissionStatus Status,
    DateTimeOffset? GradedAt);

public sealed record PracticalVerdictDto(long Id, long? SubmissionId, long EvaluatedBy, string? EvaluatorName,
    DateTimeOffset EvaluatedAt, bool Passed, IReadOnlyList<ChecklistMark> Items, string? Comment, long? PracticalVideoId,
    PracticalReviewStatus? ReviewStatus, string? ReviewerName, DateTimeOffset? ReviewedAt, string? ReviewNote);

/// <summary>Everything the trainee's practical screen needs, on one enrolment.</summary>
public sealed record PracticalStatusDto(long EnrollmentId, long CourseId, string CourseTitle, CertificationStage Stage,
    bool QuizPassed, IReadOnlyList<ChecklistItemDto> Checklist, IReadOnlyList<PracticalSubmissionDto> Submissions,
    IReadOnlyList<PracticalVerdictDto> Evaluations, long? CertificateId, long MaxVideoBytes);

/// <summary>A row of the trainer's grading queue or of the Training Manager's approval queue.</summary>
public sealed record PracticalQueueItemDto(long EnrollmentId, long TraineeId, string TraineeName, string? BranchName,
    long CourseId, string CourseTitle, CertificationStage Stage, PracticalSubmissionDto? Submission,
    PracticalVerdictDto? Evaluation, IReadOnlyList<ChecklistItemDto> Checklist);

/// <summary>
/// The practical after the quiz: the trainee hands it in, a trainer grades it,
/// the Training Manager approves it, and only then does the enrolment issue its
/// certificate. Notifies the next person at every step.
/// </summary>
public sealed class PracticalFlowService(IBrewForgeDbContext db, CourseService courses, CourseRenderer renderer,
    LearningService learning, AssessmentService assessment, ICurrentUser currentUser, TimeProvider clock)
{
    /// <summary>The trainee's own view, or a trainer's or manager's view of an enrolment.</summary>
    public async Task<PracticalStatusDto> GetStatusAsync(long enrollmentId, CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);
        var checklist = CourseRenderer.RenderChecklist(course,
            await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken));
        var names = await NamesAsync(enrollment.PracticalEvaluations
            .SelectMany(e => new[] { e.EvaluatedBy, e.ReviewedBy ?? 0 }), cancellationToken);
        var certificateId = enrollment.State == EnrollmentState.Passed
            ? await db.Certificates.AsNoTracking()
                .Where(c => c.UserId == enrollment.UserId && c.CourseId == enrollment.CourseId && c.Status != CertificateStatus.Superseded)
                .OrderByDescending(c => c.IssuedAt).Select(c => (long?)c.Id).FirstOrDefaultAsync(cancellationToken)
            : null;

        return new PracticalStatusDto(enrollment.Id, course.Id, course.Title, enrollment.Stage(), enrollment.HasPassedQuiz,
            checklist,
            [.. enrollment.PracticalSubmissions.OrderByDescending(s => s.SubmittedAt).Select(ToDto)],
            [.. enrollment.PracticalEvaluations.OrderByDescending(e => e.EvaluatedAt).Select(e => ToDto(e, names))],
            certificateId, PracticalVideo.MaxBytes);
    }

    /// <summary>
    /// The trainee hands in the practical. The recording, if any, was uploaded
    /// before through <c>POST enrollments/{id}/practical-videos</c>. The
    /// trainers who run the practical are told.
    /// </summary>
    public async Task<PracticalSubmissionDto> SubmitAsync(long enrollmentId, PracticalSubmissionRequest request,
        CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: true, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);

        var given = request.SelfAssessment ?? [];
        var errors = new FieldErrors();
        for (var i = 0; i < given.Count; i++)
        {
            errors.Check(given[i].Done is not null, $"selfAssessment[{i}].done", "is required");
        }
        errors.ThrowIfAny();
        var video = enrollment.PracticalVideos.SingleOrDefault(v => v.Id == request.PracticalVideoId);
        if (request.PracticalVideoId is not null && video is null)
        {
            throw DomainException.Validation("The submission names a recording that is not one of this enrolment.",
                new ErrorDetail("practicalVideoId", "is not a recording of this enrolment"));
        }
        var bySteps = course.RecipeVersionId is not null;
        var submission = enrollment.SubmitPractical(course, currentUser.RequireUserId(),
            [.. given.Select(i => new SelfAssessmentItem(bySteps ? i.RecipeStepId : null, bySteps ? null : i.LessonId,
                i.Done!.Value, string.IsNullOrWhiteSpace(i.Note) ? null : i.Note.Trim()))],
            request.Note, video, course.PracticalChecklistItemIds(), clock.GetUtcNow());

        db.Audit(AuditEntities.Enrollment, () => enrollment.Id, AuditActions.SubmitPractical,
            new { practicalVideoId = video?.Id, selfAssessed = given.Count, courseId = course.Id });
        await db.SaveChangesAsync(cancellationToken);

        var trainee = await db.Users.IgnoreQueryFilters().Where(u => u.Id == enrollment.UserId)
            .Select(u => u.FullName).SingleAsync(cancellationToken);
        foreach (var trainerId in await GradersAsync(enrollment, cancellationToken))
        {
            db.Notify(trainerId, PracticalNotices.Submitted,
                $"{trainee} handed in the practical of '{course.Title}'. Grade it in Practical assessments.",
                clock.GetUtcNow(), new { practicalSubmissionId = submission.Id, enrollmentId = enrollment.Id });
        }
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(submission);
    }

    /// <summary>
    /// The trainer's grading queue: <c>?status=SUBMITTED</c> (default, waiting)
    /// or <c>GRADED</c> (history). A trainer sees the submissions of the classes
    /// they run, and of enrolments outside any class.
    /// </summary>
    public async Task<IReadOnlyList<PracticalQueueItemDto>> GradingQueueAsync(string? status,
        CancellationToken cancellationToken)
    {
        var wanted = PagingExtensions.ParseFilter<PracticalSubmissionStatus>(status, "status") ?? PracticalSubmissionStatus.Submitted;
        var me = currentUser.RequireUserId();
        var enrollmentIds = await db.PracticalSubmissions.AsNoTracking()
            .Where(s => s.Status == wanted)
            .Join(db.Enrollments, s => s.EnrollmentId, e => e.Id, (s, e) => new { s.SubmittedAt, Enrollment = e })
            .Where(x => x.Enrollment.TrainingClassId == null || db.TrainingClasses.Any(c => c.Id == x.Enrollment.TrainingClassId
                && (c.OpenedBy == me || c.Sessions.Any(session => session.TrainerId == me))))
            .OrderByDescending(x => x.SubmittedAt)
            .Select(x => x.Enrollment.Id).Distinct().Take(200).ToListAsync(cancellationToken);

        return await QueueItemsAsync(enrollmentIds, e => wanted == PracticalSubmissionStatus.Submitted
            ? e.OpenSubmission()
            : e.PracticalSubmissions.Where(s => !s.IsOpen).OrderByDescending(s => s.SubmittedAt).FirstOrDefault(),
            cancellationToken);
    }

    /// <summary>
    /// The Training Manager's approval queue: <c>?status=PENDING</c> (default),
    /// <c>APPROVED</c> or <c>REJECTED</c>. One row per enrolment, its latest passed practical.
    /// </summary>
    public async Task<IReadOnlyList<PracticalQueueItemDto>> ReviewQueueAsync(string? status,
        CancellationToken cancellationToken)
    {
        var wanted = PagingExtensions.ParseFilter<PracticalReviewStatus>(status, "status") ?? PracticalReviewStatus.Pending;
        var enrollmentIds = await db.Enrollments.AsNoTracking()
            .SelectMany(e => e.PracticalEvaluations.Where(p => p.ReviewStatus == wanted),
                (e, p) => new { e.Id, At = p.ReviewedAt ?? p.EvaluatedAt })
            .OrderByDescending(x => x.At).Select(x => x.Id).Distinct().Take(200).ToListAsync(cancellationToken);

        return await QueueItemsAsync(enrollmentIds, _ => null, cancellationToken, wanted);
    }

    public Task<PracticalQueueItemDto> ApproveAsync(long evaluationId, PracticalReviewRequest request,
        CancellationToken cancellationToken) => ReviewAsync(evaluationId, approve: true, request.Note, cancellationToken);

    public Task<PracticalQueueItemDto> RejectAsync(long evaluationId, PracticalReviewRequest request,
        CancellationToken cancellationToken) => ReviewAsync(evaluationId, approve: false, request.Note, cancellationToken);

    /// <summary>
    /// The Training Manager's decision. Approval lets the enrolment issue the
    /// certificate at once (BR-21); a rejection sends the trainee back to hand
    /// the practical in again. The trainee and the grading trainer are told.
    /// </summary>
    private async Task<PracticalQueueItemDto> ReviewAsync(long evaluationId, bool approve, string? note,
        CancellationToken cancellationToken)
    {
        var enrollmentId = await db.Enrollments
                               .Where(e => e.PracticalEvaluations.Any(p => p.Id == evaluationId))
                               .Select(e => (long?)e.Id).SingleOrDefaultAsync(cancellationToken)
                           ?? throw DomainException.NotFound("Practical evaluation", evaluationId);
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);
        var now = clock.GetUtcNow();

        var evaluation = enrollment.ReviewPractical(evaluationId, currentUser.RequireUserId(), approve, note, now);
        db.Audit(AuditEntities.Enrollment, () => enrollment.Id,
            approve ? AuditActions.ApprovePractical : AuditActions.RejectPractical,
            new { practicalEvaluationId = evaluationId, evaluation.ReviewNote, traineeId = enrollment.UserId });

        if (approve)
        {
            db.Notify(evaluation.EvaluatedBy, PracticalNotices.Approved,
                $"The practical you graded on '{course.Title}' was approved; the certificate is issued.", now,
                new { practicalSubmissionId = evaluation.SubmissionId, enrollmentId = enrollment.Id });
            // Saves, issues the certificate and tells the trainee ("Certificate issued").
            await assessment.CertifyAsync(enrollment, course, cancellationToken);
        }
        else
        {
            db.Notify(enrollment.UserId, PracticalNotices.Rejected,
                $"The Training Manager did not approve your practical on '{course.Title}': {evaluation.ReviewNote} Hand it in again.",
                now, new { enrollmentId = enrollment.Id });
            db.Notify(evaluation.EvaluatedBy, PracticalNotices.RejectedForTrainer,
                $"The practical you graded on '{course.Title}' was not approved: {evaluation.ReviewNote}", now,
                new { practicalSubmissionId = evaluation.SubmissionId, enrollmentId = enrollment.Id });
            await db.SaveChangesAsync(cancellationToken);
        }

        return (await QueueItemsAsync([enrollment.Id], _ => null, cancellationToken,
            approve ? PracticalReviewStatus.Approved : PracticalReviewStatus.Rejected))[0];
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Who grades the practical of an enrolment: the trainers of its class, or every active trainer.</summary>
    private async Task<List<long>> GradersAsync(Enrollment enrollment, CancellationToken cancellationToken)
    {
        if (enrollment.TrainingClassId is { } classId)
        {
            var ofClass = await db.TrainingClasses.Where(c => c.Id == classId)
                .Select(c => new { c.OpenedBy, Trainers = c.Sessions.Select(s => s.TrainerId) })
                .SingleOrDefaultAsync(cancellationToken);
            if (ofClass is not null)
            {
                var ids = ofClass.Trainers.Append(ofClass.OpenedBy).Distinct().ToList();
                var active = await db.Users.IgnoreQueryFilters()
                    .Where(u => ids.Contains(u.Id) && u.Role.RoleName == RoleName.Trainer && u.Status == UserStatus.Active)
                    .Select(u => u.Id).ToListAsync(cancellationToken);
                if (active.Count > 0) return active;
            }
        }
        return await assessment.ActiveUsersAsync(RoleName.Trainer, cancellationToken);
    }

    private async Task<IReadOnlyList<PracticalQueueItemDto>> QueueItemsAsync(IReadOnlyList<long> enrollmentIds,
        Func<Enrollment, PracticalSubmission?> pickSubmission, CancellationToken cancellationToken,
        PracticalReviewStatus? review = null)
    {
        if (enrollmentIds.Count == 0) return [];
        var enrollments = await db.Enrollments.AsNoTracking()
            .Include(e => e.QuizAttempts).Include(e => e.PracticalEvaluations).Include(e => e.PracticalSubmissions)
            .Where(e => enrollmentIds.Contains(e.Id)).ToListAsync(cancellationToken);
        var people = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => enrollments.Select(e => e.UserId).Contains(u.Id))
            .Select(u => new
            {
                u.Id, u.FullName,
                BranchName = db.Branches.IgnoreQueryFilters().Where(b => b.Id == u.BranchId).Select(b => b.Name).FirstOrDefault(),
            })
            .ToDictionaryAsync(u => u.Id, cancellationToken);
        var names = await NamesAsync(enrollments.SelectMany(e => e.PracticalEvaluations)
            .SelectMany(e => new[] { e.EvaluatedBy, e.ReviewedBy ?? 0 }), cancellationToken);

        var checklists = new Dictionary<long, IReadOnlyList<ChecklistItemDto>>();
        var titles = new Dictionary<long, string>();
        foreach (var courseId in enrollments.Select(e => e.CourseId).Distinct())
        {
            var course = await courses.FindAsync(courseId, cancellationToken);
            titles[courseId] = course.Title;
            checklists[courseId] = CourseRenderer.RenderChecklist(course,
                await renderer.LoadSourceAsync(course.RecipeVersionId, cancellationToken));
        }

        var order = enrollmentIds.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        return
        [
            .. enrollments.OrderBy(e => order[e.Id]).Select(e =>
            {
                var evaluation = review is { } status
                    ? e.PracticalEvaluations.Where(p => p.ReviewStatus == status).OrderByDescending(p => p.EvaluatedAt).FirstOrDefault()
                    : null;
                var submission = pickSubmission(e)
                                 ?? (evaluation?.SubmissionId is { } sid ? e.PracticalSubmissions.FirstOrDefault(s => s.Id == sid) : null);
                evaluation ??= submission is null ? null : e.PracticalEvaluations.FirstOrDefault(p => p.SubmissionId == submission.Id);
                var person = people.GetValueOrDefault(e.UserId);
                return new PracticalQueueItemDto(e.Id, e.UserId, person?.FullName ?? "", person?.BranchName, e.CourseId,
                    titles[e.CourseId], e.Stage(), submission is null ? null : ToDto(submission),
                    evaluation is null ? null : ToDto(evaluation, names), checklists[e.CourseId]);
            }),
        ];
    }

    private async Task<Dictionary<long, string>> NamesAsync(IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(id => id > 0).Distinct().ToList();
        return wanted.Count == 0
            ? []
            : await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => wanted.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, cancellationToken);
    }

    private static PracticalSubmissionDto ToDto(PracticalSubmission submission) =>
        new(submission.Id, submission.EnrollmentId, submission.SubmittedAt, submission.Note, submission.SelfAssessment(),
            submission.PracticalVideoId, submission.Status, submission.GradedAt);

    private static PracticalVerdictDto ToDto(PracticalEvaluation evaluation, IReadOnlyDictionary<long, string> names) =>
        new(evaluation.Id, evaluation.SubmissionId, evaluation.EvaluatedBy, names.GetValueOrDefault(evaluation.EvaluatedBy),
            evaluation.EvaluatedAt, evaluation.Passed, evaluation.Marks(), evaluation.Comment, evaluation.PracticalVideoId,
            evaluation.ReviewStatus, evaluation.ReviewedBy is { } by ? names.GetValueOrDefault(by) : null,
            evaluation.ReviewedAt, evaluation.ReviewNote);
}
