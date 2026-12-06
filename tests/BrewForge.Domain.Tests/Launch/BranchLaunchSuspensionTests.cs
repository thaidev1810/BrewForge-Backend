using BrewForge.Domain.Common;
using BrewForge.Domain.Launch;

namespace BrewForge.Domain.Tests.Launch;

/// <summary>
/// G-13 of Review 2 on the launch status of a drink at a branch: the readiness confirmation of the branch
/// manager (BR-45, F-15, TC-15-xx) and the suspension of a sale after a failed critical audit item
/// (BR-46, F-16, TC-16-xx, TC-STM07-xx).
/// </summary>
public sealed class BranchLaunchSuspensionTests
{
    private const long Branch = 7;
    private const long Recipe = 12;
    private const long Version = 310;
    private const long Manager = 41;

    /// <summary>06:00 in Vietnam on 7 September 2026.</summary>
    private static readonly DateTimeOffset WentLive = new(2026, 9, 6, 23, 0, 0, TimeSpan.Zero);

    private static BranchLaunchStatus Planned(int certified = 0)
    {
        var launch = BranchLaunchStatus.Plan(Branch, Recipe, Version, minCertifiedStaff: 2);
        launch.RecomputeCoverage(certified);
        return launch;
    }

    private static BranchLaunchStatus Live()
    {
        var launch = Planned(certified: 2);
        launch.GoLive(WentLive);
        return launch;
    }

    private static DateTimeOffset VietnamDay(int day, int hour = 10) =>
        new DateTimeOffset(2026, 9, day, hour, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();

    private static string? RuleOf(Action action) => Assert.Throws<DomainException>(action).Rule;

    // ------------------------------------------------------------ BR-45 readiness confirmation (F-15)

    [Fact]
    public void TC_15_01_A_branch_below_its_certified_staff_cannot_confirm_readiness()
    {
        var launch = Planned(certified: 1);

        Assert.Equal("BR-45", RuleOf(() => launch.ConfirmReadiness(Manager, certifiedCount: 1, WentLive)));
        Assert.Null(launch.BranchConfirmedAt);
        Assert.Equal(LaunchStatus.Preparing, launch.Status);
    }

    [Fact]
    public void TC_15_02_A_covered_branch_confirms_and_the_confirmation_records_who_and_when()
    {
        var launch = Planned();

        launch.ConfirmReadiness(Manager, certifiedCount: 2, WentLive);

        Assert.Equal(LaunchStatus.Ready, launch.Status);
        Assert.Equal(Manager, launch.BranchConfirmedBy);
        Assert.Equal(WentLive, launch.BranchConfirmedAt);
    }

    [Fact]
    public void TC_15_03_Without_the_confirmation_a_managed_branch_does_not_open_and_with_it_it_does()
    {
        var launch = Planned(certified: 2);

        Assert.Equal("BR-45", RuleOf(() => launch.GoLive(WentLive, confirmationRequired: true)));
        Assert.Equal(LaunchStatus.Ready, launch.Status);

        launch.ConfirmReadiness(Manager, 2, WentLive);
        launch.GoLive(WentLive, confirmationRequired: true);
        Assert.Equal(LaunchStatus.Live, launch.Status);
    }

    [Fact]
    public void TC_15_04_The_confirmation_is_lost_when_the_branch_falls_back_below_its_threshold_or_is_planned_again()
    {
        var launch = Planned();
        launch.ConfirmReadiness(Manager, 2, WentLive);

        launch.RecomputeCoverage(1);
        Assert.Equal(LaunchStatus.Preparing, launch.Status);
        Assert.Null(launch.BranchConfirmedAt);

        launch.ConfirmReadiness(Manager, 2, WentLive);
        launch.Replan(Version + 1, 2);
        Assert.Null(launch.BranchConfirmedBy);
    }

    [Fact]
    public void A_drink_already_on_the_menu_is_not_confirmed_again()
    {
        var launch = Live();

        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => launch.ConfirmReadiness(Manager, 2, WentLive)));
    }

    // ------------------------------------------------------------ BR-46 suspension (F-16, STM-07)

    [Fact]
    public void TC_STM07_01_LIVE_goes_to_SUSPENDED_and_back_to_LIVE()
    {
        var launch = Live();

        launch.Suspend();
        Assert.Equal(LaunchStatus.Suspended, launch.Status);
        Assert.True(launch.IsOnMenu);
        Assert.False(launch.IsLive);

        launch.Resume();
        Assert.Equal(LaunchStatus.Live, launch.Status);
    }

    [Fact]
    public void TC_STM07_02_Only_a_LIVE_drink_is_suspended_and_only_a_SUSPENDED_one_resumed()
    {
        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => Planned(2).Suspend()));
        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => Live().Resume()));

        var suspended = Live();
        suspended.Suspend();
        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => suspended.Suspend()));
    }

    [Fact]
    public void TC_STM07_03_A_suspended_drink_can_still_be_withdrawn()
    {
        var launch = Live();
        launch.Suspend();

        launch.Withdraw();

        Assert.Equal(LaunchStatus.Withdrawn, launch.Status);
        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => launch.Withdraw()));
    }

    [Fact]
    public void TC_16_01_A_suspended_drink_is_neither_planned_again_nor_opened_on_another_version()
    {
        var launch = Live();
        launch.Suspend();

        Assert.Equal(BranchLaunchStatus.StateRule, RuleOf(() => launch.Replan(Version + 1, 2)));
        Assert.Equal("BR-46", RuleOf(() => launch.OpenForSale(Version + 1, 2, certifiedCount: 3, WentLive)));
        Assert.Equal(Version, launch.RecipeVersionId);
    }

    [Fact]
    public void TC_16_02_No_sale_is_recorded_for_a_day_after_the_suspension_but_the_days_before_still_can_be()
    {
        var launch = Live();
        launch.Suspend();
        IReadOnlyCollection<LaunchChange> history = [new(LaunchChangeKind.Suspended, VietnamDay(15))];

        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 14), history));
        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 15), history)); // part of the day was sold
        Assert.Equal("BR-46", RuleOf(() => launch.VersionSoldOn(new DateOnly(2026, 9, 16), history)));
    }

    [Fact]
    public void TC_16_03_After_the_sale_resumes_the_days_it_was_suspended_stay_closed_and_the_rest_open()
    {
        var launch = Live();
        launch.Suspend();
        launch.Resume();
        IReadOnlyCollection<LaunchChange> history =
        [
            new(LaunchChangeKind.Suspended, VietnamDay(15)),
            new(LaunchChangeKind.Resumed, VietnamDay(18)),
        ];

        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 15), history));
        Assert.Equal("BR-46", RuleOf(() => launch.VersionSoldOn(new DateOnly(2026, 9, 16), history)));
        Assert.Equal("BR-46", RuleOf(() => launch.VersionSoldOn(new DateOnly(2026, 9, 17), history)));
        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 18), history));
        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 25), history));
    }

    [Fact]
    public void TC_16_04_A_drink_withdrawn_while_suspended_takes_no_sale_after_the_suspension()
    {
        var launch = Live();
        launch.Suspend();
        launch.Withdraw();
        IReadOnlyCollection<LaunchChange> history =
        [
            new(LaunchChangeKind.Suspended, VietnamDay(15)),
            new(LaunchChangeKind.Withdrawn, VietnamDay(20)),
        ];

        Assert.Equal(Version, launch.VersionSoldOn(new DateOnly(2026, 9, 10), history));
        Assert.Equal("BR-46", RuleOf(() => launch.VersionSoldOn(new DateOnly(2026, 9, 19), history)));
        Assert.Equal("BR-24", RuleOf(() => launch.VersionSoldOn(new DateOnly(2026, 9, 21), history)));
    }
}
