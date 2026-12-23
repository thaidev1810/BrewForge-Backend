using System.Text.Json;

namespace BrewForge.Domain.Training;

/// <summary>The <c>practical_submission.status</c> values.</summary>
public enum PracticalSubmissionStatus
{
    /// <summary>Handed in by the trainee, waiting for a trainer to grade it.</summary>
    Submitted,

    /// <summary>A trainer graded it: the evaluation that names it holds the verdict.</summary>
    Graded,
}

/// <summary>
/// What the Training Manager decided on a passed practical. Only a passed
/// evaluation is reviewed; a failed one has nothing to approve and carries no
/// status. The certificate is issued only after APPROVED.
/// </summary>
public enum PracticalReviewStatus
{
    Pending,
    Approved,
    Rejected,
}

/// <summary>
/// Where an enrolment stands on the way to its certificate. Derived from the
/// enrolment, never stored.
/// </summary>
public enum CertificationStage
{
    /// <summary>Modules or attendance are still open.</summary>
    Learning,

    /// <summary>Eligible: the quiz is next.</summary>
    Quiz,

    /// <summary>Quiz passed: the trainee hands in the practical (again, after a failed grading or a rejection).</summary>
    Practical,

    /// <summary>Practical handed in: a trainer grades it.</summary>
    Grading,

    /// <summary>Graded as passed: the Training Manager approves or rejects it.</summary>
    Review,

    /// <summary>Approved and certified.</summary>
    Certified,

    Locked,
    Closed,
}

/// <summary>
/// The trainee's own assessment of one item of the practical checklist: they
/// say they did it, with an optional note. It is the trainee's claim, which a
/// trainer then grades; it never passes anything by itself (BR-14).
/// </summary>
public sealed record SelfAssessmentItem(long? RecipeStepId, long? LessonId, bool Done, string? Note)
{
    public long ItemId() => RecipeStepId ?? LessonId ?? 0;
}

/// <summary>
/// The practical as the trainee hands it in after passing the quiz: a
/// self-assessment against the checklist, a recording of themselves doing
/// it, or both. A trainer grades it into a <see cref="PracticalEvaluation"/>;
/// the Training Manager then approves the passed evaluation before the
/// certificate is issued.
/// </summary>
public sealed class PracticalSubmission
{
    public const string Rule = "PRACTICAL_SUBMISSION";

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    private PracticalSubmission() { }

    internal PracticalSubmission(long submittedBy, IReadOnlyList<SelfAssessmentItem> selfAssessment, string? note,
        PracticalVideo? video, DateTimeOffset submittedAt)
    {
        SubmittedBy = submittedBy;
        SelfAssessmentJson = selfAssessment.Count == 0 ? null : JsonSerializer.Serialize(selfAssessment, Format);
        Note = note;
        Video = video;
        SubmittedAt = submittedAt;
    }

    public long Id { get; private set; }
    public long EnrollmentId { get; private set; }

    /// <summary>The trainee. Kept for the record even though it is always the owner of the enrolment.</summary>
    public long SubmittedBy { get; private set; }
    public string? SelfAssessmentJson { get; private set; }
    public string? Note { get; private set; }
    public long? PracticalVideoId { get; private set; }
    public PracticalVideo? Video { get; private set; }
    public PracticalSubmissionStatus Status { get; private set; } = PracticalSubmissionStatus.Submitted;
    public DateTimeOffset SubmittedAt { get; private set; }
    public DateTimeOffset? GradedAt { get; private set; }

    public bool IsOpen => Status == PracticalSubmissionStatus.Submitted;

    public IReadOnlyList<SelfAssessmentItem> SelfAssessment() =>
        SelfAssessmentJson is null ? [] : JsonSerializer.Deserialize<List<SelfAssessmentItem>>(SelfAssessmentJson, Format) ?? [];

    internal void MarkGraded(DateTimeOffset now)
    {
        Status = PracticalSubmissionStatus.Graded;
        GradedAt = now;
    }
}
