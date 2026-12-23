using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Courses;
using BrewForge.Application.Launch;
using BrewForge.Application.Notifications;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

// ---------------------------------------------------------------- quiz

/// <summary>A question as the learner sees it: without the answer.</summary>
public sealed record LearnerQuestionDto(long Id, long CourseModuleId, ModuleType ModuleType, string QuestionText,
    IReadOnlyList<QuizOption> Options);

public sealed record LearnerQuizDto(long QuizId, string Title, int PassScore, int RetakesLeft,
    IReadOnlyList<LearnerQuestionDto> Questions);

public sealed record QuizAttemptRequest(IReadOnlyList<QuizAnswerRequest>? Answers);

public sealed record QuizAnswerRequest(long? QuestionId, string? SelectedOption);

public sealed record ModuleScoreDto(ModuleType ModuleType, int Correct, int Total);

/// <summary>The quiz attempt result of the API contract, plus the certificate when this attempt earned one.</summary>
public sealed record QuizAttemptResultDto(int AttemptNo, int Score, bool Passed, int PassScore, int RetakesLeft,
    EnrollmentState EnrollmentState, IReadOnlyList<ModuleScoreDto> PerModule, DateTimeOffset AttemptedAt,
    long? CertificateId);

// ---------------------------------------------------------------- practical

/// <summary>The recording a practical evaluation is judged from, without its content.</summary>
public sealed record PracticalVideoDto(long Id, long EnrollmentId, long UploadedBy, string FileName, string ContentType,
    long SizeBytes, string Sha256, DateTimeOffset UploadedAt, long? EvaluationId);

/// <summary>A recording as it is served: its content and what the response says about it.</summary>
public sealed record PracticalVideoContent(Stream Content, string ContentType, string FileName);

/// <summary>
/// <c>submissionId</c> grades what the trainee handed in; without it the
/// practical was observed in person and <c>practicalVideoId</c> names the
/// trainer's recording.
/// </summary>
public sealed record PracticalEvaluationRequest(long? PracticalVideoId, IReadOnlyList<ChecklistMarkRequest>? Items,
    long? SubmissionId = null, string? Comment = null);

/// <summary>An item is named by <c>recipeStepId</c>, or by <c>lessonId</c> on a course that is built from no recipe.</summary>
public sealed record ChecklistMarkRequest(long? RecipeStepId, long? LessonId, bool? Passed, string? Note);

public sealed record PracticalEvaluationDto(long Id, long EnrollmentId, long EvaluatedBy, bool Passed,
    DateTimeOffset EvaluatedAt, IReadOnlyList<ChecklistMark> Items, long? PracticalVideoId,
    EnrollmentState EnrollmentState, long? CertificateId, long? SubmissionId = null, string? Comment = null,
    PracticalReviewStatus? ReviewStatus = null);

// ---------------------------------------------------------------- certificates

public sealed record CertificateDto(long Id, long UserId, string FullName, long? BranchId, long CourseId,
    string CourseTitle, long? RecipeVersionId, string? RecipeCode, string? RecipeName, int? VersionNo,
    DateTimeOffset IssuedAt, CertificateStatus Status, long? SupersededBy);

/// <summary>
/// UC-15 to UC-17. A certificate is never requested here: it is issued by
/// the enrolment itself the moment the last of its three conditions is met.
/// </summary>
public sealed class AssessmentService(IBrewForgeDbContext db, CourseService courses, LearningService learning,
    EnrollmentEvaluator evaluator, LaunchReadinessService readiness, IPracticalVideoStorage videos,
    ICurrentUser currentUser, TimeProvider clock)
{
    /// <summary>
    /// The quiz as the learner takes it. Behind the same gate as the attempt
    /// itself, so the questions cannot be read before the course is done.
    /// </summary>
    public async Task<LearnerQuizDto> GetQuizAsync(long enrollmentId, CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: true, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);
        var (rules, attendance) = await evaluator.LoadAsync(enrollment, course.CourseType, cancellationToken);
        enrollment.EnsureEligibleForAssessment(attendance, rules);

        var moduleTypes = course.Modules.ToDictionary(m => m.Id, m => m.ModuleType);
        return new LearnerQuizDto(course.Quiz.Id, course.Quiz.Title, course.Quiz.PassScore, enrollment.RetakesLeft(rules),
        [
            .. course.Quiz.Questions.OrderBy(q => q.Id).Select(q =>
                new LearnerQuestionDto(q.Id, q.CourseModuleId, moduleTypes[q.CourseModuleId], q.QuestionText, q.Options())),
        ]);
    }

    /// <summary>UC-15. 409 BR-32 if not eligible, 409 BR-33 if no retakes are left.</summary>
    public async Task<QuizAttemptResultDto> AttemptQuizAsync(long enrollmentId, QuizAttemptRequest request,
        CancellationToken cancellationToken, bool fromExam = false)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: true, cancellationToken);
        if (!fromExam)
        {
            if (await db.ExamSessions.AnyAsync(s => s.EnrollmentId == enrollmentId && s.Status == ExamSessionStatus.Active,
                    cancellationToken))
            {
                throw DomainException.RuleViolation(ExamSession.Rule,
                    "An exam is open for this enrolment; answers are handed in through the exam.");
            }
            var lockdown = await db.SystemSettings.AsNoTracking()
                .Where(s => s.SettingKey == Domain.MasterData.SystemSetting.ExamLockdownRequired)
                .Select(s => s.Value).SingleOrDefaultAsync(cancellationToken);
            if (lockdown == "true")
            {
                throw DomainException.RuleViolation(ExamSession.Rule,
                    "This quiz is taken in exam mode: start an exam session first.");
            }
        }
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);
        var (rules, attendance) = await evaluator.LoadAsync(enrollment, course.CourseType, cancellationToken);

        var given = request.Answers ?? [];
        new FieldErrors()
            .Check(given.All(a => a.QuestionId is not null), "answers", "every answer must name a questionId")
            .Check(given.Select(a => a.QuestionId).Distinct().Count() == given.Count, "answers", "answers the same question more than once")
            .ThrowIfAny();
        var answers = given.ToDictionary(a => a.QuestionId!.Value, a => a.SelectedOption?.Trim());

        var result = enrollment.AttemptQuiz(course, answers, attendance, rules, clock.GetUtcNow());

        db.Audit(AuditEntities.Enrollment, () => enrollment.Id, AuditActions.QuizAttempt, new
        {
            result.Attempt.AttemptNo, result.Attempt.Score, result.Attempt.Passed, result.RetakesLeft,
            state = enrollment.State.Code(),
        });
        if (enrollment.State == EnrollmentState.Locked)
        {
            await NotifyTrainingManagersAsync(enrollment, course, cancellationToken);
        }
        if (result.Attempt.Passed)
        {
            db.Notify(enrollment.UserId, PracticalNotices.QuizPassed,
                $"You passed the quiz of '{course.Title}'. Next: hand in your practical (self-assessment or video) for your trainer to grade.",
                clock.GetUtcNow(), new { enrollmentId = enrollment.Id });
        }
        var certificate = await CertifyAsync(enrollment, course, cancellationToken);

        return ToDto(result.Attempt, result.PassScore, enrollment.RetakesLeft(rules), enrollment.State, certificate?.Id);
    }

    public async Task<IReadOnlyList<QuizAttemptResultDto>> ListAttemptsAsync(long enrollmentId,
        CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var course = await db.Courses.AsNoTracking().Include(c => c.Quiz)
            .SingleAsync(c => c.Id == enrollment.CourseId, cancellationToken);
        var rules = await evaluator.RulesAsync(course.CourseType, enrollment.EnrolledOn, cancellationToken);

        return
        [
            .. enrollment.QuizAttempts.OrderBy(a => a.AttemptNo)
                .Select(a => ToDto(a, course.Quiz.PassScore, enrollment.RetakesLeft(rules), enrollment.State, null)),
        ];
    }

    /// <summary>
    /// The recording of a practical, uploaded by the trainer who ran it:
    /// 403 BR-14 for the trainee, 403 for a trainer who does not run the
    /// practical of the class. Whatever can be refused is refused before a
    /// byte is stored.
    /// </summary>
    public async Task<PracticalVideoDto> UploadPracticalVideoAsync(long enrollmentId, string? fileName,
        long announcedLength, Stream content, CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);
        var uploaderId = currentUser.RequireUserId();
        var runsThePractical = uploaderId == enrollment.UserId
                               || await RunsThePracticalAsync(enrollment, uploaderId, cancellationToken);

        enrollment.EnsureAcceptsPracticalVideo(course, uploaderId, runsThePractical);
        var (extension, contentType) = PracticalVideo.Format(fileName);
        PracticalVideo.EnsureSize(announcedLength);

        var stored = await videos.SaveAsync(content, extension, PracticalVideo.MaxBytes, cancellationToken);
        if (stored is null) PracticalVideo.EnsureSize(PracticalVideo.MaxBytes + 1);
        try
        {
            var video = enrollment.AddPracticalVideo(course, uploaderId, runsThePractical,
                Path.GetFileName(fileName!.Trim()), contentType, stored!.SizeBytes, stored.Sha256, stored.Key,
                clock.GetUtcNow());
            db.Audit(AuditEntities.Enrollment, () => enrollment.Id, AuditActions.UploadPracticalVideo,
                new { video.FileName, video.SizeBytes, video.Sha256, traineeId = enrollment.UserId });
            await db.SaveChangesAsync(cancellationToken);
            return ToDto(video, enrollment);
        }
        catch
        {
            // A file nothing refers to is not kept.
            await videos.DeleteAsync(stored!.Key, CancellationToken.None);
            throw;
        }
    }

    /// <summary>The recordings of an enrolment, newest first, each with the evaluation it was used for.</summary>
    public async Task<IReadOnlyList<PracticalVideoDto>> ListPracticalVideosAsync(long enrollmentId,
        CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        return [.. enrollment.PracticalVideos.OrderByDescending(v => v.UploadedAt).Select(v => ToDto(v, enrollment))];
    }

    /// <summary>
    /// The recording itself. Who may see it follows from its enrolment: a
    /// trainee only their own, a store-level caller only their branch.
    /// </summary>
    public async Task<PracticalVideoContent> OpenPracticalVideoAsync(long videoId, CancellationToken cancellationToken)
    {
        var video = await db.PracticalVideos.AsNoTracking().SingleOrDefaultAsync(v => v.Id == videoId, cancellationToken)
                    ?? throw DomainException.NotFound("Practical video", videoId);
        var ownOnly = currentUser.Role == RoleName.Trainee;
        var ownerId = currentUser.UserId;
        var visible = await db.Enrollments.AnyAsync(
            e => e.Id == video.EnrollmentId && (!ownOnly || e.UserId == ownerId), cancellationToken);
        var content = visible ? videos.OpenRead(video.StorageKey) : null;

        return content is null
            ? throw DomainException.NotFound("Practical video", videoId)
            : new PracticalVideoContent(content, video.ContentType, video.FileName);
    }

    /// <summary>
    /// The trainer who runs the practical of a class is the one who opened
    /// the class or teaches one of its sessions. An enrolment that belongs
    /// to no class has no such person, so any trainer may run its practical.
    /// </summary>
    internal async Task<bool> RunsThePracticalAsync(Enrollment enrollment, long userId,
        CancellationToken cancellationToken)
    {
        if (enrollment.TrainingClassId is not { } classId) return true;
        return await db.TrainingClasses.AnyAsync(
            c => c.Id == classId && (c.OpenedBy == userId || c.Sessions.Any(s => s.TrainerId == userId)),
            cancellationToken);
    }

    private static PracticalVideoDto ToDto(PracticalVideo video, Enrollment enrollment) =>
        new(video.Id, video.EnrollmentId, video.UploadedBy, video.FileName, video.ContentType, video.SizeBytes,
            video.Sha256, video.UploadedAt,
            enrollment.PracticalEvaluations.FirstOrDefault(e => e.PracticalVideoId == video.Id)?.Id);

    /// <summary>
    /// UC-16. 403 BR-14 if the evaluator is the trainee; 409 without the
    /// recording of the practical, uploaded by the evaluator.
    /// </summary>
    public async Task<PracticalEvaluationDto> EvaluatePracticalAsync(long enrollmentId,
        PracticalEvaluationRequest request, CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var course = await courses.FindAsync(enrollment.CourseId, cancellationToken);

        var items = request.Items ?? throw DomainException.Validation("The evaluation has no items.",
            new ErrorDetail("items", "is required"));
        var bySteps = course.RecipeVersionId is not null;
        var errors = new FieldErrors();
        for (var i = 0; i < items.Count; i++)
        {
            errors.Check(bySteps ? items[i].RecipeStepId is not null : items[i].LessonId is not null,
                    $"items[{i}].{(bySteps ? "recipeStepId" : "lessonId")}", "is required")
                .Check(items[i].Passed is not null, $"items[{i}].passed", "is required");
        }
        errors.ThrowIfAny();

        var checklist = course.PracticalChecklistItemIds();
        var video = enrollment.PracticalVideos.SingleOrDefault(v => v.Id == request.PracticalVideoId);
        if (request.PracticalVideoId is not null && video is null)
        {
            throw DomainException.Validation("The evaluation names a recording that is not one of this enrolment.",
                new ErrorDetail("practicalVideoId", "is not a recording of this enrolment"));
        }
        var submission = enrollment.PracticalSubmissions.SingleOrDefault(s => s.Id == request.SubmissionId);
        if (request.SubmissionId is not null && submission is null)
        {
            throw DomainException.Validation("The evaluation names a submission that is not one of this enrolment.",
                new ErrorDetail("submissionId", "is not a submission of this enrolment"));
        }
        var evaluatorId = currentUser.RequireUserId();
        if (submission is not null && !await RunsThePracticalAsync(enrollment, evaluatorId, cancellationToken))
        {
            throw DomainException.Forbidden(PracticalSubmission.Rule,
                "A submission is graded by a trainer who runs the practical of this class.");
        }
        var evaluation = enrollment.EvaluatePractical(course, evaluatorId,
            [.. items.Select(i => new ChecklistMark(bySteps ? i.RecipeStepId : null, i.Passed!.Value,
                string.IsNullOrWhiteSpace(i.Note) ? null : i.Note.Trim(), bySteps ? null : i.LessonId))],
            checklist, video, clock.GetUtcNow(), submission, request.Comment);

        db.Audit(AuditEntities.Enrollment, () => enrollment.Id, AuditActions.PracticalEvaluation,
            new
            {
                evaluation.Passed, items = items.Count, traineeId = enrollment.UserId,
                practicalVideoId = evaluation.Video?.Id, submissionId = submission?.Id,
                reviewStatus = evaluation.ReviewStatus?.ToString().ToUpperInvariant(),
            });
        await db.SaveChangesAsync(cancellationToken);
        await NotifyGradedAsync(enrollment, course, evaluation, cancellationToken);
        var certificate = await CertifyAsync(enrollment, course, cancellationToken);

        return new PracticalEvaluationDto(evaluation.Id, enrollment.Id, evaluation.EvaluatedBy, evaluation.Passed,
            evaluation.EvaluatedAt, evaluation.Marks(), evaluation.PracticalVideoId, enrollment.State, certificate?.Id,
            evaluation.SubmissionId, evaluation.Comment, evaluation.ReviewStatus);
    }

    public async Task<IReadOnlyList<CertificateDto>> MyCertificatesAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        return await ToDtosAsync(db.Certificates.AsNoTracking().Where(c => c.UserId == userId), cancellationToken);
    }

    public async Task<CertificateDto> GetCertificateAsync(long id, CancellationToken cancellationToken)
    {
        var certificate = (await ToDtosAsync(db.Certificates.AsNoTracking().Where(c => c.Id == id), cancellationToken))
                          .SingleOrDefault() ?? throw DomainException.NotFound("Certificate", id);
        // A trainee sees only their own; anyone else's does not exist for them.
        if (currentUser.Role == RoleName.Trainee && certificate.UserId != currentUser.UserId)
        {
            throw DomainException.NotFound("Certificate", id);
        }
        return certificate;
    }

    /// <summary>
    /// Saves the assessment just made and lets the enrolment issue its
    /// certificate if it now can (BR-21). Issuing recounts the certified
    /// staff of the trainee's branch for the launch gate.
    /// </summary>
    internal async Task<Certificate?> CertifyAsync(Enrollment enrollment, Course course,
        CancellationToken cancellationToken)
    {
        var owned = await db.Certificates.Where(c => c.UserId == enrollment.UserId && c.CourseId == course.Id)
            .ToListAsync(cancellationToken);

        var certificate = enrollment.TryCertify(course, owned, clock.GetUtcNow());
        if (certificate is null)
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        if (!owned.Contains(certificate)) db.Certificates.Add(certificate);
        db.Audit(AuditEntities.Certificate, () => certificate.Id, AuditActions.IssueCertificate, new
        {
            certificate.UserId, certificate.CourseId, certificate.RecipeVersionId, enrollmentId = enrollment.Id,
            superseded = owned.Where(c => c.Status == CertificateStatus.Superseded && !ReferenceEquals(c, certificate)).Select(c => c.Id),
        });
        db.Notify(enrollment.UserId, "Certificate issued", $"You are now certified on '{course.Title}'.",
            clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);

        await readiness.RecomputeForCertificateAsync(certificate.UserId, certificate.RecipeVersionId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return certificate;
    }

    /// <summary>The trainee learns the verdict; a pass also goes to every Training Manager for approval.</summary>
    private async Task NotifyGradedAsync(Enrollment enrollment, Course course, PracticalEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var context = new { enrollmentId = enrollment.Id, practicalEvaluationId = evaluation.Id };
        if (evaluation.Passed)
        {
            db.Notify(enrollment.UserId, PracticalNotices.Graded,
                $"Your practical on '{course.Title}' passed. It now waits for the Training Manager's approval.",
                now, new { enrollmentId = enrollment.Id });
            foreach (var managerId in await ActiveUsersAsync(RoleName.TrainingManager, cancellationToken))
            {
                db.Notify(managerId, PracticalNotices.AwaitingApproval,
                    $"A passed practical on '{course.Title}' waits for your approval before the certificate is issued.",
                    now, context);
            }
        }
        else
        {
            db.Notify(enrollment.UserId, PracticalNotices.Failed,
                $"Your practical on '{course.Title}' did not pass. Read the trainer's notes and hand it in again.",
                now, new { enrollmentId = enrollment.Id });
        }
    }

    internal Task<List<long>> ActiveUsersAsync(RoleName role, CancellationToken cancellationToken) =>
        db.Users.IgnoreQueryFilters()
            .Where(u => u.Role.RoleName == role && u.Status == UserStatus.Active)
            .Select(u => u.Id).ToListAsync(cancellationToken);

    private async Task NotifyTrainingManagersAsync(Enrollment enrollment, Course course,
        CancellationToken cancellationToken)
    {
        var managers = await db.Users.IgnoreQueryFilters()
            .Where(u => u.Role.RoleName == RoleName.TrainingManager && u.Status == UserStatus.Active)
            .Select(u => u.Id).ToListAsync(cancellationToken);
        foreach (var managerId in managers)
        {
            db.Notify(managerId, "Enrolment locked",
                $"Enrolment {enrollment.Id} on '{course.Title}' used every retake and is locked.",
                clock.GetUtcNow(), new { enrollmentId = enrollment.Id });
        }
    }

    private async Task<List<CertificateDto>> ToDtosAsync(IQueryable<Certificate> certificates,
        CancellationToken cancellationToken)
    {
        var rows = await certificates
            .Join(db.Users.IgnoreQueryFilters(), c => c.UserId, u => u.Id, (c, u) => new { Certificate = c, u.FullName, u.BranchId })
            .Join(db.Courses, x => x.Certificate.CourseId, course => course.Id, (x, course) => new { x.Certificate, x.FullName, x.BranchId, course.Title })
            .OrderByDescending(x => x.Certificate.IssuedAt)
            .ToListAsync(cancellationToken);

        var versionIds = rows.Select(r => r.Certificate.RecipeVersionId).OfType<long>().Distinct().ToList();
        var versions = await db.RecipeVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id))
            .Join(db.Recipes, v => v.RecipeId, r => r.Id, (v, r) => new { v.Id, v.VersionNo, r.RecipeCode, r.Name })
            .ToDictionaryAsync(v => v.Id, cancellationToken);

        return
        [
            .. rows.Select(r =>
            {
                var version = r.Certificate.RecipeVersionId is { } id ? versions.GetValueOrDefault(id) : null;
                return new CertificateDto(r.Certificate.Id, r.Certificate.UserId, r.FullName, r.BranchId,
                    r.Certificate.CourseId, r.Title, r.Certificate.RecipeVersionId, version?.RecipeCode, version?.Name,
                    version?.VersionNo, r.Certificate.IssuedAt, r.Certificate.Status, r.Certificate.SupersededBy);
            }),
        ];
    }

    private static QuizAttemptResultDto ToDto(QuizAttempt attempt, int passScore, int retakesLeft,
        EnrollmentState state, long? certificateId) =>
        new(attempt.AttemptNo, attempt.Score, attempt.Passed, passScore, retakesLeft, state,
            [.. attempt.Sheet().PerModule.Select(m => new ModuleScoreDto(m.ModuleType, m.Correct, m.Total))],
            attempt.AttemptedAt, certificateId);
}
