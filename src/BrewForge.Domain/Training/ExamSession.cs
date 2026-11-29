using System.Text.Json;
using BrewForge.Domain.Common;

namespace BrewForge.Domain.Training;

public enum ExamSessionStatus
{
    /// <summary>The learner is taking the exam.</summary>
    Active,

    /// <summary>The learner handed it in.</summary>
    Submitted,

    /// <summary>Time ran out; what was saved was handed in for the learner.</summary>
    Expired,

    /// <summary>Stopped after too many violations; what was saved was handed in.</summary>
    Terminated,
}

/// <summary>Something the exam browser saw. Only some kinds count as violations.</summary>
public sealed record ExamEvent(string Type, DateTimeOffset At, string? Detail);

/// <summary>
/// A supervised quiz in lockdown mode, like Safe Exam Browser: full screen, no leaving the page, no
/// copying, a deadline kept by the server. Answers are saved as the learner goes, so a reload loses
/// nothing and an exam left open is still handed in at the deadline.
/// </summary>
public sealed class ExamSession
{
    public const string Rule = "EXAM-01";
    public const int MaxViolations = 3;
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(20);

    /// <summary>Event kinds that count against the learner.</summary>
    public static readonly IReadOnlySet<string> ViolationTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "TAB_HIDDEN", "WINDOW_BLUR", "FULLSCREEN_EXIT", "COPY", "PASTE", "CUT", "CONTEXT_MENU", "DEVTOOLS",
        "PRINT_SCREEN", "RELOAD", "MULTIPLE_SCREENS",
    };

    /// <summary>Event kinds that are only logged.</summary>
    public static readonly IReadOnlySet<string> LoggedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "FULLSCREEN_ENTER", "FOCUS", "TAB_VISIBLE", "NETWORK_OFFLINE", "NETWORK_ONLINE",
    };

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    private ExamSession() { }

    public long Id { get; private set; }
    public long EnrollmentId { get; private set; }
    public long UserId { get; private set; }
    public long QuizId { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public ExamSessionStatus Status { get; private set; } = ExamSessionStatus.Active;
    public int ViolationCount { get; private set; }
    public string EventsJson { get; private set; } = "[]";
    public string AnswersJson { get; private set; } = "{}";
    public string QuestionOrderJson { get; private set; } = "[]";
    public int? AttemptNo { get; private set; }
    public int? Score { get; private set; }
    public bool? Passed { get; private set; }
    public string? ClientInfo { get; private set; }

    public static ExamSession Start(long enrollmentId, long userId, long quizId, IReadOnlyList<long> questionIds,
        string? clientInfo, DateTimeOffset now)
    {
        if (questionIds.Count == 0)
        {
            throw DomainException.RuleViolation(Rule, "The quiz has no questions yet.");
        }

        var order = questionIds.OrderBy(_ => Random.Shared.Next()).ToList();
        return new ExamSession
        {
            EnrollmentId = enrollmentId,
            UserId = userId,
            QuizId = quizId,
            StartedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + DurationFor(questionIds.Count),
            QuestionOrderJson = JsonSerializer.Serialize(order, Format),
            ClientInfo = clientInfo is { Length: > 200 } ? clientInfo[..200] : clientInfo,
        };
    }

    /// <summary>90 seconds a question, at least 10 minutes and at most an hour.</summary>
    public static TimeSpan DurationFor(int questions) =>
        TimeSpan.FromSeconds(Math.Clamp(questions * 90, 600, 3600));

    public IReadOnlyList<long> QuestionOrder() =>
        JsonSerializer.Deserialize<List<long>>(QuestionOrderJson, Format) ?? [];

    public IReadOnlyDictionary<long, string?> Answers() =>
        JsonSerializer.Deserialize<Dictionary<long, string?>>(AnswersJson, Format) ?? [];

    public IReadOnlyList<ExamEvent> Events() =>
        JsonSerializer.Deserialize<List<ExamEvent>>(EventsJson, Format) ?? [];

    public bool IsActive => Status == ExamSessionStatus.Active;

    /// <summary>Past the deadline and the grace for a late network.</summary>
    public bool IsOverdue(DateTimeOffset now) => IsActive && now > ExpiresAt + Grace;

    public void SaveAnswers(IReadOnlyDictionary<long, string?> answers, DateTimeOffset now)
    {
        EnsureOpen(now);
        var known = QuestionOrder().ToHashSet();
        var unknown = answers.Keys.Where(id => !known.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            throw DomainException.Validation("An answer names a question that is not in this exam.",
                new ErrorDetail("answers", $"unknown questionId {string.Join(", ", unknown)}"));
        }

        var merged = Answers().ToDictionary(p => p.Key, p => p.Value);
        foreach (var (question, option) in answers) merged[question] = string.IsNullOrWhiteSpace(option) ? null : option.Trim();
        AnswersJson = JsonSerializer.Serialize(merged, Format);
        LastSeenAt = now;
    }

    /// <summary>Logs an event. True when it was the violation that ends the exam.</summary>
    public bool Record(string? type, string? detail, DateTimeOffset now)
    {
        type = type?.Trim().ToUpperInvariant() ?? "";
        new FieldErrors()
            .Check(ViolationTypes.Contains(type) || LoggedTypes.Contains(type) || type == "HEARTBEAT", "type",
                "is not a known exam event")
            .MaxLength("detail", detail, 200)
            .ThrowIfAny();
        EnsureOpen(now);

        LastSeenAt = now;
        if (type == "HEARTBEAT") return false;

        var events = Events().ToList();
        if (events.Count < 200) events.Add(new ExamEvent(type, now, detail));
        EventsJson = JsonSerializer.Serialize(events, Format);

        if (!ViolationTypes.Contains(type)) return false;
        ViolationCount++;
        return ViolationCount >= MaxViolations;
    }

    /// <summary>Records how the exam ended and what the hand-in scored.</summary>
    public void End(ExamSessionStatus how, int? attemptNo, int? score, bool? passed, DateTimeOffset now)
    {
        if (!IsActive)
        {
            throw DomainException.RuleViolation(Rule, $"This exam is already {EnumCode<ExamSessionStatus>.ToCode(Status)}.");
        }
        Status = how;
        EndedAt = now;
        AttemptNo = attemptNo;
        Score = score;
        Passed = passed;
    }

    /// <summary>The learner can only act on an exam that is open and not overdue.</summary>
    public void EnsureOpen(DateTimeOffset now)
    {
        if (!IsActive)
        {
            throw DomainException.RuleViolation(Rule, $"This exam is already {EnumCode<ExamSessionStatus>.ToCode(Status)}.");
        }
        if (IsOverdue(now))
        {
            throw DomainException.RuleViolation(Rule, "Time is up for this exam.");
        }
    }
}
