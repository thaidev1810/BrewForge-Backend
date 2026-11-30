using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Launch;
using BrewForge.Domain.MasterData;
using BrewForge.Domain.Sales;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Launch;

// ---------------------------------------------------------------- requests

public sealed record PilotCriterionRequest(CriterionType? Type, decimal? CupsPerDayPerBranch, long? ControlRecipeId,
    decimal? MinPercentOfControl, decimal? MaxDropSecondHalfPct);

/// <summary>
/// UC-21. <c>criteria</c> is the list that is stored in <c>criteria_json</c>.
/// The version is chosen when the pilot is created and does not change.
/// </summary>
public sealed record PilotRequest(long? RecipeVersionId, string? Name, DateOnly? StartDate, DateOnly? EndDate,
    int? MinCertifiedStaff, IReadOnlyList<long>? BranchIds, IReadOnlyList<PilotCriterionRequest>? Criteria, bool? DemoTenMinutes = null);

public sealed record DecisionRequest(LaunchDecisionType? Decision, string? Note);

// ---------------------------------------------------------------- responses

public sealed record PilotBranchDto(long BranchId, string? BranchCode, string? BranchName,
    PilotBranchState ReadinessState, DateTimeOffset? WentLiveAt);

/// <summary>The decision, with the figures exactly as they were evaluated when it was taken (BR-27).</summary>
public sealed record LaunchDecisionDto(LaunchDecisionType Decision, long DecidedBy, DateTimeOffset DecidedAt,
    JsonElement Evaluated);

public sealed record PilotDto(long Id, long RecipeVersionId, long RecipeId, string RecipeCode, string RecipeName,
    int VersionNo, string Name, DateOnly StartDate, DateOnly EndDate, int MinCertifiedStaff, PilotState State,
    long CreatedBy, IReadOnlyList<PilotCriterion> Criteria, IReadOnlyList<PilotBranchDto> Branches,
    LaunchDecisionDto? Decision, bool IsDemo, DateTimeOffset? DemoStartedAt, DateTimeOffset? DemoEndsAt, DateTimeOffset ServerNow);

/// <summary>One pilot branch against the gate: certified staff counted now, against the threshold.</summary>
public sealed record BranchReadinessDto(long BranchId, string? BranchCode, PilotBranchState ReadinessState,
    int CertifiedCount, int MinCertifiedStaff, bool CoverageMet, LaunchStatus? LaunchStatus, long? LiveVersionId,
    DateTimeOffset? WentLiveAt);

public sealed record PilotReadinessDto(long PilotId, PilotState State, long RecipeVersionId, int MinCertifiedStaff,
    IReadOnlyList<BranchReadinessDto> Branches);

/// <summary>UC-21, UC-24 and UC-25: pilots, the launch gate, the evaluation and the rollout decision.</summary>
public sealed class PilotService(IBrewForgeDbContext db, LaunchReadinessService readiness, LaunchHistory history,
    ICurrentUser currentUser, TimeProvider clock, PilotDemoPolicy demo)
{
    private static readonly SortMap<PilotProgram> Sorting = new SortMap<PilotProgram>("startDate,desc", p => p.Id)
        .Add("id", p => p.Id)
        .Add("name", p => p.Name)
        .Add("startDate", p => p.StartDate)
        .Add("endDate", p => p.EndDate)
        .Add("state", p => p.State);

    /// <summary>How the evaluated figures are written into <c>evaluated_json</c>.</summary>
    private static readonly JsonSerializerOptions EvaluationFormat = new(JsonSerializerDefaults.Web)
    {
        Converters = { new EnumCodeJsonConverterFactory() },
    };

    private DateOnly Today => TradingCalendar.DateOf(clock.GetUtcNow());

    public async Task<PagedResult<PilotDto>> ListAsync(PageQuery paging, string? state, long? recipeVersionId,
        CancellationToken cancellationToken)
    {
        await EndDueAsync(cancellationToken);
        var stateFilter = PagingExtensions.ParseFilter<PilotState>(state, "state");

        var query = db.PilotPrograms.AsNoTracking().Include(p => p.Branches).Include(p => p.Decision).AsQueryable();
        if (stateFilter is not null) query = query.Where(p => p.State == stateFilter);
        if (recipeVersionId is not null) query = query.Where(p => p.RecipeVersionId == recipeVersionId);

        var page = await query.ToPagedAsync(paging, Sorting, p => p, cancellationToken);
        return new PagedResult<PilotDto>(await ToDtosAsync(page.Items, cancellationToken), page.Page, page.Size, page.Total);
    }

    public async Task<PilotDto> GetAsync(long id, CancellationToken cancellationToken) =>
        (await ToDtosAsync([await FindAsync(id, cancellationToken)], cancellationToken))[0];

    /// <summary>UC-21. 409 BR-28 if the version already has a pilot in DRAFT or RUNNING state.</summary>
    public async Task<PilotDto> CreateAsync(PilotRequest request, CancellationToken cancellationToken)
    {
        await EndDueAsync(cancellationToken);
        Require(request, creating: true);

        var version = await db.RecipeVersions.AsNoTracking()
                          .SingleOrDefaultAsync(v => v.Id == request.RecipeVersionId, cancellationToken)
                      ?? throw DomainException.NotFound("Recipe version", request.RecipeVersionId!);
        var recipe = await db.Recipes.AsNoTracking().SingleAsync(r => r.Id == version.RecipeId, cancellationToken);
        var criteria = await CriteriaAsync(request, cancellationToken);
        await EnsureBranchesAsync(request.BranchIds!, cancellationToken);
        var pilotsOfVersion = await db.PilotPrograms.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.RecipeVersionId == version.Id).ToListAsync(cancellationToken);

        var pilot = PilotProgram.Create(recipe, version, pilotsOfVersion, request.Name, request.StartDate!.Value,
            request.EndDate!.Value, criteria, request.MinCertifiedStaff ?? LaunchReadinessService.DefaultMinCertifiedStaff,
            request.BranchIds!.ToList(), currentUser.RequireUserId());
        CheckDemo(request.DemoTenMinutes == true, criteria);
        pilot.ConfigureDemo(request.DemoTenMinutes == true);

        db.PilotPrograms.Add(pilot);
        db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.Create, Summary(pilot));
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>409 BR-26 once the pilot is RUNNING: what it is measured against is fixed.</summary>
    public Task<PilotDto> UpdateAsync(long id, PilotRequest request, CancellationToken cancellationToken) => db.InTransactionAsync(async () =>
    {
        await db.AdvisoryLockAsync($"pilot-operation:{id}", cancellationToken);
        return await UpdateLockedAsync(id, request, cancellationToken);
    }, cancellationToken);

    private async Task<PilotDto> UpdateLockedAsync(long id, PilotRequest request, CancellationToken cancellationToken)
    {
        var pilot = await FindAsync(id, cancellationToken);
        // The state is judged first: a pilot that has started is not open to change, whatever the body says.
        pilot.EnsureEditable();
        Require(request, creating: false);
        if (request.RecipeVersionId is { } versionId && versionId != pilot.RecipeVersionId)
        {
            throw DomainException.Validation("The version of a pilot cannot be changed. Cancel it and create another.",
                new ErrorDetail("recipeVersionId", "cannot be changed"));
        }

        var criteria = await CriteriaAsync(request, cancellationToken);
        await EnsureBranchesAsync(request.BranchIds!, cancellationToken);
        var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
        CheckDemo(request.DemoTenMinutes ?? pilot.IsDemo, criteria);
        pilot.ConfigureDemo(request.DemoTenMinutes ?? pilot.IsDemo);

        pilot.Update(recipeId, request.Name, request.StartDate!.Value, request.EndDate!.Value, criteria,
            request.MinCertifiedStaff ?? pilot.MinCertifiedStaff, request.BranchIds!.ToList());
        db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.Update, Summary(pilot));
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>
    /// DRAFT to RUNNING. Freezes the criteria, and plans the drink at every
    /// pilot branch that does not sell it: PREPARING until enough staff are
    /// certified, READY at once where they already are.
    /// </summary>
    public Task<PilotDto> StartAsync(long id, CancellationToken cancellationToken) => db.InTransactionAsync(async () =>
    {
        await db.AdvisoryLockAsync($"pilot-operation:{id}", cancellationToken);
        return await StartLockedAsync(id, cancellationToken);
    }, cancellationToken);

    private async Task<PilotDto> StartLockedAsync(long id, CancellationToken cancellationToken)
    {
        var pilot = await FindAsync(id, cancellationToken);
        var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
        if (pilot.IsDemo)
        {
            CheckDemo(true, pilot.Criteria());
            var now = clock.GetUtcNow();
            if (TradingCalendar.DateOf(now.AddMinutes(10)) != TradingCalendar.DateOf(now))
                throw DomainException.RuleViolation("DEMO_DAY_BOUNDARY", "Start the demo after the business day changes; this demo evaluates one dedicated business day.");
            var branches = pilot.Branches.Select(b => b.BranchId).ToList();
            if (await db.SalesRecords.AnyAsync(s => branches.Contains(s.BranchId) && s.RecipeId == recipeId && s.TradingDate == Today && s.CupsSold != 0, cancellationToken))
                throw DomainException.RuleViolation("DEMO_BASELINE", "Use a dedicated recipe/branch/day with zero sales before starting the demo.");
            pilot.StartDemo(now);
        }
        else pilot.Start(Today);
        foreach (var branch in pilot.Branches)
        {
            await readiness.PlanAsync(branch.BranchId, recipeId, pilot.RecipeVersionId, pilot.MinCertifiedStaff,
                cancellationToken);
            pilot.RecomputeReadiness(branch.BranchId,
                await readiness.CertifiedCountAsync(branch.BranchId, pilot.RecipeVersionId, cancellationToken));
        }

        db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.Start, Summary(pilot));
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>DRAFT or RUNNING to CANCELLED. What the branches sell does not change by this.</summary>
    public async Task<PilotDto> CancelAsync(long id, CancellationToken cancellationToken)
    {
        var pilot = await FindAsync(id, cancellationToken);
        pilot.Cancel();
        db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.Cancel);
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>Certified staff per pilot branch against the threshold, counted now.</summary>
    public async Task<PilotReadinessDto> ReadinessAsync(long id, CancellationToken cancellationToken)
    {
        var pilot = await FindAsync(id, cancellationToken);
        var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
        var branchIds = pilot.Branches.Select(b => b.BranchId).ToList();
        var codes = await db.Branches.AsNoTracking().IgnoreQueryFilters().Where(b => branchIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.BranchCode, cancellationToken);
        var launches = await db.BranchLaunchStatuses.AsNoTracking()
            .Where(l => l.RecipeId == recipeId && branchIds.Contains(l.BranchId))
            .ToDictionaryAsync(l => l.BranchId, cancellationToken);

        var rows = new List<BranchReadinessDto>();
        foreach (var branch in pilot.Branches.OrderBy(b => b.BranchId))
        {
            var certified = await readiness.CertifiedCountAsync(branch.BranchId, pilot.RecipeVersionId, cancellationToken);
            var launch = launches.GetValueOrDefault(branch.BranchId);
            rows.Add(new BranchReadinessDto(branch.BranchId, codes.GetValueOrDefault(branch.BranchId), branch.ReadinessState,
                certified, pilot.MinCertifiedStaff, certified >= pilot.MinCertifiedStaff, launch?.Status,
                launch is { IsLive: true } ? launch.RecipeVersionId : null, branch.WentLiveAt));
        }
        return new PilotReadinessDto(pilot.Id, pilot.State, pilot.RecipeVersionId, pilot.MinCertifiedStaff, rows);
    }

    /// <summary>
    /// The launch gate. 409 BR-23 if the branch is not READY: the certified
    /// staff are counted at this moment, and the branch is opened for sale
    /// only if there are enough of them. After a ROLLOUT decision the same
    /// gate opens the drink at the other branches of the chain.
    /// </summary>
    public async Task<PilotDto> GoLiveAsync(long id, long branchId, CancellationToken cancellationToken)
    {
        // F-16: the branch manager opens the sale at their own branch; the R&D manager may open it anywhere.
        if (currentUser.Role == RoleName.BranchManager && currentUser.BranchId != branchId)
        {
            if (!await db.Branches.IgnoreQueryFilters().AnyAsync(b => b.Id == branchId, cancellationToken))
            {
                throw DomainException.NotFound("Branch", branchId);
            }
            throw DomainException.Forbidden(message: "A branch manager opens the sale at their own branch only.");
        }
        var pilot = await FindAsync(id, cancellationToken);
        var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
        var rolledOut = pilot is { State: PilotState.Ended, Decision.Decision: LaunchDecisionType.Rollout };
        if (!rolledOut) pilot.EnsureGateApplies(branchId); // before anything is looked up: is there a gate to pass?

        var launch = await db.BranchLaunchStatuses
                         .SingleOrDefaultAsync(l => l.BranchId == branchId && l.RecipeId == recipeId, cancellationToken)
                     ?? throw DomainException.NotFound("Launch status of branch", branchId);
        var certified = await readiness.CertifiedCountAsync(branchId, pilot.RecipeVersionId, cancellationToken);
        var now = clock.GetUtcNow();
        // BR-45: a branch that has a manager opens only after the manager confirmed it is ready.
        var confirmationRequired = (await LaunchNotices.BranchManagersOfAsync(db, branchId, cancellationToken)).Count > 0;

        var previousVersion = rolledOut
            ? launch.OpenForSale(pilot.RecipeVersionId, pilot.MinCertifiedStaff, certified, now, confirmationRequired)
            : pilot.GoLive(branchId, launch, certified, now, confirmationRequired);

        if (previousVersion is not null) history.RecordVersionMove(launch, previousVersion);
        db.Audit(AuditEntities.BranchLaunchStatus, () => launch.Id, AuditActions.GoLive, new
        {
            pilotId = pilot.Id, branchId, recipeId, recipeVersionId = pilot.RecipeVersionId, certifiedCount = certified,
            pilot.MinCertifiedStaff, launch.BranchConfirmedBy, openedBy = currentUser.UserId,
        });
        var drink = await LaunchNotices.DrinkAsync(db, recipeId, pilot.RecipeVersionId, cancellationToken);
        LaunchNotices.Tell(db, await LaunchNotices.BranchManagersOfAsync(db, branchId, cancellationToken),
            "Drink on sale",
            $"'{drink}' is on sale at your branch from {TradingCalendar.DateOf(now):yyyy-MM-dd}. "
            + "Enter the cups sold every day: the pilot is judged on them.",
            now, new { pilotId = pilot.Id, branchId, recipeId, recipeVersionId = pilot.RecipeVersionId });
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>UC-24. A verdict per criterion, per branch and overall; interim while the pilot is running.</summary>
    public async Task<PilotEvaluation> EvaluationAsync(long id, CancellationToken cancellationToken) =>
        await EvaluateAsync(await FindAsync(id, cancellationToken), cancellationToken);

    /// <summary>
    /// UC-25. 409 BR-27 unless the pilot is ENDED. The figures as evaluated at
    /// this moment are stored with the decision. ROLLOUT plans the drink at
    /// every other active branch, each of which then goes live through the
    /// gate; DISCONTINUE withdraws it from the pilot branches; REVISE changes
    /// nothing at the branches and sends the recipe back for a new version.
    /// </summary>
    public Task<PilotDto> DecideAsync(long id, DecisionRequest request, CancellationToken cancellationToken) => db.InTransactionAsync(async () =>
    {
        await db.AdvisoryLockAsync($"pilot-operation:{id}", cancellationToken);
        return await DecideLockedAsync(id, request, cancellationToken);
    }, cancellationToken);

    private async Task<PilotDto> DecideLockedAsync(long id, DecisionRequest request, CancellationToken cancellationToken)
    {
        new FieldErrors().Check(request.Decision is not null, "decision", "is required: ROLLOUT, REVISE or DISCONTINUE")
            .MaxLength("note", request.Note, 500).ThrowIfAny();
        var pilot = await FindAsync(id, cancellationToken);
        var evaluation = await EvaluateAsync(pilot, cancellationToken);

        var decision = pilot.Decide(request.Decision!.Value, JsonSerializer.Serialize(evaluation, EvaluationFormat),
            currentUser.RequireUserId(), clock.GetUtcNow());
        var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
        var pilotBranchIds = pilot.Branches.Select(b => b.BranchId).ToList();

        if (decision.Decision == LaunchDecisionType.Rollout)
        {
            var others = await db.Branches.Where(b => b.Status == BranchStatus.Active && !pilotBranchIds.Contains(b.Id))
                .Select(b => b.Id).ToListAsync(cancellationToken);
            foreach (var branchId in others)
            {
                await readiness.PlanAsync(branchId, recipeId, pilot.RecipeVersionId, pilot.MinCertifiedStaff, cancellationToken);
            }
        }
        else if (decision.Decision == LaunchDecisionType.Discontinue)
        {
            // F-18: a SUSPENDED branch is withdrawn too.
            var live = await db.BranchLaunchStatuses
                .Where(l => l.RecipeId == recipeId && pilotBranchIds.Contains(l.BranchId)
                            && (l.Status == LaunchStatus.Live || l.Status == LaunchStatus.Suspended)
                            && l.RecipeVersionId == pilot.RecipeVersionId)
                .ToListAsync(cancellationToken);
            foreach (var launch in live)
            {
                launch.Withdraw();
                history.RecordWithdrawal(launch);
                await LaunchNotices.AnnounceWithdrawalAsync(db, launch, clock.GetUtcNow(), cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);

            // F-18: when no branch sells the drink any more, its products leave the catalogue.
            var stillOnMenu = await db.BranchLaunchStatuses.IgnoreQueryFilters()
                .AnyAsync(l => l.RecipeId == recipeId
                               && (l.Status == LaunchStatus.Live || l.Status == LaunchStatus.Suspended), cancellationToken);
            if (!stillOnMenu)
            {
                var products = await db.Products.Where(p => p.RecipeId == recipeId && p.Status == CatalogStatus.Active)
                    .ToListAsync(cancellationToken);
                foreach (var product in products)
                {
                    product.Deactivate();
                    db.Audit(AuditEntities.Product, () => product.Id, AuditActions.Deactivate,
                        new { product.ProductCode, recipeId, pilotId = pilot.Id, reason = "DISCONTINUE" });
                }
            }
        }

        db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.Decide, new
        {
            decision = decision.Decision.Code(), overall = evaluation.Overall.Code(), evaluation.CoverageComplete,
            note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
        });
        await db.SaveChangesAsync(cancellationToken);
        return (await ToDtosAsync([pilot], cancellationToken))[0];
    }

    /// <summary>
    /// RUNNING to ENDED belongs to the calendar, not to a user: a pilot ends
    /// the day after its <c>end_date</c>. The scheduler of the API makes the
    /// transition on its own; it is also made here the first time anything
    /// looks at pilots after that day, which is before anything can depend on
    /// it, so nothing waits for the scheduler's next run.
    /// </summary>
    public Task EndDueAsync(CancellationToken cancellationToken) => db.InTransactionAsync(async () =>
    {
        await db.AdvisoryLockAsync("pilot-end-due", cancellationToken);
        await EndDueLockedAsync(cancellationToken);
        return true;
    }, cancellationToken);

    private async Task EndDueLockedAsync(CancellationToken cancellationToken)
    {
        var today = Today;
        var now = clock.GetUtcNow();
        var due = await db.PilotPrograms.IgnoreQueryFilters()
            .Where(p => p.State == PilotState.Running && (p.IsDemo ? p.DemoEndsAt <= now : p.EndDate < today)).ToListAsync(cancellationToken);
        if (due.Count == 0) return;

        // The R&D managers decide what follows a pilot, so they are told it is their turn.
        var managers = await LaunchNotices.HoldersOfAsync(db, RoleName.RdManager, cancellationToken);
        foreach (var pilot in due.Where(pilot => pilot.EndIfDue(now)))
        {
            db.Audit(AuditEntities.PilotProgram, () => pilot.Id, AuditActions.End,
                new { pilot.EndDate, pilot.DemoEndsAt, pilot.IsDemo, trigger = "server deadline passed" });
            LaunchNotices.Tell(db, managers, "Pilot ended",
                $"The pilot '{pilot.Name}' ended. Review its evaluation and record a decision.",
                clock.GetUtcNow(), new { pilotId = pilot.Id });
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Reminds the branch managers of a running pilot's live branches of the trading days, up to
    /// yesterday, that have no cups sold entered: a branch with a missing day is left out of the
    /// evaluation. Once per branch and trading day, listing every day still missing.
    /// </summary>
    public async Task RemindMissingSalesAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = Today;
        var startOfToday = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TradingCalendar.Offset).ToUniversalTime();
        var pilots = await db.PilotPrograms.IgnoreQueryFilters().Include(p => p.Branches)
            .Where(p => p.State == PilotState.Running).ToListAsync(cancellationToken);

        foreach (var pilot in pilots)
        {
            var recipeId = await RecipeIdOfAsync(pilot, cancellationToken);
            foreach (var branch in pilot.Branches.Where(b => b.WentLiveAt is not null))
            {
                var launch = await db.BranchLaunchStatuses.IgnoreQueryFilters().SingleOrDefaultAsync(
                    l => l.BranchId == branch.BranchId && l.RecipeId == recipeId, cancellationToken);
                if (launch is not { IsLive: true }) continue;

                var from = TradingCalendar.DateOf(branch.WentLiveAt!.Value);
                if (from < pilot.StartDate) from = pilot.StartDate;
                var to = today.AddDays(-1) < pilot.EndDate ? today.AddDays(-1) : pilot.EndDate;
                if (from > to) continue;

                var entered = await db.SalesRecords.IgnoreQueryFilters()
                    .Where(s => s.BranchId == branch.BranchId && s.RecipeId == recipeId
                                && s.TradingDate >= from && s.TradingDate <= to)
                    .Select(s => s.TradingDate).ToListAsync(cancellationToken);
                var missing = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1)
                    .Select(from.AddDays).Where(day => !entered.Contains(day)).ToList();
                if (missing.Count == 0) continue;

                var remindedToday = await db.AuditLogs.AnyAsync(a =>
                    a.EntityType == AuditEntities.BranchLaunchStatus && a.EntityId == launch.Id
                    && a.Action == AuditActions.RemindSales && a.CreatedAt >= startOfToday, cancellationToken);
                if (remindedToday) continue;

                var drink = await LaunchNotices.DrinkAsync(db, recipeId, pilot.RecipeVersionId, cancellationToken);
                db.Audit(AuditEntities.BranchLaunchStatus, () => launch.Id, AuditActions.RemindSales,
                    new { pilotId = pilot.Id, branchId = branch.BranchId, missing });
                LaunchNotices.Tell(db, await LaunchNotices.BranchManagersOfAsync(db, branch.BranchId, cancellationToken),
                    "Sales missing",
                    $"'{drink}' has no cups sold entered for {string.Join(", ", missing.Select(d => d.ToString("yyyy-MM-dd")))}. "
                    + $"The pilot '{pilot.Name}' cannot score a branch with missing days.",
                    now, new { pilotId = pilot.Id, branchId = branch.BranchId, recipeId });
            }
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<PilotEvaluation> EvaluateAsync(PilotProgram pilot, CancellationToken cancellationToken)
    {
        var branchIds = pilot.Branches.Select(b => b.BranchId).ToList();
        var sales = await db.SalesRecords.AsNoTracking()
            .Where(s => s.RecipeVersionId == pilot.RecipeVersionId && branchIds.Contains(s.BranchId)
                        && s.TradingDate >= pilot.StartDate && s.TradingDate <= pilot.EndDate)
            .Select(s => new DailyCups(s.BranchId, s.TradingDate, s.CupsSold)).ToListAsync(cancellationToken);

        var controlRecipeId = pilot.Criteria().ControlRecipeId;
        List<DailyCups> control = controlRecipeId is null
            ? []
            : await db.SalesRecords.AsNoTracking()
                .Where(s => s.RecipeId == controlRecipeId && branchIds.Contains(s.BranchId)
                            && s.TradingDate >= pilot.StartDate && s.TradingDate <= pilot.EndDate)
                .Select(s => new DailyCups(s.BranchId, s.TradingDate, s.CupsSold)).ToListAsync(cancellationToken);

        return PilotEvaluator.Evaluate(pilot, Today, sales, control);
    }

    private void CheckDemo(bool enabled, PilotCriteria criteria)
    {
        if (!enabled) return;
        if (!demo.Enabled) throw DomainException.RuleViolation("DEMO_DISABLED", "Ten-minute pilot demos are disabled on this server.");
        if (criteria.Criteria.Any(c => c.Type != CriterionType.Absolute))
            throw DomainException.Validation("Demo uses ABSOLUTE daily totals on a dedicated recipe/branch/day; relative/retention cannot measure a ten-minute window from daily sales.");
    }

    private async Task<PilotProgram> FindAsync(long id, CancellationToken cancellationToken)
    {
        await EndDueAsync(cancellationToken);
        return await db.PilotPrograms.Include(p => p.Branches).Include(p => p.Decision)
                   .SingleOrDefaultAsync(p => p.Id == id, cancellationToken)
               ?? throw DomainException.NotFound("Pilot", id);
    }

    private Task<long> RecipeIdOfAsync(PilotProgram pilot, CancellationToken cancellationToken) =>
        db.RecipeVersions.Where(v => v.Id == pilot.RecipeVersionId).Select(v => v.RecipeId).SingleAsync(cancellationToken);

    private static void Require(PilotRequest request, bool creating) =>
        new FieldErrors()
            .Check(!creating || request.RecipeVersionId is not null, "recipeVersionId", "is required")
            .Check(request.StartDate is not null, "startDate", "is required")
            .Check(request.EndDate is not null, "endDate", "is required")
            .Check(request.BranchIds is { Count: > 0 }, "branchIds", "at least one branch is required")
            .Check(request.Criteria is { Count: > 0 }, "criteria", "at least one criterion is required")
            .Check(request.Criteria is null || request.Criteria.All(c => c.Type is not null), "criteria",
                "every criterion needs a type: ABSOLUTE, RELATIVE or RETENTION")
            .ThrowIfAny();

    private async Task<PilotCriteria> CriteriaAsync(PilotRequest request, CancellationToken cancellationToken)
    {
        var criteria = PilotCriteria.Create(request.Criteria!.Select(c => new PilotCriterion(c.Type!.Value,
            c.CupsPerDayPerBranch, c.ControlRecipeId, c.MinPercentOfControl, c.MaxDropSecondHalfPct)));
        if (criteria.ControlRecipeId is { } controlId && !await db.Recipes.AnyAsync(r => r.Id == controlId, cancellationToken))
        {
            throw DomainException.Validation("The control drink does not exist.",
                new ErrorDetail("criteria", $"controlRecipeId {controlId} is not a recipe"));
        }
        return criteria;
    }

    private async Task EnsureBranchesAsync(IReadOnlyList<long> branchIds, CancellationToken cancellationToken)
    {
        var active = await db.Branches.AsNoTracking()
            .Where(b => branchIds.Contains(b.Id) && b.Status == BranchStatus.Active).Select(b => b.Id)
            .ToListAsync(cancellationToken);
        var unknown = branchIds.Except(active).ToList();
        if (unknown.Count > 0)
        {
            throw DomainException.Validation("A pilot runs at active branches.",
                new ErrorDetail("branchIds", $"not an active branch: {string.Join(", ", unknown)}"));
        }
    }

    private static object Summary(PilotProgram pilot) => new
    {
        pilot.RecipeVersionId, pilot.Name, pilot.StartDate, pilot.EndDate, pilot.MinCertifiedStaff, pilot.IsDemo, pilot.DemoStartedAt, pilot.DemoEndsAt,
        state = pilot.State.Code(), branches = pilot.Branches.Select(b => b.BranchId),
        criteria = pilot.Criteria().Criteria,
    };

    private async Task<IReadOnlyList<PilotDto>> ToDtosAsync(IReadOnlyList<PilotProgram> pilots,
        CancellationToken cancellationToken)
    {
        var versionIds = pilots.Select(p => p.RecipeVersionId).Distinct().ToList();
        var versions = await db.RecipeVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id))
            .Join(db.Recipes, v => v.RecipeId, r => r.Id, (v, r) => new { v.Id, v.VersionNo, RecipeId = r.Id, r.RecipeCode, r.Name })
            .ToDictionaryAsync(v => v.Id, cancellationToken);
        var branchIds = pilots.SelectMany(p => p.Branches).Select(b => b.BranchId).Distinct().ToList();
        var branches = await db.Branches.AsNoTracking().Where(b => branchIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => new { b.BranchCode, b.Name }, cancellationToken);

        return
        [
            .. pilots.Select(pilot =>
            {
                var version = versions[pilot.RecipeVersionId];
                return new PilotDto(pilot.Id, pilot.RecipeVersionId, version.RecipeId, version.RecipeCode, version.Name,
                    version.VersionNo, pilot.Name, pilot.StartDate, pilot.EndDate, pilot.MinCertifiedStaff, pilot.State,
                    pilot.CreatedBy, pilot.Criteria().Criteria,
                    [
                        .. pilot.Branches.OrderBy(b => b.BranchId).Select(b =>
                        {
                            var branch = branches.GetValueOrDefault(b.BranchId);
                            return new PilotBranchDto(b.BranchId, branch?.BranchCode, branch?.Name, b.ReadinessState, b.WentLiveAt);
                        }),
                    ],
                    pilot.Decision is { } decision
                        ? new LaunchDecisionDto(decision.Decision, decision.DecidedBy, decision.DecidedAt,
                            JsonSerializer.Deserialize<JsonElement>(decision.EvaluatedJson))
                        : null, pilot.IsDemo, pilot.DemoStartedAt, pilot.DemoEndsAt, clock.GetUtcNow());
            }),
        ];
    }
}
