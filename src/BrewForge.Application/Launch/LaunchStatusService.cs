using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Launch;
using BrewForge.Domain.Recipes;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Launch;

/// <summary>
/// Coverage of one drink at one branch. <c>Shortfall</c> is how many more
/// certified staff the branch needs; on a LIVE drink of origin EXISTING it is
/// a warning, not a block (BR-36).
/// </summary>
public sealed record BranchLaunchStatusDto(long Id, long BranchId, string? BranchCode, string? BranchName, long RecipeId,
    string? RecipeCode, string? RecipeName, RecipeOrigin? Origin, long? RecipeVersionId, int? VersionNo,
    LaunchStatus Status, int MinCertifiedStaff, int CertifiedCount, bool CoverageMet, int Shortfall,
    DateTimeOffset? LiveSince, DateTimeOffset? BranchConfirmedAt = null, string? BranchConfirmedByName = null,
    long? PilotId = null, string? PilotName = null, PilotState? PilotState = null, DateOnly? PilotEndDate = null);

/// <summary>Where each drink stands at each branch (API contract section 10).</summary>
public sealed class LaunchStatusService(IBrewForgeDbContext db, LaunchHistory history, LaunchReadinessService readiness,
    ICurrentUser currentUser, TimeProvider clock)
{
    /// <summary>
    /// BR-45 (F-15): the branch manager confirms that the branch is ready to sell the drink. The certified staff
    /// are counted now; a branch below its threshold is refused. Only the manager of that branch confirms.
    /// </summary>
    public async Task<BranchLaunchStatusDto> ConfirmReadinessAsync(long id, CancellationToken cancellationToken)
    {
        var launch = await db.BranchLaunchStatuses.IgnoreQueryFilters().SingleOrDefaultAsync(l => l.Id == id, cancellationToken)
                     ?? throw DomainException.NotFound("Launch status", id);
        if (currentUser.Role != RoleName.BranchManager || currentUser.BranchId != launch.BranchId)
        {
            throw DomainException.Forbidden("BR-45", "Only the manager of this branch confirms that it is ready.");
        }
        var certified = await readiness.CertifiedCountAsync(launch.BranchId, launch.RecipeVersionId, cancellationToken);
        var now = clock.GetUtcNow();
        launch.ConfirmReadiness(currentUser.RequireUserId(), certified, now);
        // The pilot keeps its own READY/PREPARING per branch: bring it in step with the count just made.
        await readiness.RecomputePilotsAsync(launch.BranchId, launch.RecipeId, cancellationToken);
        db.Audit(AuditEntities.BranchLaunchStatus, () => launch.Id, AuditActions.ConfirmReadiness, new
        {
            launch.BranchId, launch.RecipeId, launch.RecipeVersionId, certifiedCount = certified, launch.MinCertifiedStaff,
            rule = "BR-45",
        });
        var drink = await LaunchNotices.DrinkAsync(db, launch.RecipeId, launch.RecipeVersionId, cancellationToken);
        var branch = await LaunchNotices.BranchAsync(db, launch.BranchId, cancellationToken);
        LaunchNotices.Tell(db, await LaunchNotices.HoldersOfAsync(db, RoleName.RdManager, cancellationToken),
            "Branch ready to sell", $"{branch} confirmed it is ready to sell '{drink}' ({certified} certified staff).",
            now, new { launch.BranchId, launch.RecipeId, launch.RecipeVersionId });
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([launch], cancellationToken))[0];
    }

    /// <summary>Coverage per branch and drink. A branch manager sees their own branch.</summary>
    public async Task<IReadOnlyList<BranchLaunchStatusDto>> ListAsync(long? branchId, long? recipeId, string? status,
        CancellationToken cancellationToken)
    {
        var statusFilter = PagingExtensions.ParseFilter<LaunchStatus>(status, "status");
        var rows = await db.BranchLaunchStatuses.AsNoTracking()
            .Where(l => (branchId == null || l.BranchId == branchId) && (recipeId == null || l.RecipeId == recipeId)
                        && (statusFilter == null || l.Status == statusFilter))
            .ToListAsync(cancellationToken);
        return await ToDtosAsync(rows, cancellationToken);
    }

    /// <summary>
    /// LIVE (or SUSPENDED) to WITHDRAWN: the drink is discontinued at the branch. Not in the
    /// contract table; the state model gives the transition to the R&amp;D
    /// Manager. The day is recorded so that sales of the days before it can
    /// still be entered, and none after it (BR-24).
    /// </summary>
    public async Task<BranchLaunchStatusDto> WithdrawAsync(long id, CancellationToken cancellationToken)
    {
        var launch = await db.BranchLaunchStatuses.SingleOrDefaultAsync(l => l.Id == id, cancellationToken)
                     ?? throw DomainException.NotFound("Launch status", id);
        launch.Withdraw();
        history.RecordWithdrawal(launch);
        // WF-04 stage 5: the branch stops entering sales for the drink from today; its managers are told.
        await LaunchNotices.AnnounceWithdrawalAsync(db, launch, clock.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([launch], cancellationToken))[0];
    }

    private async Task<IReadOnlyList<BranchLaunchStatusDto>> ToDtosAsync(IReadOnlyList<BranchLaunchStatus> rows,
        CancellationToken cancellationToken)
    {
        var recipeIds = rows.Select(l => l.RecipeId).Distinct().ToList();
        var versionIds = rows.Select(l => l.RecipeVersionId).OfType<long>().Distinct().ToList();
        var branches = await db.Branches.AsNoTracking()
            .ToDictionaryAsync(b => b.Id, b => new { b.BranchCode, b.Name }, cancellationToken);
        var recipes = await db.Recipes.AsNoTracking().Where(r => recipeIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => new { r.RecipeCode, r.Name, r.Origin }, cancellationToken);
        var versionNos = await db.RecipeVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, v => v.VersionNo, cancellationToken);
        var confirmerIds = rows.Select(l => l.BranchConfirmedBy).OfType<long>().Distinct().ToList();
        var confirmers = await db.Users.AsNoTracking().IgnoreQueryFilters().Where(u => confirmerIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, cancellationToken);
        // The pilot through which each drink opens at the branch: a RUNNING pilot of the bound version that
        // the branch takes part in, or an ENDED one whose ROLLOUT opened the drink to the rest of the chain.
        var pilots = await db.PilotPrograms.AsNoTracking().IgnoreQueryFilters().Include(p => p.Branches)
            .Include(p => p.Decision)
            .Where(p => versionIds.Contains(p.RecipeVersionId)
                        && (p.State == PilotState.Running
                            || (p.State == PilotState.Ended && p.Decision != null
                                && p.Decision.Decision == LaunchDecisionType.Rollout)))
            .ToListAsync(cancellationToken);
        PilotProgram? PilotOf(BranchLaunchStatus launch) =>
            pilots.Where(p => p.RecipeVersionId == launch.RecipeVersionId
                              && (p.State == PilotState.Ended || p.Branches.Any(b => b.BranchId == launch.BranchId)))
                .OrderBy(p => p.State == PilotState.Running ? 0 : 1).ThenByDescending(p => p.Id).FirstOrDefault();

        return
        [
            .. rows.Select(launch =>
                {
                    var branch = branches.GetValueOrDefault(launch.BranchId);
                    var recipe = recipes.GetValueOrDefault(launch.RecipeId);
                    var pilot = PilotOf(launch);
                    return new BranchLaunchStatusDto(launch.Id, launch.BranchId, branch?.BranchCode, branch?.Name,
                        launch.RecipeId, recipe?.RecipeCode, recipe?.Name, recipe?.Origin, launch.RecipeVersionId,
                        launch.RecipeVersionId is { } versionId && versionNos.TryGetValue(versionId, out var no) ? no : null,
                        launch.Status, launch.MinCertifiedStaff, launch.CertifiedCount, launch.CoverageMet,
                        Math.Max(0, launch.MinCertifiedStaff - launch.CertifiedCount), launch.LiveSince,
                        launch.BranchConfirmedAt,
                        launch.BranchConfirmedBy is { } by ? confirmers.GetValueOrDefault(by) : null,
                        pilot?.Id, pilot?.Name, pilot?.State, pilot?.EndDate);
                })
                .OrderBy(row => row.BranchCode).ThenBy(row => row.RecipeCode),
        ];
    }
}
