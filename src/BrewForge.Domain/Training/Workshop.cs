namespace BrewForge.Domain.Training;

public sealed class WorkshopRequirement
{
    public long Id { get; set; }
    public long CourseId { get; set; }
    public long? RecipeVersionId { get; set; }
    public string Name { get; set; } = "";
    public string Skill { get; set; } = "";
    public int DurationMinutes { get; set; }
    public bool Mandatory { get; set; }
    public string PassCriteria { get; set; } = "";
    public string CriticalSkillsJson { get; set; } = "";
    public string PreparationModuleIdsJson { get; set; } = "[]";
}

public sealed class WorkshopEnrollmentRequirement
{
    public long Id { get; set; }
    public long EnrollmentId { get; set; }
    public long RequirementId { get; set; }
}

public sealed class WorkshopSession
{
    public long Id { get; set; }
    public long RequirementId { get; set; }
    public long CourseId { get; set; }
    public long? RecipeVersionId { get; set; }
    public long BranchId { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public string TimeZone { get; set; } = "";
    public string Room { get; set; } = "";
    public string Address { get; set; } = "";
    public int Capacity { get; set; }
    public long? TrainerId { get; set; }
    public string State { get; set; } = "";
    public string? EquipmentClass { get; set; }
    public long? AssetId { get; set; }
    public string Reason { get; set; } = "";
    public long CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WorkshopParticipant
{
    public DateTimeOffset CycleStartedAt { get; set; }
    public long Id { get; set; }
    public long SessionId { get; set; }
    public long EnrollmentId { get; set; }
    public string? Attendance { get; set; }
    public string? SkillsJson { get; set; }
    public string? Reason { get; set; }
    public long? ConfirmedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class WorkshopTeachingScope
{
    public long Id { get; set; }
    public long TrainerId { get; set; }
    public long BranchId { get; set; }
    public long ConfirmedBy { get; set; }
}

public sealed class WorkshopUsage
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public long IngredientId { get; set; }
    public decimal Quantity { get; set; }
}

