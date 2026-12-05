using BrewForge.Domain.Common;
using BrewForge.Domain.Recipes;
using static BrewForge.Domain.Tests.Recipes.RecipeFixtures;

namespace BrewForge.Domain.Tests.Recipes;

/// <summary>UC-09 review comments: a rejected step says why, and each round keeps the steps as they were reviewed.</summary>
public sealed class RecipeVersionReviewTests
{
    private const long Manager = 9;
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private static long _nextId = 5000;

    private static RecipeVersion Validated()
    {
        var version = RecipeVersion.CreateDraft(12, 1, Author);
        version.ReplaceContent(
        [
            Step(1, "Brew the oolong", "TEA_BREWER", 480, [(Oolong, 18m, "g")]),
            Step(2, "Add the milk", seconds: 20, uses: [(Milk, 120m, "ml")], dependsOn: [1]),
        ], Author);
        foreach (var step in version.Steps) WithId(step, Interlocked.Increment(ref _nextId));
        version.Submit(version.Validate(Catalog()));
        return version;
    }

    [Fact]
    public void A_reject_without_a_comment_is_refused_before_anything_changes()
    {
        var version = Validated();
        var steps = version.OrderedSteps();

        var refused = Assert.Throws<DomainException>(() => RecipeVersionReview.Record(version,
        [
            new StepDecision(steps[0].Id, ReviewAction.Accept, null),
            new StepDecision(steps[1].Id, ReviewAction.Reject, null, "  "),
        ], Manager, null, Now));

        Assert.Contains(refused.Details, d => d.Field == "decisions[1].comment");
        Assert.Equal(VersionState.Validated, version.State);
    }

    [Fact]
    public void Comments_and_the_note_have_a_length_limit()
    {
        var version = Validated();
        var steps = version.OrderedSteps();

        var refused = Assert.Throws<DomainException>(() => RecipeVersionReview.Record(version,
        [
            new StepDecision(steps[0].Id, ReviewAction.Accept, null, new string('x', 501)),
            new StepDecision(steps[1].Id, ReviewAction.Accept, null),
        ], Manager, new string('n', 1001), Now));

        Assert.Contains(refused.Details, d => d.Field == "decisions[0].comment");
        Assert.Contains(refused.Details, d => d.Field == "note");
    }

    [Fact]
    public void A_rejection_records_each_step_in_order_with_its_comment()
    {
        var version = Validated();
        var steps = version.OrderedSteps();

        var review = RecipeVersionReview.Record(version,
        [
            new StepDecision(steps[1].Id, ReviewAction.Reject, null, " Say how much milk foam. "),
            new StepDecision(steps[0].Id, ReviewAction.Accept, null),
        ], Manager, "  Almost there.  ", Now);

        Assert.Equal(ReviewOutcome.Rejected, review.Outcome);
        Assert.Equal(VersionState.Rejected, version.State);
        Assert.Equal("Almost there.", review.Note);
        Assert.Equal(Manager, review.ReviewerId);
        Assert.Equal(Now, review.ReviewedAt);
        Assert.Equal([1, 2], review.Steps.Select(s => s.StepOrder));
        Assert.Null(review.Steps[0].Comment);
        Assert.Equal("Say how much milk foam.", review.Steps[1].Comment);
        Assert.Equal(1, review.StepsToRevisit);
    }

    [Fact]
    public void An_edit_keeps_the_step_text_as_it_was_reviewed()
    {
        var version = Validated();
        var steps = version.OrderedSteps();

        var review = RecipeVersionReview.Record(version,
        [
            new StepDecision(steps[0].Id, ReviewAction.Edit, "Brew the oolong for eight minutes", "Give the time."),
            new StepDecision(steps[1].Id, ReviewAction.Accept, null),
        ], Manager, null, Now);

        Assert.Equal(ReviewOutcome.Edited, review.Outcome);
        Assert.Equal("Brew the oolong", review.Steps[0].StepText);
        Assert.Equal("Brew the oolong for eight minutes", steps[0].ActionText);
        Assert.Equal(1, review.StepsToRevisit);
    }

    [Fact]
    public void Accepting_every_step_needs_no_comment()
    {
        var version = Validated();

        var review = RecipeVersionReview.Record(version,
            [.. version.Steps.Select(s => new StepDecision(s.Id, ReviewAction.Accept, null))], Manager, null, Now);

        Assert.Equal(ReviewOutcome.Accepted, review.Outcome);
        Assert.Equal(0, review.StepsToRevisit);
    }
}
