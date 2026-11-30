namespace BrewForge.Domain.Training;

/// <summary>A version-scoped approval, never a global expert or teaching role.</summary>
public sealed class TrainerQualificationRound
{
    public long Id { get; set; }
    public long CourseId { get; set; }
    public long RecipeVersionId { get; set; }
    public string Name { get; set; } = "";
    public string State { get; set; } = "PENDING_APPROVAL";
    public string PerformanceChecklistJson { get; set; } = "[]";
    public string TeachingChecklistJson { get; set; } = "[]";
    public long CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public long? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovalReason { get; set; }
}

public sealed class TrainerQualificationCandidate
{
    public long Id { get; set; }
    public long RoundId { get; set; }
    public long UserId { get; set; }
    public long EnrollmentId { get; set; }
    public DateTimeOffset CycleStartedAt { get; set; }
}

/// <summary>Revocation retains the original approval and its full scope.</summary>
public sealed class TrainerExpertAssignment
{
    public long Id { get; set; }
    public long RoundId { get; set; }
    public long ExpertId { get; set; }
    public string Scope { get; set; } = "BOTH";
    public string Rationale { get; set; } = "";
    public long ApprovedBy { get; set; }
    public DateTimeOffset ApprovedAt { get; set; }
    public long? RevokedBy { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
}

public sealed class TrainerQualificationSession
{
    public long Id { get; set; }
    public long RoundId { get; set; }
    public long ExpertAssignmentId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Location { get; set; } = "";
    public long CreatedBy { get; set; }
}

public sealed class TrainerQualificationAttendance
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public long CandidateId { get; set; }
    public bool Present { get; set; }
    public string Note { get; set; } = "";
    public long MarkedBy { get; set; }
    public DateTimeOffset MarkedAt { get; set; }
}

/// <summary>Append-only, independent performance and teaching attempts.</summary>
public sealed class TrainerQualificationEvaluation
{
    public long Id { get; set; }
    public long CandidateId { get; set; }
    public long ExpertAssignmentId { get; set; }
    public string Part { get; set; } = "";
    public long PracticalVideoId { get; set; }
    public string MarksJson { get; set; } = "[]";
    public string Comment { get; set; } = "";
    public bool Passed { get; set; }
    public long EvaluatedBy { get; set; }
    public DateTimeOffset EvaluatedAt { get; set; }
    public string SubmissionKey { get; set; } = "";
    public long? PracticalEvaluationId { get; set; }
}

public sealed class TrainerQualificationRecording
{
    public long Id { get; set; }
    public long CandidateId { get; set; }
    public long ExpertAssignmentId { get; set; }
    public long PracticalVideoId { get; set; }
}
