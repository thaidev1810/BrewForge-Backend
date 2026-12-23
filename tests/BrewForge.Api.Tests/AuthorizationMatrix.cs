using BrewForge.Domain.Identity;

namespace BrewForge.Api.Tests;

/// <summary>
/// The authorization matrix: for every endpoint of the API, the roles that
/// may reach it. It is written here independently of the controllers, from
/// the role columns of the API contract, and <see cref="AuthorizationMatrixTests"/>
/// holds the running API to it in both directions - every listed role gets
/// in, every other role gets 403, and an endpoint missing from this table
/// fails the build.
/// </summary>
public static class AuthorizationMatrix
{
    private static readonly RoleName[] Everyone = Enum.GetValues<RoleName>();

    private static readonly RoleName[] Nobody = [];

    private static readonly RoleName[] AdminOnly = [RoleName.Admin];

    private static readonly RoleName[] Specialist = [RoleName.RdSpecialist];

    private static readonly RoleName[] Manager = [RoleName.RdManager];

    private static readonly RoleName[] TrainerOnly = [RoleName.Trainer];

    private static readonly RoleName[] AuditReaders =
        [RoleName.QualityAuditor, RoleName.RdManager, RoleName.Admin, RoleName.BranchManager];

    private static readonly RoleName[] Learners = [RoleName.Trainee, RoleName.Trainer];

    /// <summary>"All head-office roles" in the contract: every role not confined to a branch.</summary>
    private static readonly RoleName[] HeadOffice =
    [
        RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor,
        RoleName.TrainingManager,
    ];

    public sealed record Entry(string Method, string Route, RoleName[] Allowed, bool Anonymous = false)
    {
        public string Key => $"{Method} {Route}";

        /// <summary>The route with every parameter replaced by an id that does not exist.</summary>
        public string Path => "/api/v1" + System.Text.RegularExpressions.Regex.Replace(Route, @"\{[^}]+\}", "999999999");
    }

    public static readonly IReadOnlyList<Entry> Entries =
    [
        // 2. Authentication
        new("POST", "/auth/login", Nobody, Anonymous: true),
        new("POST", "/auth/refresh", Nobody, Anonymous: true),
        new("POST", "/auth/logout", Everyone),
        new("GET", "/auth/me", Everyone),
        new("POST", "/auth/change-password", Everyone),

        // 3. Master data
        new("GET", "/users", AdminOnly),
        new("POST", "/users", AdminOnly),
        new("GET", "/users/{id}", AdminOnly),
        new("PUT", "/users/{id}", AdminOnly),
        new("POST", "/users/{id}/deactivate", AdminOnly),

        // Categories: reads for everyone, writes for the administrator.
        new("GET", "/categories", Everyone),
        new("GET", "/categories/{id}", Everyone),
        new("POST", "/categories", AdminOnly),
        new("PUT", "/categories/{id}", AdminOnly),
        new("POST", "/categories/{id}/deactivate", AdminOnly),

        // Products, question bank, assignments, practical schedule, skills, settings: see
        // CatalogAndTrainingSupportControllers.
        new("GET", "/products", Everyone),
        new("GET", "/products/{id}", Everyone),
        new("POST", "/products", Specialist),
        new("PUT", "/products/{id}", Specialist),
        new("POST", "/products/{id}/deactivate", Specialist),
        new("GET", "/question-bank", TrainerOnly),
        new("GET", "/question-bank/{id}", TrainerOnly),
        new("POST", "/question-bank", TrainerOnly),
        new("PUT", "/question-bank/{id}", TrainerOnly),
        new("DELETE", "/question-bank/{id}", TrainerOnly),
        new("POST", "/question-bank/{id}/add-to-course/{courseId}", TrainerOnly),
        new("GET", "/assignments", [RoleName.Trainer, RoleName.TrainingManager, RoleName.BranchManager]),
        new("POST", "/assignments", [RoleName.Trainer, RoleName.TrainingManager]),
        new("GET", "/practical-schedules", TrainerOnly),
        new("GET", "/enrollments/{id}/practical-schedules", Learners),
        new("POST", "/enrollments/{id}/practical-schedules", TrainerOnly),
        new("PUT", "/practical-schedules/{id}", TrainerOnly),
        new("POST", "/practical-schedules/{id}/cancel", TrainerOnly),
        new("POST", "/practical-schedules/{id}/complete", TrainerOnly),
        new("GET", "/me/skills", Learners),
        new("GET", "/dashboards/employees",
            [RoleName.BranchManager, RoleName.Trainer, RoleName.TrainingManager, RoleName.Admin, RoleName.QualityAuditor]),
        new("GET", "/user-directory",
            [RoleName.Admin, RoleName.Trainer, RoleName.TrainingManager, RoleName.QualityAuditor, RoleName.RdManager, RoleName.BranchManager]),
        new("GET", "/settings", AdminOnly),
        new("PUT", "/settings/{key}", AdminOnly),
        new("POST", "/branch-audits/evidence", [RoleName.QualityAuditor]),
        new("GET", "/branch-audits/evidence/{**key}", AuditReaders),
        new("POST", "/corrective-actions/{id}/assign-retraining", [RoleName.QualityAuditor]),

        // Branch audits and corrective actions: see QualityController.
        new("GET", "/branch-audits", AuditReaders),
        new("GET", "/branch-audits/summary", [RoleName.QualityAuditor, RoleName.RdManager, RoleName.Admin]),
        new("GET", "/branch-audits/{id}", AuditReaders),
        new("POST", "/branch-audits", [RoleName.QualityAuditor]),
        new("GET", "/corrective-actions", AuditReaders),
        new("GET", "/corrective-actions/{id}", AuditReaders),
        new("POST", "/corrective-actions/{id}/start", [RoleName.QualityAuditor, RoleName.BranchManager]),
        new("POST", "/corrective-actions/{id}/close", [RoleName.QualityAuditor]),

        // Reads are wider than the contract's "ADMIN": see BranchesController.
        new("GET", "/branches", Everyone),
        new("POST", "/branches", AdminOnly),
        new("GET", "/branches/{id}", Everyone),
        new("PUT", "/branches/{id}", AdminOnly),
        new("POST", "/branches/{id}/deactivate", AdminOnly),

        new("GET", "/ingredients", HeadOffice),
        new("POST", "/ingredients", AdminOnly),
        new("GET", "/ingredients/{id}", HeadOffice),
        new("PUT", "/ingredients/{id}", AdminOnly),
        new("POST", "/ingredients/{id}/deactivate", AdminOnly),

        new("GET", "/equipment-classes", HeadOffice),
        new("POST", "/equipment-classes", AdminOnly),
        new("GET", "/equipment-classes/{id}", HeadOffice),
        new("PUT", "/equipment-classes/{id}", AdminOnly),
        new("POST", "/equipment-classes/{id}/deactivate", AdminOnly),

        // 4. Recipe authoring and standardization
        new("GET", "/recipes", HeadOffice),
        new("POST", "/recipes", Specialist),
        new("GET", "/recipes/{id}", HeadOffice),
        new("PUT", "/recipes/{id}", Specialist),
        new("POST", "/recipes/{id}/discontinue", [RoleName.RdManager, RoleName.RdSpecialist]),
        new("POST", "/recipes/{id}/activate", [RoleName.RdManager, RoleName.RdSpecialist]),
        new("GET", "/recipes/{id}/versions", HeadOffice),
        new("POST", "/recipes/{id}/versions", Specialist),
        new("GET", "/recipe-versions/{id}", HeadOffice),
        new("PUT", "/recipe-versions/{id}", Specialist),
        new("POST", "/recipe-versions/{id}/generate-draft", Specialist),
        new("POST", "/recipe-versions/{id}/validate", [RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/recipe-versions/{id}/repair", Specialist),
        new("POST", "/recipe-versions/{id}/submit", Specialist),
        new("POST", "/recipe-versions/{id}/review", Manager),
        new("POST", "/recipe-versions/{id}/release", Manager),
        new("POST", "/recipe-versions/{id}/rollback", Manager),
        new("POST", "/recipes/import-existing", Specialist),

        // 5. Course authoring
        new("GET", "/courses", [RoleName.Trainer, RoleName.TrainingManager, RoleName.RdManager, RoleName.QualityAuditor, RoleName.BranchManager]),
        new("POST", "/courses", TrainerOnly),
        new("GET", "/courses/{id}", [RoleName.Trainer, RoleName.TrainingManager]),
        new("GET", "/courses/{id}/modules", [RoleName.Trainer, RoleName.TrainingManager]),
        new("PUT", "/course-modules/{id}", TrainerOnly),
        new("POST", "/course-modules/{id}/regenerate", TrainerOnly),
        new("GET", "/course-modules/{id}/lessons", TrainerOnly),
        new("POST", "/course-modules/{id}/lessons", TrainerOnly),
        new("PUT", "/lessons/{id}", TrainerOnly),
        new("DELETE", "/lessons/{id}", TrainerOnly),
        new("GET", "/courses/{id}/quiz", TrainerOnly),
        new("PUT", "/courses/{id}/quiz", TrainerOnly),
        new("GET", "/courses/{id}/quiz/questions", [RoleName.Trainer, RoleName.TrainingManager]),
        new("POST", "/courses/{id}/quiz/questions", TrainerOnly),
        new("PUT", "/quiz-questions/{id}", TrainerOnly),
        new("DELETE", "/quiz-questions/{id}", TrainerOnly),
        new("PUT", "/courses/{id}/practical-checklist", TrainerOnly),
        new("POST", "/courses/{id}/submit", TrainerOnly),
        new("POST", "/courses/{id}/approve", [RoleName.TrainingManager]),
        new("POST", "/courses/{id}/return", [RoleName.TrainingManager]),
        new("POST", "/courses/{id}/rebuild", TrainerOnly),
        new("POST", "/courses/{id}/archive", [RoleName.TrainingManager, RoleName.Trainer]),
        new("POST", "/courses/{id}/ai-populate", TrainerOnly),

        // 6. Training regulation
        new("GET", "/training-regulations", [RoleName.TrainingManager, RoleName.Admin]),
        new("POST", "/training-regulations", [RoleName.TrainingManager]),
        new("PUT", "/training-regulations/{id}", [RoleName.TrainingManager]),

        // 7. Classes, sessions and attendance
        new("GET", "/training-needs", [RoleName.Trainer, RoleName.TrainingManager]),
        new("GET", "/training-classes", TrainerOnly),
        new("POST", "/training-classes", TrainerOnly),
        new("GET", "/training-classes/{id}", TrainerOnly),
        new("PUT", "/training-classes/{id}", TrainerOnly),
        new("POST", "/training-classes/{id}/sessions", TrainerOnly),
        new("POST", "/training-classes/{id}/open", TrainerOnly),
        new("POST", "/training-classes/{id}/close", TrainerOnly),
        new("PUT", "/training-sessions/{id}", TrainerOnly),
        new("DELETE", "/training-sessions/{id}", TrainerOnly),
        new("GET", "/training-sessions/{id}/attendance", TrainerOnly),
        new("PUT", "/training-sessions/{id}/attendance", TrainerOnly),

        // 8. Learning. "Own" endpoints admit a trainer too: see EnrollmentsController.
        new("GET", "/me/enrollments", Learners),
        new("GET", "/enrollments/{id}", Learners),
        new("GET", "/enrollments/{id}/modules", Learners),
        new("POST", "/enrollments/{id}/modules/{moduleId}/complete", Learners),
        new("GET", "/enrollments/{id}/eligibility", Learners),
        new("POST", "/enrollments/{id}/close", [RoleName.TrainingManager]),
        new("POST", "/enrollments/{id}/reset", [RoleName.TrainingManager]),
        new("GET", "/enrollments/{id}/quiz", Learners),
        new("POST", "/enrollments/{id}/quiz-attempts", Learners),
        new("GET", "/enrollments/{id}/quiz-attempts", Learners),
        new("POST", "/enrollments/{id}/exam-sessions", Learners),
        new("GET", "/enrollments/{id}/exam-sessions",
            [RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager, RoleName.Admin]),
        new("GET", "/exam-sessions/{id}", Learners),
        new("PUT", "/exam-sessions/{id}/answers", Learners),
        new("POST", "/exam-sessions/{id}/events", Learners),
        new("POST", "/exam-sessions/{id}/submit", Learners),
        new("GET", "/exam-sessions/live", [RoleName.Trainer, RoleName.TrainingManager, RoleName.Admin]),
        new("GET", "/trends", [RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/trends/suggestions/{key}/draft", Specialist),
        new("GET", "/system/health", Nobody, Anonymous: true),
        new("POST", "/courses/lessons/media", TrainerOnly),
        new("GET", "/media/lessons/{**key}", Nobody, Anonymous: true),
        new("GET", "/lesson-media", TrainerOnly),
        new("POST", "/lessons/{id}/media", TrainerOnly),
        new("PUT", "/lesson-media/{id}", TrainerOnly),
        new("DELETE", "/lesson-media/{id}", TrainerOnly),
        new("GET", "/system/load", AdminOnly),
        new("POST", "/enrollments/{id}/practical-videos", Learners),
        new("GET", "/enrollments/{id}/practical-videos", Learners),
        new("GET", "/practical-videos/{id}",
            [RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager, RoleName.QualityAuditor]),
        new("POST", "/enrollments/{id}/practical-evaluation", TrainerOnly),
        // The practical after the quiz: hand in, grade, approve (016). Not in the contract.
        new("GET", "/enrollments/{id}/practical", [RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager]),
        new("POST", "/enrollments/{id}/practical-submissions", Learners),
        new("GET", "/practical-submissions", TrainerOnly),
        new("GET", "/practical-reviews", [RoleName.TrainingManager]),
        new("POST", "/practical-evaluations/{id}/approve", [RoleName.TrainingManager]),
        new("POST", "/practical-evaluations/{id}/reject", [RoleName.TrainingManager]),
        new("GET", "/me/certificates", Learners),
        new("GET", "/certificates/{id}", [RoleName.Trainee, RoleName.Trainer, RoleName.QualityAuditor]),

        // Web Push for the caller. Not in the contract.
        new("GET", "/me/notifications", Everyone),
        new("GET", "/me/notifications/count", Everyone),
        new("POST", "/me/notifications/{id}/read", Everyone),
        new("POST", "/me/notifications/read-all", Everyone),
        new("GET", "/me/notifications/stream", Everyone),
        new("GET", "/push/config", Everyone),
        new("GET", "/me/push-subscriptions", Everyone),
        new("POST", "/me/push-subscriptions", Everyone),
        new("DELETE", "/me/push-subscriptions", Everyone),

        // 9. Sales capture
        new("GET", "/sales", [RoleName.BranchManager, RoleName.RdManager, RoleName.QualityAuditor]),
        new("GET", "/sales/drinks", [RoleName.BranchManager]),
        new("POST", "/sales", [RoleName.BranchManager]),
        new("PUT", "/sales/{id}", [RoleName.BranchManager]),
        new("POST", "/sales/import", [RoleName.BranchManager]),
        new("GET", "/sales/import/{jobId}", [RoleName.BranchManager]),
        new("GET", "/sales/aggregate", [RoleName.RdManager, RoleName.TrainingManager]),

        // 10. Pilot and rollout
        new("GET", "/pilots", Manager),
        new("POST", "/pilots", Manager),
        new("GET", "/pilots/{id}", [RoleName.RdManager, RoleName.BranchManager]),
        new("PUT", "/pilots/{id}", Manager),
        new("GET", "/pilots/{id}/readiness", Manager),
        new("POST", "/pilots/{id}/start", Manager),
        new("POST", "/pilots/{id}/cancel", Manager),
        // F-16: the branch manager opens the sale at their own branch (403 elsewhere, checked in the service).
        new("POST", "/pilots/{id}/branches/{branchId}/go-live", [RoleName.RdManager, RoleName.BranchManager]),
        new("GET", "/pilots/{id}/evaluation", Manager),
        new("POST", "/pilots/{id}/decision", Manager),
        new("GET", "/branch-launch-status", [RoleName.RdManager, RoleName.BranchManager]),
        new("POST", "/branch-launch-status/{id}/withdraw", Manager),
        // BR-45 (F-15): the branch manager confirms that their branch is ready.
        new("POST", "/branch-launch-status/{id}/confirm-readiness", [RoleName.BranchManager]),

        // 11. Change propagation
        new("POST", "/impact-analysis", Manager),
        new("GET", "/impact-analysis/{runId}", Manager),
        new("POST", "/impact-analysis/{runId}/commit", Manager),

        // 12. Dashboards and audit
        new("GET", "/dashboards/training-progress",
            [RoleName.Trainer, RoleName.TrainingManager, RoleName.RdManager, RoleName.BranchManager, RoleName.QualityAuditor, RoleName.Admin]),
        new("GET", "/dashboards/branch-performance",
            [RoleName.RdManager, RoleName.BranchManager, RoleName.QualityAuditor]),
        new("GET", "/dashboards/course-effectiveness", [RoleName.TrainingManager, RoleName.RdManager]),
        new("GET", "/audit-log", [RoleName.QualityAuditor, RoleName.RdManager, RoleName.Admin]),
        new("GET", "/audit-log/trace/{entityType}/{entityId}", [RoleName.QualityAuditor, RoleName.RdManager]),
        new("GET", "/reports/compliance", [RoleName.QualityAuditor, RoleName.RdManager]),

        // 13. AI Intelligence & Financial Optimization
        new("GET", "/intelligence/models",
            [RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor, RoleName.TrainingManager, RoleName.BranchManager]),
        new("GET", "/intelligence/model-server",
            [RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor, RoleName.TrainingManager, RoleName.BranchManager]),
        new("POST", "/intelligence/sensory/analyze",
            [RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor]),
        new("GET", "/intelligence/finance/overview", [RoleName.Admin, RoleName.RdManager, RoleName.BranchManager]),
        new("GET", "/intelligence/finance/unit-economics",
            [RoleName.Admin, RoleName.RdManager, RoleName.RdSpecialist, RoleName.BranchManager]),
        new("POST", "/intelligence/finance/optimize", [RoleName.Admin, RoleName.RdManager, RoleName.BranchManager]),
    ];
}
