using BrewForge.Domain.Common;

namespace BrewForge.Domain.Launch;

/// <summary>The <c>launch_status</c> enumeration.</summary>
public enum LaunchStatus
{
    Preparing,
    Ready,
    Live,

    /// <summary>LIVE, but the sale is stopped until the corrective action of a failed critical audit item closes (BR-46).</summary>
    Suspended,
    Withdrawn,
}

/// <summary>
/// Whether a drink is live at a branch, on which version, and whether its
/// certificate coverage is met. This is the launch gate: the link between
/// the training half of the product and the sales half.
/// </summary>
public sealed class BranchLaunchStatus
{
    public const string StateRule = "STATE_TRANSITION";

    private BranchLaunchStatus() { }

    public long Id { get; private set; }
    public long BranchId { get; private set; }
    public long RecipeId { get; private set; }
    public long? RecipeVersionId { get; private set; }
    public LaunchStatus Status { get; private set; } = LaunchStatus.Preparing;
    public int MinCertifiedStaff { get; private set; } = 2;
    public int CertifiedCount { get; private set; }
    public bool CoverageMet { get; private set; }
    public DateTimeOffset? LiveSince { get; private set; }

    /// <summary>When the branch manager confirmed that the branch is ready (BR-45); cleared when readiness is lost.</summary>
    public DateTimeOffset? BranchConfirmedAt { get; private set; }
    public long? BranchConfirmedBy { get; private set; }

    public bool IsLive => Status == LaunchStatus.Live;
    public bool IsSuspended => Status == LaunchStatus.Suspended;

    /// <summary>On the branch's menu: LIVE, or LIVE but suspended for now.</summary>
    public bool IsOnMenu => Status is LaunchStatus.Live or LaunchStatus.Suspended;

    /// <summary>A drink is planned for the branch: PREPARING until enough staff are certified.</summary>
    public static BranchLaunchStatus Plan(long branchId, long recipeId, long recipeVersionId, int minCertifiedStaff)
    {
        EnsureThreshold(minCertifiedStaff);
        return new BranchLaunchStatus
        {
            BranchId = branchId,
            RecipeId = recipeId,
            RecipeVersionId = recipeVersionId,
            MinCertifiedStaff = minCertifiedStaff,
        };
    }

    /// <summary>
    /// BR-36: a drink the chain already sells is created LIVE with
    /// <c>coverage_met = false</c>. It is not blocked; the dashboard shows
    /// the shortfall until enough staff are certified.
    /// </summary>
    public static BranchLaunchStatus LiveForExistingRecipe(long branchId, long recipeId, long recipeVersionId,
        int minCertifiedStaff, DateTimeOffset now)
    {
        EnsureThreshold(minCertifiedStaff);
        return new BranchLaunchStatus
        {
            BranchId = branchId,
            RecipeId = recipeId,
            RecipeVersionId = recipeVersionId,
            MinCertifiedStaff = minCertifiedStaff,
            Status = LaunchStatus.Live,
            LiveSince = now.ToUniversalTime(),
            CoverageMet = false,
        };
    }

    /// <summary>
    /// A drink is planned again for a branch that does not sell it: a branch
    /// that never got through the gate, or one where the drink was withdrawn.
    /// It prepares for the given version from the start.
    /// </summary>
    public void Replan(long recipeVersionId, int minCertifiedStaff)
    {
        if (IsOnMenu)
        {
            throw DomainException.RuleViolation(StateRule,
                $"A drink that is {Status.Code()} at a branch is not planned again.");
        }
        EnsureThreshold(minCertifiedStaff);
        RecipeVersionId = recipeVersionId;
        MinCertifiedStaff = minCertifiedStaff;
        Status = LaunchStatus.Preparing;
        CertifiedCount = 0;
        CoverageMet = false;
        LiveSince = null;
        ClearConfirmation();
    }

    /// <summary>
    /// The readiness checker. Stores the number of staff of the branch who
    /// hold a valid certificate on the bound version. PREPARING becomes READY
    /// once that number reaches the threshold, and READY is lost again if the
    /// number falls below it before the branch has gone live: READY means the
    /// threshold is met, not that it once was.
    /// </summary>
    public void RecomputeCoverage(int certifiedCount)
    {
        CertifiedCount = Math.Max(0, certifiedCount);
        CoverageMet = CertifiedCount >= MinCertifiedStaff;
        if (Status == LaunchStatus.Preparing && CoverageMet) Status = LaunchStatus.Ready;
        else if (Status == LaunchStatus.Ready && !CoverageMet)
        {
            Status = LaunchStatus.Preparing;
            ClearConfirmation();
        }
    }

    /// <summary>
    /// BR-45: the branch manager confirms that the branch is ready to sell the drink. The certified staff are
    /// counted by the caller at this moment; a branch below its threshold cannot confirm. The confirmation
    /// holds while the branch stays READY and is cleared when it falls back or the drink is planned again.
    /// </summary>
    public void ConfirmReadiness(long confirmedBy, int certifiedCount, DateTimeOffset now)
    {
        if (Status is not (LaunchStatus.Preparing or LaunchStatus.Ready))
        {
            throw DomainException.RuleViolation(StateRule,
                $"Readiness is confirmed before the drink opens; this one is {Status.Code()}.");
        }
        RecomputeCoverage(certifiedCount);
        if (!CoverageMet)
        {
            throw DomainException.RuleViolation("BR-45",
                $"The branch cannot confirm readiness: {CertifiedCount} of the {MinCertifiedStaff} certified staff it needs.",
                details: new ErrorDetail("certifiedCount", $"{CertifiedCount} is below {MinCertifiedStaff}"));
        }
        BranchConfirmedAt = now.ToUniversalTime();
        BranchConfirmedBy = confirmedBy;
    }

    /// <summary>
    /// The launch gate (BR-23) for a drink being launched on a version. The
    /// certified staff are counted by the caller at this moment. A branch
    /// that does not sell the drink goes READY to LIVE, and only from READY.
    /// A branch that sells another version of it moves to this one, and only
    /// if it is covered on this one: it does not start selling a version
    /// nobody there is certified on. Returns the version sold until now, when
    /// the branch moved from one.
    /// </summary>
    /// <param name="confirmationRequired">BR-45: the branch has a manager, who must have confirmed readiness.</param>
    public long? OpenForSale(long recipeVersionId, int minCertifiedStaff, int certifiedCount, DateTimeOffset now,
        bool confirmationRequired = false)
    {
        EnsureThreshold(minCertifiedStaff);
        if (IsSuspended) throw SuspendedNow();
        if (Status == LaunchStatus.Live)
        {
            if (RecipeVersionId == recipeVersionId)
            {
                throw DomainException.RuleViolation(StateRule, "The drink is already LIVE at this branch on this version.");
            }
            if (certifiedCount < minCertifiedStaff) throw NotReady(certifiedCount, minCertifiedStaff);

            var previous = RecipeVersionId;
            MinCertifiedStaff = minCertifiedStaff;
            MoveToVersion(recipeVersionId, certifiedCount);
            return previous;
        }

        if (RecipeVersionId != recipeVersionId || Status == LaunchStatus.Withdrawn) Replan(recipeVersionId, minCertifiedStaff);
        RecomputeCoverage(certifiedCount);
        GoLive(now, confirmationRequired);
        return null;
    }

    /// <summary>
    /// READY to LIVE. BR-23: a branch may not go from PREPARING straight to
    /// LIVE; the gate is the only path for a drink being launched.
    /// </summary>
    /// <param name="confirmationRequired">BR-45: READY also needs the branch manager's confirmation.</param>
    public void GoLive(DateTimeOffset now, bool confirmationRequired = false)
    {
        if (Status == LaunchStatus.Preparing) throw NotReady(CertifiedCount, MinCertifiedStaff);
        if (Status != LaunchStatus.Ready)
        {
            throw DomainException.RuleViolation(StateRule,
                $"A drink cannot go from {Status.Code()} to LIVE at a branch.");
        }
        if (confirmationRequired && BranchConfirmedAt is null)
        {
            throw DomainException.RuleViolation("BR-45",
                "The branch manager has not confirmed that the branch is ready to sell this drink.",
                details: new ErrorDetail("branchConfirmedAt", "is missing"));
        }
        Status = LaunchStatus.Live;
        LiveSince = now.ToUniversalTime();
    }

    /// <summary>LIVE or SUSPENDED to WITHDRAWN: the drink is discontinued at the branch.</summary>
    public void Withdraw()
    {
        if (!IsOnMenu)
        {
            throw DomainException.RuleViolation(StateRule,
                $"Only a LIVE or SUSPENDED drink can be withdrawn; this one is {Status.Code()}.");
        }
        Status = LaunchStatus.Withdrawn;
    }

    /// <summary>LIVE to SUSPENDED (BR-46): a critical item of a branch audit failed; the sale stops.</summary>
    public void Suspend()
    {
        if (!IsLive)
        {
            throw DomainException.RuleViolation(StateRule, $"Only a LIVE drink can be suspended; this one is {Status.Code()}.");
        }
        Status = LaunchStatus.Suspended;
    }

    /// <summary>SUSPENDED to LIVE (BR-46): the corrective action closed; the sale resumes.</summary>
    public void Resume()
    {
        if (!IsSuspended)
        {
            throw DomainException.RuleViolation(StateRule, $"Only a SUSPENDED drink can be resumed; this one is {Status.Code()}.");
        }
        Status = LaunchStatus.Live;
    }

    /// <summary>
    /// LIVE to LIVE: the bound version changes after a rollout. Coverage is
    /// recomputed for the new version and may fall to false.
    /// </summary>
    public void MoveToVersion(long recipeVersionId, int certifiedCountOnThatVersion)
    {
        RecipeVersionId = recipeVersionId;
        RecomputeCoverage(certifiedCountOnThatVersion);
    }

    /// <summary>
    /// BR-24: the version a sale on that trading day is attached to. A drink
    /// is on sale at a branch from the day it went live until the day it was
    /// withdrawn, and at no other time. The version is the one the branch
    /// sold on that day, which is not the present one if the branch has
    /// moved to another version since.
    /// </summary>
    public long VersionSoldOn(DateOnly tradingDate, IReadOnlyCollection<LaunchChange> history)
    {
        var liveFrom = LiveSince is { } since ? TradingCalendar.DateOf(since) : (DateOnly?)null;
        var withdrawnOn = history.Where(change => change.Kind == LaunchChangeKind.Withdrawn)
            .Select(change => (DateOnly?)TradingCalendar.DateOf(change.At)).Max();

        var onSale = Status switch
        {
            LaunchStatus.Live or LaunchStatus.Suspended => tradingDate >= liveFrom,
            // Without a record of when it was withdrawn, no day can be shown to lie before it.
            LaunchStatus.Withdrawn => tradingDate >= liveFrom && tradingDate <= withdrawnOn,
            _ => false,
        };
        if (!onSale) throw NotLiveOn(tradingDate);
        if (SuspendedOn(tradingDate, history)) throw SuspendedOnDay(tradingDate);

        // A move on day M applies from M on: an earlier day belongs to the version before it.
        var versionThen = history
            .Where(change => change.Kind == LaunchChangeKind.VersionMoved && change.PreviousVersionId is not null
                             && TradingCalendar.DateOf(change.At) > tradingDate)
            .OrderBy(change => change.At)
            .Select(change => change.PreviousVersionId)
            .FirstOrDefault() ?? RecipeVersionId;
        return versionThen ?? throw NotLiveOn(tradingDate);
    }

    /// <summary>The refusal of BR-24, also raised when a branch has no launch status for the drink at all.</summary>
    public static DomainException NotLiveOn(DateOnly tradingDate) =>
        DomainException.RuleViolation("BR-24",
            $"The drink was not live at this branch on {tradingDate:yyyy-MM-dd}. Sales can only be recorded for a day on which it was on sale there.",
            ErrorCodes.ImportBranchNotLive, new ErrorDetail("tradingDate", "the branch was not live for this drink on that day"));

    /// <summary>
    /// BR-46: whether the sale was suspended on that trading day. The day a drink is suspended and the day it
    /// resumes are selling days (part of the day was sold); the days between them are not.
    /// </summary>
    private static bool SuspendedOn(DateOnly tradingDate, IReadOnlyCollection<LaunchChange> history)
    {
        DateOnly? suspendedOn = null;
        foreach (var change in history.Where(c => c.Kind is LaunchChangeKind.Suspended or LaunchChangeKind.Resumed)
                     .OrderBy(c => c.At))
        {
            var day = TradingCalendar.DateOf(change.At);
            if (change.Kind == LaunchChangeKind.Suspended) suspendedOn ??= day;
            else if (suspendedOn is { } from)
            {
                if (tradingDate > from && tradingDate < day) return true;
                suspendedOn = null;
            }
        }
        return suspendedOn is { } still && tradingDate > still;
    }

    private static DomainException SuspendedOnDay(DateOnly tradingDate) =>
        DomainException.RuleViolation("BR-46",
            $"The sale of this drink was suspended at the branch on {tradingDate:yyyy-MM-dd} after a failed audit. No sale is recorded for that day.",
            ErrorCodes.ImportBranchNotLive, new ErrorDetail("tradingDate", "the sale was suspended on that day"));

    private static DomainException SuspendedNow() =>
        DomainException.RuleViolation("BR-46",
            "The sale of this drink is suspended at the branch until its corrective action closes.");

    private void ClearConfirmation()
    {
        BranchConfirmedAt = null;
        BranchConfirmedBy = null;
    }

    private static DomainException NotReady(int certifiedCount, int minCertifiedStaff) =>
        DomainException.RuleViolation("BR-23",
            $"This branch is not ready: {certifiedCount} of the {minCertifiedStaff} certified staff it needs.",
            details: new ErrorDetail("certifiedCount", $"{certifiedCount} is below {minCertifiedStaff}"));

    private static void EnsureThreshold(int minCertifiedStaff) =>
        new FieldErrors().Check(minCertifiedStaff >= 0, "minCertifiedStaff", "must not be negative").ThrowIfAny();
}
