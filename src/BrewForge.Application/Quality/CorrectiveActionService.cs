using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Courses;
using BrewForge.Application.Launch;
using BrewForge.Application.Training;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Quality;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Quality;

public sealed record CorrectiveActionDto(long Id, long BranchAuditId, long BranchId, string? BranchCode,
    string Description, bool RetrainingRequired, IReadOnlyList<long> EmployeeIds, CorrectiveActionStatus Status,
    DateOnly? DueDate, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, long? ClosedBy, string? ClosureNote);

public sealed record CloseCorrectiveActionRequest(string? Note);

/// <summary>The course to retrain on (a re-certification course, or one the staff do not yet hold) and an optional deadline.</summary>
public sealed record RetrainingRequest(long? CourseId, DateOnly? Deadline);

/// <summary>
/// Follows a failed audit through to its close. A store-level caller sees only
/// the actions of its own branch (persistence query filter).
/// </summary>
public sealed class CorrectiveActionService(IBrewForgeDbContext db, ICurrentUser currentUser, TimeProvider clock,
    AssignmentService assignments, CourseService courses, LaunchHistory launchHistory)
{
    private static readonly SortMap<CorrectiveAction> Sorting = new SortMap<CorrectiveAction>("createdAt,desc", a => a.Id)
        .Add("id", a => a.Id)
        .Add("createdAt", a => a.CreatedAt)
        .Add("dueDate", a => a.DueDate)
        .Add("status", a => a.Status);

    public async Task<PagedResult<CorrectiveActionDto>> ListAsync(PageQuery paging, long? branchId, string? status,
        CancellationToken cancellationToken)
    {
        var statusFilter = PagingExtensions.ParseFilter<CorrectiveActionStatus>(status, "status");

        var query = db.CorrectiveActions.AsNoTracking().AsQueryable();
        if (branchId is not null) query = query.Where(a => a.BranchId == branchId);
        if (statusFilter is not null) query = query.Where(a => a.Status == statusFilter);

        var page = await query.ToPagedAsync(paging, Sorting, a => a, cancellationToken);
        var codes = await BranchCodesAsync(page.Items.Select(a => a.BranchId), cancellationToken);
        return new PagedResult<CorrectiveActionDto>([.. page.Items.Select(a => ToDto(a, codes))], page.Page,
            page.Size, page.Total);
    }

    public async Task<CorrectiveActionDto> GetAsync(long id, CancellationToken cancellationToken) =>
        await ToDtoAsync(await FindAsync(id, cancellationToken), cancellationToken);

    public async Task<CorrectiveActionDto> StartAsync(long id, CancellationToken cancellationToken)
    {
        var action = await FindAsync(id, cancellationToken);
        action.Start();
        db.Audit(AuditEntities.CorrectiveAction, () => action.Id, AuditActions.Start);
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(action, cancellationToken);
    }

    public async Task<CorrectiveActionDto> CloseAsync(long id, CloseCorrectiveActionRequest request,
        CancellationToken cancellationToken)
    {
        var action = await FindAsync(id, cancellationToken);
        action.Close(currentUser.RequireUserId(), clock.GetUtcNow(), request.Note);
        db.Audit(AuditEntities.CorrectiveAction, () => action.Id, AuditActions.Close, new { request.Note });
        await db.SaveChangesAsync(cancellationToken);
        await ResumeSaleAsync(action, cancellationToken);
        return await ToDtoAsync(action, cancellationToken);
    }

    /// <summary>
    /// BR-46 (F-16): the sale suspended by the failed audit of this action resumes once the action is closed,
    /// unless another open action at the same branch for the same drink still holds it.
    /// </summary>
    private async Task ResumeSaleAsync(CorrectiveAction action, CancellationToken cancellationToken)
    {
        var audited = await db.BranchAudits.AsNoTracking().Where(a => a.Id == action.BranchAuditId)
            .Select(a => new { a.BranchId, a.RecipeVersionId }).SingleAsync(cancellationToken);
        var recipeId = await db.RecipeVersions.IgnoreQueryFilters().Where(v => v.Id == audited.RecipeVersionId)
            .Select(v => v.RecipeId).SingleAsync(cancellationToken);
        var launch = await db.BranchLaunchStatuses.IgnoreQueryFilters()
            .SingleOrDefaultAsync(l => l.BranchId == audited.BranchId && l.RecipeId == recipeId, cancellationToken);
        if (launch is not { IsSuspended: true }) return;

        var stillHeld = await (
                from other in db.CorrectiveActions.IgnoreQueryFilters()
                join audit in db.BranchAudits.IgnoreQueryFilters() on other.BranchAuditId equals audit.Id
                join version in db.RecipeVersions.IgnoreQueryFilters() on audit.RecipeVersionId equals version.Id
                where other.Id != action.Id && other.BranchId == audited.BranchId
                      && other.Status != CorrectiveActionStatus.Closed && version.RecipeId == recipeId
                      // Only a failed critical item holds the sale; a non-critical action does not (BR-46).
                      && audit.Items.Any(item => item.Critical && !item.Passed)
                select other.Id)
            .AnyAsync(cancellationToken);
        if (stillHeld) return;

        var now = clock.GetUtcNow();
        launch.Resume();
        launchHistory.RecordResumption(launch, action.Id);
        var drink = await LaunchNotices.DrinkAsync(db, recipeId, launch.RecipeVersionId, cancellationToken);
        LaunchNotices.Tell(db, await LaunchNotices.BranchManagersOfAsync(db, launch.BranchId, cancellationToken),
            "Sale resumed", $"'{drink}' is on sale again at your branch: the corrective action was closed.",
            now, new { launch.BranchId, recipeId, launch.RecipeVersionId, correctiveActionId = action.Id });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Enrols the staff named on the action on a published course. Those who already hold an open
    /// enrolment on it are reported, not enrolled twice.
    /// </summary>
    public async Task<AssignmentResultDto> AssignRetrainingAsync(long id, RetrainingRequest request,
        CancellationToken cancellationToken)
    {
        var action = await FindAsync(id, cancellationToken);
        if (!action.RetrainingRequired || action.EmployeeIds.Length == 0 || action.Status == CorrectiveActionStatus.Closed)
        {
            throw DomainException.RuleViolation("BR-37",
                "Retraining can be assigned only on an open action that requires it and names employees.");
        }
        new FieldErrors().Check(request.CourseId is not null, "courseId", "is required").ThrowIfAny();

        var course = await courses.FindAsync(request.CourseId!.Value, cancellationToken);
        var ids = action.EmployeeIds;
        var users = await db.Users.Include(u => u.Role)
            .Where(u => ids.Contains(u.Id) && u.Status == UserStatus.Active).ToListAsync(cancellationToken);

        var result = await assignments.AssignToAsync(course, users, request.Deadline,
            $"Retraining after audit {action.BranchAuditId}", cancellationToken);
        db.Audit(AuditEntities.CorrectiveAction, () => action.Id, AuditActions.Assign,
            new { course.Id, enrolled = result.EnrollmentIds, skipped = result.AlreadyEnrolled });
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    private async Task<CorrectiveAction> FindAsync(long id, CancellationToken cancellationToken) =>
        await db.CorrectiveActions.SingleOrDefaultAsync(a => a.Id == id, cancellationToken)
        ?? throw DomainException.NotFound("CorrectiveAction", id);

    private async Task<CorrectiveActionDto> ToDtoAsync(CorrectiveAction action, CancellationToken cancellationToken) =>
        ToDto(action, await BranchCodesAsync([action.BranchId], cancellationToken));

    private async Task<Dictionary<long, string>> BranchCodesAsync(IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return await db.Branches.AsNoTracking().Where(b => wanted.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.BranchCode, cancellationToken);
    }

    private static CorrectiveActionDto ToDto(CorrectiveAction a, Dictionary<long, string> codes) =>
        new(a.Id, a.BranchAuditId, a.BranchId, codes.GetValueOrDefault(a.BranchId), a.Description, a.RetrainingRequired,
            a.EmployeeIds, a.Status, a.DueDate, a.CreatedAt, a.ClosedAt, a.ClosedBy, a.ClosureNote);
}
