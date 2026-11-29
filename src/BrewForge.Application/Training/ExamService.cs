using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Training;

public sealed record ExamAnswerDto(long QuestionId, string? SelectedOption);

public sealed record ExamEventDto(string Type, DateTimeOffset At, string? Detail, bool Violation);

/// <summary>
/// An exam as the learner's exam browser sees it. <c>Quiz</c> holds the questions in this sitting's
/// order while the exam is open; <c>Result</c> is the hand-in once it has ended. <c>ServerNow</c> lets
/// the browser keep the server's clock rather than its own.
/// </summary>
public sealed record ExamSessionDto(
    long Id,
    long EnrollmentId,
    ExamSessionStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset ServerNow,
    int ViolationCount,
    int MaxViolations,
    IReadOnlyList<ExamAnswerDto> Answers,
    LearnerQuizDto? Quiz,
    QuizAttemptResultDto? Result,
    string? Note,
    IReadOnlyList<ExamEventDto> Events);

public sealed record StartExamRequest(string? ClientInfo);

public sealed record SaveExamAnswersRequest(IReadOnlyList<QuizAnswerRequest>? Answers);

public sealed record ExamEventRequest(string? Type, string? Detail);

/// <summary>One sitting in the supervisor's live room.</summary>
public sealed record LiveExamDto(
    long Id,
    long EnrollmentId,
    long UserId,
    string TraineeName,
    string Username,
    string CourseTitle,
    ExamSessionStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpiresAt,
    int RemainingSeconds,
    int Answered,
    int Total,
    int ViolationCount,
    bool Online,
    ExamEventDto? LastEvent,
    int? Score,
    bool? Passed);

/// <summary>
/// Exam mode for quizzes, in the manner of Safe Exam Browser. The browser enforces full screen and
/// reports what it sees; the server keeps the time, the answers and the count of violations, and hands
/// the exam in when time runs out or the learner breaks the rules too often.
/// </summary>
public sealed class ExamService(
    IBrewForgeDbContext db,
    AssessmentService assessment,
    LearningService learning,
    ICurrentUser currentUser,
    TimeProvider clock)
{
    public async Task<ExamSessionDto> StartAsync(long enrollmentId, StartExamRequest? request,
        CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: true, cancellationToken);
        var now = clock.GetUtcNow();

        var open = await db.ExamSessions
            .SingleOrDefaultAsync(s => s.EnrollmentId == enrollment.Id && s.Status == ExamSessionStatus.Active,
                cancellationToken);
        if (open is not null)
        {
            if (open.IsOverdue(now)) return await FinishAsync(open, ExamSessionStatus.Expired, cancellationToken);

            // Coming back to an open exam is a reload: the time keeps running and it counts.
            if (open.Record("RELOAD", "The exam page was opened again", now))
            {
                return await FinishAsync(open, ExamSessionStatus.Terminated, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
            return await ToDtoAsync(open, cancellationToken);
        }

        var quiz = await assessment.GetQuizAsync(enrollment.Id, cancellationToken);
        if (enrollment.HasPassedQuiz)
        {
            throw DomainException.RuleViolation(ExamSession.Rule, "The quiz of this enrolment is already passed.");
        }

        var session = ExamSession.Start(enrollment.Id, enrollment.UserId, quiz.QuizId,
            [.. quiz.Questions.Select(q => q.Id)], request?.ClientInfo, now);
        db.ExamSessions.Add(session);
        db.Audit(AuditEntities.Enrollment, () => enrollment.Id, "EXAM_START",
            new { session.ExpiresAt, questions = quiz.Questions.Count });
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(session, cancellationToken);
    }

    public async Task<ExamSessionDto> GetAsync(long sessionId, CancellationToken cancellationToken)
    {
        var session = await FindOwnAsync(sessionId, cancellationToken);
        if (session.IsOverdue(clock.GetUtcNow()))
        {
            return await FinishAsync(session, ExamSessionStatus.Expired, cancellationToken);
        }
        return await ToDtoAsync(session, cancellationToken);
    }

    public async Task<ExamSessionDto> SaveAnswersAsync(long sessionId, SaveExamAnswersRequest request,
        CancellationToken cancellationToken)
    {
        var session = await FindOwnAsync(sessionId, cancellationToken);
        var now = clock.GetUtcNow();
        if (session.IsOverdue(now)) return await FinishAsync(session, ExamSessionStatus.Expired, cancellationToken);

        session.SaveAnswers(ToAnswers(request.Answers), now);
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(session, cancellationToken, withQuiz: false);
    }

    public async Task<ExamSessionDto> RecordEventAsync(long sessionId, ExamEventRequest request,
        CancellationToken cancellationToken)
    {
        var session = await FindOwnAsync(sessionId, cancellationToken);
        var now = clock.GetUtcNow();
        if (session.IsOverdue(now)) return await FinishAsync(session, ExamSessionStatus.Expired, cancellationToken);

        if (session.Record(request.Type, request.Detail, now))
        {
            return await FinishAsync(session, ExamSessionStatus.Terminated, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(session, cancellationToken, withQuiz: false);
    }

    public async Task<ExamSessionDto> SubmitAsync(long sessionId, SaveExamAnswersRequest? request,
        CancellationToken cancellationToken)
    {
        var session = await FindOwnAsync(sessionId, cancellationToken);
        var now = clock.GetUtcNow();
        if (session.IsOverdue(now)) return await FinishAsync(session, ExamSessionStatus.Expired, cancellationToken);

        if (request?.Answers is { Count: > 0 } answers) session.SaveAnswers(ToAnswers(answers), now);
        return await FinishAsync(session, ExamSessionStatus.Submitted, cancellationToken);
    }

    /// <summary>Open sittings and those that ended in the last three hours, for the supervisor.</summary>
    public async Task<IReadOnlyList<LiveExamDto>> LiveAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var since = now.AddHours(-3);
        var sessions = await db.ExamSessions.AsNoTracking()
            .Where(s => s.Status == ExamSessionStatus.Active || s.EndedAt >= since)
            .OrderByDescending(s => s.StartedAt)
            .Take(200)
            .ToListAsync(cancellationToken);

        var userIds = sessions.Select(s => s.UserId).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => (u.FullName, u.Username), cancellationToken);
        var enrollmentIds = sessions.Select(s => s.EnrollmentId).Distinct().ToList();
        var courses = await db.Enrollments.AsNoTracking().Where(e => enrollmentIds.Contains(e.Id))
            .Join(db.Courses.AsNoTracking(), e => e.CourseId, c => c.Id, (e, c) => new { e.Id, c.Title })
            .ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken);

        return
        [
            .. sessions
                .OrderByDescending(s => s.IsActive)
                .ThenByDescending(s => s.StartedAt)
                .Select(s =>
                {
                    var last = s.Events().LastOrDefault();
                    var user = users.GetValueOrDefault(s.UserId, ("?", "?"));
                    return new LiveExamDto(
                        s.Id, s.EnrollmentId, s.UserId, user.Item1, user.Item2,
                        courses.GetValueOrDefault(s.EnrollmentId, "?"),
                        s.Status, s.StartedAt, s.ExpiresAt,
                        s.IsActive ? (int)Math.Max(0, (s.ExpiresAt - now).TotalSeconds) : 0,
                        s.Answers().Count(a => a.Value is not null),
                        s.QuestionOrder().Count,
                        s.ViolationCount,
                        s.IsActive && now - s.LastSeenAt < TimeSpan.FromSeconds(30),
                        last is null ? null : ToEventDto(last),
                        s.Score,
                        s.Passed);
                }),
        ];
    }

    /// <summary>Every sitting of an enrolment, with what the exam browser logged.</summary>
    public async Task<IReadOnlyList<ExamSessionDto>> HistoryAsync(long enrollmentId, CancellationToken cancellationToken)
    {
        var enrollment = await learning.FindAsync(enrollmentId, ownerOnly: false, cancellationToken);
        var sessions = await db.ExamSessions.AsNoTracking().Where(s => s.EnrollmentId == enrollment.Id)
            .OrderByDescending(s => s.StartedAt).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        return
        [
            .. sessions.Select(s => new ExamSessionDto(s.Id, s.EnrollmentId, s.Status, s.StartedAt, s.ExpiresAt, now,
                s.ViolationCount, ExamSession.MaxViolations, AnswerList(s), null, null, null,
                [.. s.Events().Select(ToEventDto)])),
        ];
    }

    private async Task<ExamSessionDto> FinishAsync(ExamSession session, ExamSessionStatus how,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var answers = session.Answers();
        QuizAttemptResultDto? result = null;
        string? note = null;
        try
        {
            result = await assessment.AttemptQuizAsync(session.EnrollmentId,
                new QuizAttemptRequest([.. session.QuestionOrder().Select(id =>
                    new QuizAnswerRequest(id, answers.GetValueOrDefault(id)))]),
                cancellationToken, fromExam: true);
        }
        catch (DomainException refused)
        {
            // The hand-in was refused (no attempts left, for one); the sitting still ends.
            note = refused.Message;
        }

        session.End(how, result?.AttemptNo, result?.Score, result?.Passed, now);
        db.Audit(AuditEntities.Enrollment, () => session.EnrollmentId, "EXAM_END", new
        {
            sessionId = session.Id, status = EnumCode<ExamSessionStatus>.ToCode(how), session.ViolationCount,
            result?.Score, result?.Passed, note,
        });
        await db.SaveChangesAsync(cancellationToken);

        var dto = await ToDtoAsync(session, cancellationToken, withQuiz: false);
        return dto with { Result = result, Note = note ?? EndNote(how) };
    }

    private static string? EndNote(ExamSessionStatus how) => how switch
    {
        ExamSessionStatus.Expired => "Hết giờ: bài làm đã lưu được nộp tự động.",
        ExamSessionStatus.Terminated => $"Bài thi bị dừng vì vi phạm quy chế {ExamSession.MaxViolations} lần; bài làm đã lưu được nộp.",
        _ => null,
    };

    private async Task<ExamSession> FindOwnAsync(long sessionId, CancellationToken cancellationToken)
    {
        var session = await db.ExamSessions.SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
                      ?? throw DomainException.NotFound("Exam", sessionId);
        if (session.UserId != currentUser.UserId) throw DomainException.NotFound("Exam", sessionId);
        return session;
    }

    private async Task<ExamSessionDto> ToDtoAsync(ExamSession session, CancellationToken cancellationToken,
        bool withQuiz = true)
    {
        LearnerQuizDto? quiz = null;
        if (withQuiz && session.IsActive)
        {
            var full = await assessment.GetQuizAsync(session.EnrollmentId, cancellationToken);
            var byId = full.Questions.ToDictionary(q => q.Id);
            quiz = full with
            {
                Questions = [.. session.QuestionOrder().Where(byId.ContainsKey).Select(id => byId[id])],
            };
        }

        return new ExamSessionDto(session.Id, session.EnrollmentId, session.Status, session.StartedAt,
            session.ExpiresAt, clock.GetUtcNow(), session.ViolationCount, ExamSession.MaxViolations,
            AnswerList(session), quiz, null, null, [.. session.Events().Select(ToEventDto)]);
    }

    private static IReadOnlyList<ExamAnswerDto> AnswerList(ExamSession session) =>
        [.. session.Answers().Select(a => new ExamAnswerDto(a.Key, a.Value))];

    private static ExamEventDto ToEventDto(ExamEvent e) =>
        new(e.Type, e.At, e.Detail, ExamSession.ViolationTypes.Contains(e.Type));

    private static Dictionary<long, string?> ToAnswers(IReadOnlyList<QuizAnswerRequest>? answers)
    {
        var given = answers ?? [];
        new FieldErrors()
            .Check(given.All(a => a.QuestionId is not null), "answers", "every answer must name a questionId")
            .Check(given.Select(a => a.QuestionId).Distinct().Count() == given.Count, "answers",
                "answers the same question more than once")
            .ThrowIfAny();
        return given.ToDictionary(a => a.QuestionId!.Value, a => a.SelectedOption);
    }
}
