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

    /// <summary>Who may READ an enrolment: the learner and their trainer, plus the managers who act on it —
    /// the training manager (reset/close) and the branch manager (own-branch staff, confined by the filter).</summary>
    private static readonly RoleName[] EnrollmentReaders =
        [RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager, RoleName.BranchManager];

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
        new("PUT", "/auth/me", Everyone),
        new("GET", "/roles", Everyone),
        new("GET", "/system/info", Nobody, Anonymous: true),
        new("POST", "/auth/change-password", Everyone),

        // 3. Master data
        new("GET", "/users", AdminOnly),
        new("GET", "/users/lookup",
            [RoleName.Admin, RoleName.Trainer, RoleName.TrainingManager, RoleName.QualityAuditor, RoleName.BranchManager]),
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
        new("GET", "/enrollments/{id}/requests", Learners),
        new("POST", "/enrollments/{id}/requests", Learners),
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
        new("GET", "/corrective-actions/{id}/retraining-options", [RoleName.QualityAuditor]),
        new("GET", "/branch-audits/evidence/{key}", AuditReaders),
        new("POST", "/corrective-actions/{id}/assign-retraining", [RoleName.QualityAuditor]),
        new("POST", "/corrective-actions/{id}/obligations/{employeeId}/exempt", [RoleName.QualityAuditor]),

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
        new("GET", "/recipe-versions/{id}/diff", HeadOffice),
        new("PUT", "/recipe-versions/{id}/variants", Specialist),
        new("GET", "/recipe-versions/{id}/variants/{code}", HeadOffice),
        new("POST", "/recipe-versions/{id}/extract-document", Specialist),
        new("GET", "/recipe-versions/{id}/extraction", HeadOffice),
        new("PUT", "/recipe-versions/{id}", Specialist),
        new("POST", "/recipe-versions/{id}/generate-draft", Specialist),
        new("POST", "/recipe-versions/{id}/validate", [RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/recipe-versions/{id}/repair", Specialist),
        new("POST", "/recipe-versions/{id}/submit", Specialist),
        new("POST", "/recipe-versions/{id}/review", Manager),
        new("GET", "/recipe-versions/{id}/reviews", [RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/recipe-versions/{id}/release", Manager),
        new("POST", "/recipe-versions/{id}/rollback", Manager),
        new("POST", "/recipes/import-existing", Specialist),

        // Feedback on a recipe from the counter. Not in the contract.
        new("POST", "/recipes/{id}/feedback", [RoleName.Trainee, RoleName.Trainer, RoleName.BranchManager]),
        new("GET", "/recipes/{id}/feedback-summary", HeadOffice),
        new("GET", "/recipe-feedback", Everyone),
        new("GET", "/recipe-feedback/choices", [RoleName.Trainee, RoleName.Trainer, RoleName.BranchManager]),
        new("GET", "/recipe-feedback/{id}", Everyone),
        new("POST", "/recipe-feedback/{id}/accept", [RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/recipe-feedback/{id}/reject", [RoleName.RdSpecialist, RoleName.RdManager]),
        new("POST", "/recipe-feedback/{id}/address", [RoleName.RdSpecialist, RoleName.RdManager]),


        // 5. Course authoring
        new("GET", "/courses", [RoleName.Trainer, RoleName.TrainingManager, RoleName.RdManager, RoleName.QualityAuditor, RoleName.BranchManager]),
        new("POST", "/courses", TrainerOnly),
        new("GET", "/courses/{id}", [RoleName.Trainer, RoleName.TrainingManager, RoleName.RdManager]),
        new("GET", "/courses/{id}/modules", [RoleName.Trainer, RoleName.TrainingManager, RoleName.RdManager]),
        new("GET", "/courses/{id}/return-history", [RoleName.Trainer, RoleName.RdManager]),
        new("GET", "/courses/{id}/eligible-trainers", [RoleName.Trainer, RoleName.TrainingManager]),
        new("PUT", "/course-modules/{id}", TrainerOnly),
        new("POST", "/course-modules/{id}/regenerate", TrainerOnly),
        new("GET", "/course-modules/{id}/lessons", TrainerOnly),
        new("POST", "/course-modules/{id}/lessons", TrainerOnly),
        new("PUT", "/lessons/{id}", TrainerOnly),
        new("DELETE", "/lessons/{id}", TrainerOnly),
        new("POST", "/lessons/{id}/media", TrainerOnly),
        new("GET", "/lesson-media/{id}", Everyone),
        new("DELETE", "/lesson-media/{id}", TrainerOnly),
        new("GET", "/courses/{id}/quiz", TrainerOnly),
        new("PUT", "/courses/{id}/quiz", TrainerOnly),
        new("GET", "/courses/{id}/quiz/questions", [RoleName.Trainer, RoleName.TrainingManager]),
        new("POST", "/courses/{id}/quiz/questions", TrainerOnly),
        new("PUT", "/quiz-questions/{id}", TrainerOnly),
        new("DELETE", "/quiz-questions/{id}", TrainerOnly),
        new("PUT", "/courses/{id}/practical-checklist", TrainerOnly),
        new("POST", "/courses/{id}/submit", TrainerOnly),
        new("POST", "/courses/{id}/approve", [RoleName.RdManager]),
        new("POST", "/courses/{id}/return", [RoleName.RdManager]),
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
        new("POST", "/training-classes/{id}/cancel", TrainerOnly),
        new("PUT", "/training-sessions/{id}", TrainerOnly),
        new("DELETE", "/training-sessions/{id}", TrainerOnly),
        new("GET", "/training-sessions/{id}/attendance", TrainerOnly),
        new("PUT", "/training-sessions/{id}/attendance", TrainerOnly),

        // 8. Learning. "Own" endpoints admit a trainer too: see EnrollmentsController.
        new("GET", "/me/enrollments", Learners),
        new("GET", "/enrollments/{id}", EnrollmentReaders),
        new("GET", "/enrollments/{id}/modules", EnrollmentReaders),
        new("POST", "/enrollments/{id}/modules/{moduleId}/complete", Learners),
        new("POST", "/enrollments/{id}/lessons/{lessonId}/complete", Learners),
        new("GET", "/enrollments/{id}/eligibility", EnrollmentReaders),
        new("POST", "/enrollments/{id}/close", [RoleName.TrainingManager]),
        new("POST", "/enrollments/{id}/reset", [RoleName.TrainingManager]),
        new("POST", "/enrollments/{id}/policy-reconciliation/preview", [RoleName.TrainingManager]),
        new("POST", "/enrollments/{id}/policy-reconciliation/approve", [RoleName.TrainingManager]),
        new("GET", "/enrollments/{id}/policy-reconciliation/history", [RoleName.TrainingManager]),
        new("GET", "/enrollments/{id}/quiz", Learners),
        new("POST", "/enrollments/{id}/quiz-attempts", Learners),
        new("GET", "/enrollments/{id}/quiz-attempts", EnrollmentReaders),
        new("POST", "/enrollments/{id}/practical-videos", TrainerOnly),
        new("GET", "/enrollments/{id}/practical-videos", Learners),
        new("GET", "/practical-videos/{id}",
            [RoleName.Trainee, RoleName.Trainer, RoleName.TrainingManager, RoleName.QualityAuditor]),
        new("POST", "/enrollments/{id}/practical-evaluation", TrainerOnly),
        new("GET", "/me/certificates", Learners),
        new("GET", "/certificates/{id}", [RoleName.Trainee, RoleName.Trainer, RoleName.QualityAuditor]),

        // The learning path. Not in the contract.
        new("GET", "/me/learning-path", Learners),
        new("GET", "/learning-paths/{userId}", [RoleName.Trainer, RoleName.TrainingManager]),
        new("POST", "/learning-paths/{userId}/assign", [RoleName.Trainer, RoleName.TrainingManager]),

        // Web Push for the caller. Not in the contract.
        new("GET", "/me/notifications", Everyone),
        new("GET", "/me/notifications/unread-count", Everyone),
        new("POST", "/me/notifications/{id}/read", Everyone),
        new("POST", "/me/notifications/read-all", Everyone),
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

        // Periodic stock and ingredient loss control. Not in the contract.
        new("POST", "/stock/receipts", [RoleName.BranchManager]),
        new("POST", "/stock/counts", [RoleName.BranchManager]),
        new("GET", "/stock/loss-report", [RoleName.BranchManager, RoleName.RdManager, RoleName.Admin]),

        new("POST", "/branch-inventory/lots/{id}/reconcile", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/assets/{id}/transfer", [RoleName.BranchManager]),
        new("POST", "/workshops/courses/{courseId}/request-scheduling", TrainerOnly),
        // Branch stock ledger and practice workshop operations.
        new("GET", "/branch-inventory", [RoleName.BranchManager, RoleName.Admin, RoleName.RdManager, RoleName.TrainingManager]),
        new("POST", "/branch-inventory/lots", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/lots/{id}/replenish", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/lots/{id}/waste", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/lots/{id}/count", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/lots/{id}/transfer", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/transfers/{id}/receive", [RoleName.BranchManager]),
        new("POST", "/branch-inventory/assets", [RoleName.BranchManager]),
        new("PUT", "/branch-inventory/assets/{id}/status", [RoleName.BranchManager]),
        new("PUT", "/branch-inventory/holds", [RoleName.BranchManager]),
        new("GET", "/workshops", EnrollmentReaders),
        new("GET", "/workshops/courses", [RoleName.BranchManager, RoleName.TrainingManager, RoleName.Trainer]),
        new("GET", "/workshops/courses/{courseId}/requirements", EnrollmentReaders),
        new("POST", "/workshops/courses/{courseId}/requirements", TrainerOnly),
        new("POST", "/workshops", [RoleName.BranchManager]),
        new("PUT", "/workshops/{id}", [RoleName.BranchManager, RoleName.TrainingManager]),
        new("POST", "/workshops/{id}/participants", [RoleName.BranchManager]),
        new("POST", "/workshops/{id}/assign", [RoleName.TrainingManager]),
        new("POST", "/workshops/{id}/reply", TrainerOnly),
        new("POST", "/workshops/{id}/cancel", [RoleName.BranchManager, RoleName.TrainingManager]),
        new("PUT", "/workshops/{id}/participants/{enrollmentId}", TrainerOnly),
        new("GET", "/workshops/enrollments/{enrollmentId}/gate", EnrollmentReaders),
        new("PUT", "/workshops/{id}/usage", TrainerOnly),
        new("POST", "/workshops/teaching-scope/{trainerId}/{branchId}", [RoleName.TrainingManager]),

        // 10. Pilot and rollout
        // New SOP qualification: route access plus appointment scope enforced inside the service.
        new("GET", "/trainer-qualifications/options", [RoleName.TrainingManager, RoleName.RdManager]),
        new("GET", "/trainer-qualifications", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("GET", "/trainer-qualifications/{id}", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("POST", "/trainer-qualifications", [RoleName.TrainingManager]),
        new("POST", "/trainer-qualifications/{id}/approve", [RoleName.RdManager]),
        new("POST", "/trainer-qualifications/{id}/experts", [RoleName.RdManager]),
        new("POST", "/trainer-qualifications/{id}/experts/{assignmentId}/revoke", [RoleName.RdManager]),
        new("POST", "/trainer-qualifications/{id}/sessions", [RoleName.TrainingManager]),
        new("POST", "/trainer-qualifications/{id}/sessions/{sessionId}/candidates/{candidateId}/attendance", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("POST", "/trainer-qualifications/{id}/candidates/{candidateId}/recordings", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("GET", "/trainer-qualifications/{id}/candidates/{candidateId}/recordings/{videoId}/content", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("POST", "/trainer-qualifications/{id}/candidates/{candidateId}/evaluations", [RoleName.TrainingManager, RoleName.RdManager, RoleName.RdSpecialist, RoleName.Trainer]),
        new("GET", "/pilots", Manager),
        new("GET", "/pilots/capabilities", Manager),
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
        new("POST", "/intelligence/sensory/analyze",
            [RoleName.Admin, RoleName.RdSpecialist, RoleName.RdManager, RoleName.Trainer, RoleName.QualityAuditor]),
        new("GET", "/intelligence/finance/overview", [RoleName.Admin, RoleName.RdManager, RoleName.BranchManager]),
        new("GET", "/intelligence/finance/unit-economics",
            [RoleName.Admin, RoleName.RdManager, RoleName.RdSpecialist, RoleName.BranchManager]),
        new("POST", "/intelligence/finance/optimize", [RoleName.Admin, RoleName.RdManager, RoleName.BranchManager]),
    ];
}
