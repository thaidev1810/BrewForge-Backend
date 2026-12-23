using System.Text.Json.Nodes;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Notifications;

namespace BrewForge.Application.Notifications;

/// <summary>
/// What each notification the system sends is about, and which screen of the
/// web app opens it (UI/UX Playbook §5). The subjects are the fixed strings
/// the services pass to <c>Notify</c>; a subject not listed here falls back to
/// a keyword match, then to <see cref="NotificationCategory.Info"/>.
/// </summary>
public static class NotificationCatalog
{
    private static readonly Dictionary<string, (NotificationCategory Category, NotificationSeverity Severity)> Subjects =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Course assigned"] = (NotificationCategory.Course, NotificationSeverity.Info),
            ["Course reset"] = (NotificationCategory.Course, NotificationSeverity.Warning),
            ["Course out of date"] = (NotificationCategory.Course, NotificationSeverity.Warning),
            ["Enrolment locked"] = (NotificationCategory.Course, NotificationSeverity.Danger),
            ["Practical scheduled"] = (NotificationCategory.Schedule, NotificationSeverity.Info),
            ["Practical rescheduled"] = (NotificationCategory.Schedule, NotificationSeverity.Warning),
            ["Certificate issued"] = (NotificationCategory.Certificate, NotificationSeverity.Success),
            ["Quiz passed"] = (NotificationCategory.Course, NotificationSeverity.Success),
            ["Practical submitted"] = (NotificationCategory.Schedule, NotificationSeverity.Info),
            ["Practical passed"] = (NotificationCategory.Course, NotificationSeverity.Success),
            ["Practical not passed"] = (NotificationCategory.Course, NotificationSeverity.Warning),
            ["Practical awaiting approval"] = (NotificationCategory.Approval, NotificationSeverity.Warning),
            ["Practical approved"] = (NotificationCategory.Schedule, NotificationSeverity.Success),
            ["Practical not approved"] = (NotificationCategory.Course, NotificationSeverity.Danger),
            ["Graded practical not approved"] = (NotificationCategory.Schedule, NotificationSeverity.Danger),
            ["Re-training required"] = (NotificationCategory.Retraining, NotificationSeverity.Warning),
            ["Retraining required"] = (NotificationCategory.Retraining, NotificationSeverity.Warning),
            ["Audit failed"] = (NotificationCategory.Readiness, NotificationSeverity.Danger),
            ["New feedback on a recipe"] = (NotificationCategory.Recipe, NotificationSeverity.Info),
            ["Feedback accepted"] = (NotificationCategory.Recipe, NotificationSeverity.Success),
            ["Feedback not taken up"] = (NotificationCategory.Recipe, NotificationSeverity.Info),
            ["Feedback taken into the recipe"] = (NotificationCategory.Recipe, NotificationSeverity.Success),
            ["Branch ready to sell"] = (NotificationCategory.Launch, NotificationSeverity.Success),
            ["Sale suspended"] = (NotificationCategory.Launch, NotificationSeverity.Danger),
            ["Sale resumed"] = (NotificationCategory.Launch, NotificationSeverity.Success),
            ["Drink withdrawn"] = (NotificationCategory.Launch, NotificationSeverity.Warning),
            ["Pilot started"] = (NotificationCategory.Launch, NotificationSeverity.Info),
            ["Pilot ended"] = (NotificationCategory.Launch, NotificationSeverity.Warning),
            ["Cần lập lịch workshop"] = (NotificationCategory.Approval, NotificationSeverity.Warning),
            ["Workshop đã hủy; cần xếp buổi bù"] = (NotificationCategory.Workshop, NotificationSeverity.Danger),
            ["Workshop đổi lịch; cần giảng viên xác nhận lại"] = (NotificationCategory.Workshop, NotificationSeverity.Warning),
            ["Workshop đã xác nhận lịch"] = (NotificationCategory.Workshop, NotificationSeverity.Success),
        };

    /// <summary>Context keys, most specific first, that name the record a notification points at.</summary>
    private static readonly (string Key, string Type)[] Targets =
    [
        ("practicalEvaluationId", "PracticalEvaluation"),
        ("practicalSubmissionId", "PracticalSubmission"),
        ("workshopSessionId", "WorkshopSession"),
        ("workshopCourseId", "Course"),
        ("certificateId", "Certificate"),
        ("enrollmentId", "Enrollment"),
        ("branchAuditId", "BranchAudit"),
        ("pilotId", "PilotProgram"),
        ("feedbackId", "RecipeFeedback"),
        ("courseId", "Course"),
        ("recipeId", "Recipe"),
        ("branchId", "Branch"),
    ];

    public static (NotificationCategory Category, NotificationSeverity Severity) Classify(string subject)
    {
        if (Subjects.TryGetValue(subject.Trim(), out var known)) return known;
        var s = subject.ToLowerInvariant();
        if (s.Contains("workshop")) return (NotificationCategory.Workshop, NotificationSeverity.Info);
        if (s.Contains("certif")) return (NotificationCategory.Certificate, NotificationSeverity.Info);
        if (s.Contains("practical") || s.Contains("schedule") || s.Contains("lịch")) return (NotificationCategory.Schedule, NotificationSeverity.Info);
        if (s.Contains("pilot") || s.Contains("launch") || s.Contains("sale")) return (NotificationCategory.Launch, NotificationSeverity.Info);
        if (s.Contains("recipe") || s.Contains("feedback")) return (NotificationCategory.Recipe, NotificationSeverity.Info);
        if (s.Contains("approv") || s.Contains("review") || s.Contains("duyệt")) return (NotificationCategory.Approval, NotificationSeverity.Info);
        if (s.Contains("course") || s.Contains("khóa")) return (NotificationCategory.Course, NotificationSeverity.Info);
        return (NotificationCategory.Info, NotificationSeverity.Info);
    }

    public static (string? Type, long? Id) TargetOf(JsonObject? context)
    {
        if (context is null) return (null, null);
        foreach (var (key, type) in Targets)
        {
            if (context.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<long>(out var id))
            {
                return (type, id);
            }
        }
        return (null, null);
    }

    private static readonly Dictionary<RoleName, string> Prefixes = new()
    {
        [RoleName.Admin] = "/admin",
        [RoleName.RdSpecialist] = "/rd-specialist",
        [RoleName.RdManager] = "/rd-manager",
        [RoleName.Trainer] = "/trainer",
        [RoleName.Trainee] = "/trainee",
        [RoleName.QualityAuditor] = "/quality-auditor",
        [RoleName.BranchManager] = "/branch-manager",
        [RoleName.TrainingManager] = "/training-manager",
    };

    /// <summary>
    /// The page of the web app that a notification opens for a reader in this
    /// role, or null when the role has no page for it. Paths follow the
    /// frontend's router (src/constants/roles.ts).
    /// </summary>
    public static string? DeepLink(RoleName? role, NotificationCategory category, string? targetType, long? targetId)
    {
        if (role is null || !Prefixes.TryGetValue(role.Value, out var prefix)) return null;
        var page = (role.Value, category) switch
        {
            (RoleName.Trainee, NotificationCategory.Certificate or NotificationCategory.Retraining) => "certificates",
            (RoleName.Trainee, NotificationCategory.Workshop) => "workshops",
            (RoleName.Trainee, NotificationCategory.Recipe) => "feedback",
            (RoleName.Trainee, _) => "learning",
            (RoleName.Trainer, _) when targetType == "PracticalSubmission" => "assessments",
            (RoleName.Trainer, NotificationCategory.Workshop or NotificationCategory.Approval) => "workshops",
            (RoleName.Trainer, NotificationCategory.Schedule) => "assessments",
            (RoleName.Trainer, NotificationCategory.Recipe) => "feedback",
            (RoleName.Trainer, NotificationCategory.Certificate or NotificationCategory.Retraining) => "my-learning",
            (RoleName.Trainer, _) => "courses",
            (RoleName.TrainingManager, _) when targetType == "PracticalEvaluation" => "certifications",
            (RoleName.TrainingManager, NotificationCategory.Workshop or NotificationCategory.Approval) => "workshops",
            (RoleName.TrainingManager, NotificationCategory.Course) => "enrollments",
            (RoleName.TrainingManager, _) => "courses",
            (RoleName.BranchManager, NotificationCategory.Launch) => "launches",
            (RoleName.BranchManager, NotificationCategory.Workshop) => "workshops",
            (RoleName.BranchManager, NotificationCategory.Recipe) => "feedback",
            (RoleName.BranchManager, NotificationCategory.Readiness) => "quality",
            (RoleName.BranchManager, _) => "readiness",
            (RoleName.QualityAuditor, NotificationCategory.Readiness) => "corrective-actions",
            (RoleName.QualityAuditor, _) => "audits",
            (RoleName.RdSpecialist, NotificationCategory.Recipe) => targetType == "Recipe" ? "recipes" : "feedback",
            (RoleName.RdSpecialist, _) => "recipes",
            (RoleName.RdManager, NotificationCategory.Launch) => "pilots",
            (RoleName.RdManager, NotificationCategory.Recipe) => "feedback",
            (RoleName.RdManager, _) => "recipes",
            _ => "",   // the role's dashboard is its prefix
        };
        var link = page.Length == 0 ? prefix : $"{prefix}/{page}";
        return targetType is not null && targetId is not null ? $"{link}?{char.ToLowerInvariant(targetType[0])}{targetType[1..]}={targetId}" : link;
    }
}
