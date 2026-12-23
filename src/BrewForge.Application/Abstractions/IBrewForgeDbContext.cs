using BrewForge.Domain.Audit;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Impact;
using BrewForge.Domain.Inventory;
using BrewForge.Domain.Launch;
using BrewForge.Domain.MasterData;
using BrewForge.Domain.Notifications;
using BrewForge.Domain.Quality;
using BrewForge.Domain.Recipes;
using BrewForge.Domain.Sales;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Abstractions;

/// <summary>
/// The persistence port of the application layer. Reads through it are already
/// restricted to the caller's branch for store-level roles, and it refuses to
/// delete anything the business rules say must be retained.
/// </summary>
public interface IBrewForgeDbContext
{
    DbSet<Role> Roles { get; }
    DbSet<AppUser> Users { get; }
    DbSet<Branch> Branches { get; }
    DbSet<StandardEquipment> StandardEquipment { get; }
    DbSet<Ingredient> Ingredients { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<Category> Categories { get; }
    DbSet<Product> Products { get; }
    DbSet<SystemSetting> SystemSettings { get; }
    DbSet<QuestionBankItem> QuestionBank { get; }
    DbSet<PracticalSchedule> PracticalSchedules { get; }
    DbSet<ExamSession> ExamSessions { get; }
    DbSet<LessonMedia> LessonMedia { get; }

    DbSet<Recipe> Recipes { get; }

    /// <summary>The aggregate root. Steps, dependencies and ingredients are reached through it.</summary>
    DbSet<RecipeVersion> RecipeVersions { get; }
    DbSet<ValidationResult> ValidationResults { get; }
    DbSet<AiDraftLog> AiDraftLogs { get; }

    /// <summary>The aggregate root. Modules, lessons and the quiz are reached through it.</summary>
    DbSet<Course> Courses { get; }

    DbSet<TrainingRegulation> TrainingRegulations { get; }

    /// <summary>The aggregate root. Sessions and the modules they cover are reached through it.</summary>
    DbSet<TrainingClass> TrainingClasses { get; }

    /// <summary>The aggregate root. Module progress is reached through it.</summary>
    DbSet<Enrollment> Enrollments { get; }
    DbSet<Attendance> Attendances { get; }
    DbSet<PracticalVideo> PracticalVideos { get; }
    DbSet<PracticalSubmission> PracticalSubmissions { get; }
    DbSet<Certificate> Certificates { get; }
    DbSet<BranchLaunchStatus> BranchLaunchStatuses { get; }
    DbSet<SalesRecord> SalesRecords { get; }

    /// <summary>The aggregate root. Pilot branches and the launch decision are reached through it.</summary>
    DbSet<PilotProgram> PilotPrograms { get; }
    DbSet<ChangeImpact> ChangeImpacts { get; }
    DbSet<Notification> Notifications { get; }
    DbSet<PushSubscription> PushSubscriptions { get; }

    /// <summary>The aggregate root. Checklist items are reached through it.</summary>
    DbSet<BranchAudit> BranchAudits { get; }
    DbSet<CorrectiveAction> CorrectiveActions { get; }

    DbSet<RecipeFeedback> RecipeFeedback { get; }
    DbSet<WorkshopRequirement> WorkshopRequirements { get; }
    DbSet<WorkshopEnrollmentRequirement> WorkshopEnrollmentRequirements { get; }
    DbSet<WorkshopSession> WorkshopSessions { get; }
    DbSet<WorkshopParticipant> WorkshopParticipants { get; }
    DbSet<WorkshopTeachingScope> WorkshopTeachingScopes { get; }
    DbSet<WorkshopUsage> WorkshopUsages { get; }
    DbSet<StockLot> StockLots { get; }
    DbSet<StockEntry> StockEntries { get; }
    DbSet<SalesStockBasis> SalesStockBases { get; }
    DbSet<BranchAsset> BranchAssets { get; }
    DbSet<ServiceHold> ServiceHolds { get; }
    DbSet<StockTransfer> StockTransfers { get; }
    DbSet<StockCommand> StockCommands { get; }
    DbSet<StockReceipt> StockReceipts { get; }
    DbSet<StockCount> StockCounts { get; }

    /// <summary>
    /// Queues an audit entry that is written in the same transaction as the
    /// next <see cref="SaveChangesAsync"/>. The entity id is read after the
    /// save, so a newly created entity can be audited before it has an id.
    /// </summary>
    /// <param name="actorUserId">
    /// Overrides the acting user. Only needed where there is no authenticated
    /// caller yet, such as a login.
    /// </param>
    void Audit(string entityType, Func<long> entityId, string action, object? payload = null,
        long? actorUserId = null);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs several saves as one unit: all of them are stored, or none is.
    /// Needed where the order of two changes matters to a database constraint.
    /// </summary>
    Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default);
    Task AdvisoryLockAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes up to <paramref name="batchSize"/> undelivered notifications for one
    /// dispatcher run: rows another run holds are skipped, and the ones taken are
    /// leased until <paramref name="now"/> + <paramref name="lease"/>. Returns their ids.
    /// </summary>
    Task<IReadOnlyList<long>> ClaimPendingNotificationsAsync(int batchSize, DateTimeOffset now, TimeSpan lease,
        CancellationToken cancellationToken = default);
}
