using BrewForge.Application.Courses;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Training;

namespace BrewForge.Application.Training;

// ---------------------------------------------------------------- regulation

public sealed record TrainingRegulationDto(long Id, CourseType CourseType, RoleName? MandatoryForRole,
    CourseType? PrerequisiteType, int DueDays, int MaxRetakes, int MinAttendancePct, DateOnly EffectiveFrom)
{
    public static TrainingRegulationDto From(TrainingRegulation regulation) =>
        new(regulation.Id, regulation.CourseType, regulation.MandatoryForRole, regulation.PrerequisiteType,
            regulation.DueDays, regulation.MaxRetakes, regulation.MinAttendancePct, regulation.EffectiveFrom);
}

public sealed record TrainingRegulationRequest(CourseType? CourseType, RoleName? MandatoryForRole,
    CourseType? PrerequisiteType, int? DueDays, int? MaxRetakes, int? MinAttendancePct, DateOnly? EffectiveFrom);

/// <summary>Someone who must be trained, and why.</summary>
public sealed record TrainingNeedDto(long UserId, string Username, string FullName, long? BranchId, long CourseId,
    string CourseTitle, CourseType CourseType, string Reason, long? RegulationId, int DueDays,
    CourseType? PrerequisiteType, EnrollmentState? EnrollmentState);

// ---------------------------------------------------------------- classes and sessions

public sealed record TrainingSessionDto(long Id, long TrainingClassId, int SessionNo, DateOnly ScheduledDate,
    TimeOnly StartTime, int DurationMinutes, string? Location, long TrainerId, IReadOnlyList<long> ModuleIds)
{
    public static TrainingSessionDto From(TrainingSession session) =>
        new(session.Id, session.TrainingClassId, session.SessionNo, session.ScheduledDate, session.StartTime,
            session.DurationMinutes, session.Location, session.TrainerId,
            [.. session.Modules.Select(module => module.CourseModuleId).Order()]);
}

public sealed record TrainingClassDto(long Id, long CourseId, long BranchId, string Name, DateOnly StartDate,
    DateOnly EndDate, long OpenedBy, ClassState State, int EnrolledCount, IReadOnlyList<TrainingSessionDto> Sessions);

public sealed record TrainingClassRequest(long? CourseId, long? BranchId, string? Name, DateOnly? StartDate,
    DateOnly? EndDate);

public sealed record SessionRequest(int? SessionNo, DateOnly? ScheduledDate, TimeOnly? StartTime,
    int? DurationMinutes, string? Location, long? TrainerId, IReadOnlyList<long>? ModuleIds);

/// <summary>
/// <c>TraineeIds</c> is optional: without it the class takes every active
/// trainee of its branch.
/// </summary>
public sealed record OpenClassRequest(IReadOnlyList<long>? TraineeIds);

/// <summary>Why a class is cancelled, told to its learners. Optional.</summary>
public sealed record CancelClassRequest(string? Reason);

public sealed record OpenClassResultDto(TrainingClassDto Class, IReadOnlyList<long> EnrollmentIds,
    IReadOnlyList<long> SkippedUserIds);

// ---------------------------------------------------------------- attendance

public sealed record AttendanceEntryDto(long EnrollmentId, long UserId, string FullName, AttendanceStatus? Status,
    string? Note, DateTimeOffset? RecordedAt, bool AttendanceStillReachable);

public sealed record AttendanceSheetDto(long SessionId, long TrainingClassId, ClassState ClassState,
    IReadOnlyList<AttendanceEntryDto> Entries);

public sealed record AttendanceRequest(IReadOnlyList<AttendanceEntryRequest>? Entries);

public sealed record AttendanceEntryRequest(long? EnrollmentId, AttendanceStatus? Status, string? Note);

// ---------------------------------------------------------------- learning

public sealed record TrainingPolicyDto(DateOnly AssignedOn, string TimeZone, long? RegulationId,
    int DueDays, int MaxRetakes, int MinAttendancePct, DateTimeOffset? DueExclusiveAt, string Provenance,
    string ReconciliationStatus, int EffectiveMaxRetakes, int EffectiveMinAttendancePct,
    TrainingPolicyTransitionDto? TransitionException)
{
    public static TrainingPolicyDto From(Enrollment e) => new(e.PolicyAssignedOn, e.PolicyTimeZone,
        e.PolicyRegulationId, e.PolicyDueDays, e.PolicyMaxRetakes, e.PolicyMinAttendancePct, e.DueExclusiveAt,
        e.PolicyProvenance, e.PolicyReconciliationStatus, e.PolicyMaxRetakes, e.PolicyMinAttendancePct,
        e.PolicyReconciliationStatus == "TRANSITION_EXCEPTION" ? new TrainingPolicyTransitionDto(
            e.TransitionCycleStartedAt!.Value, e.TransitionReconstructedDueDays!.Value, e.TransitionReconstructedMaxRetakes!.Value,
            e.TransitionReconstructedMinAttendancePct!.Value, e.TransitionReason!, e.TransitionSourceAuditIds!,
            e.TransitionApprovedBy!.Value, e.TransitionApprovedAt!.Value) : null);
}

public sealed record TrainingPolicyTransitionDto(DateTimeOffset CycleStartedAt, int ReconstructedDueDays, int ReconstructedMaxRetakes,
    int ReconstructedMinAttendancePct, string Reason, IReadOnlyList<long> SourceAuditIds,
    long ApprovedBy, DateTimeOffset ApprovedAt);

public sealed record EnrollmentDto(long Id, long CourseId, string CourseTitle, CourseType CourseType,
    long? RecipeVersionId, long? TrainingClassId, long UserId, DateOnly? DueDate, int ProgressPercent,
    EnrollmentState State, DateTimeOffset EnrolledAt, DateTimeOffset? CompletedAt, bool Overdue, TrainingPolicyDto Policy);

/// <summary>A module as the trainee sees it: the rendered lessons, and whether it is done.</summary>
/// <summary>A module as the learner sees it: its lessons, which of them are read, and whether it is complete.</summary>
public sealed record EnrollmentModuleDto(CourseModuleDto Module, bool Completed, DateTimeOffset? CompletedAt,
    int LessonsRead = 0, int LessonsTotal = 0, IReadOnlyList<long>? ReadLessonIds = null);

/// <summary>The answer to marking a lesson read: the enrolment, and whether that finished its module.</summary>
public sealed record LessonCompletionDto(EnrollmentDto Enrollment, long CourseModuleId, bool ModuleCompleted);

public sealed record MissingModuleDto(long CourseModuleId, ModuleType ModuleType);

/// <summary>The answer of the eligibility checker (BR-32).</summary>
public sealed record EligibilityDto(bool Eligible, IReadOnlyList<MissingModuleDto> MissingModules, int AttendancePct,
    int MinAttendancePct, bool AttendanceStillReachable, int RetakesLeft, long? RegulationId, EnrollmentState State);
