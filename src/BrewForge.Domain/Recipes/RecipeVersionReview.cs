using BrewForge.Domain.Common;

namespace BrewForge.Domain.Recipes;

/// <summary>
/// One review of a VALIDATED version by an R&amp;D Manager (UC-09), kept so that the
/// R&amp;D Specialist can read which steps were rejected and why. Every round stays on
/// record; a version that goes back for repair and is reviewed again gets a new one.
/// </summary>
public sealed class RecipeVersionReview : INeverDeleted
{
    public const int MaxNoteLength = 1000;
    public const int MaxCommentLength = 500;

    private readonly List<RecipeStepReview> _steps = [];

    private RecipeVersionReview() { }

    public long Id { get; private set; }
    public long RecipeVersionId { get; private set; }
    public long ReviewerId { get; private set; }
    public ReviewOutcome Outcome { get; private set; }

    /// <summary>An optional remark on the version as a whole.</summary>
    public string? Note { get; private set; }
    public DateTimeOffset ReviewedAt { get; private set; }

    /// <summary>The decision on each step, in step order.</summary>
    public IReadOnlyList<RecipeStepReview> Steps => _steps;

    string INeverDeleted.RetentionRule => "BR-01";

    /// <summary>
    /// Reviews <paramref name="version"/> and records the review. The comments are checked
    /// first, so that a refused request changes nothing: a REJECT must say why, and no
    /// comment or note may be longer than its limit. The steps are captured as they were
    /// reviewed, before an EDIT changes their text.
    /// </summary>
    public static RecipeVersionReview Record(RecipeVersion version, IReadOnlyList<StepDecision> decisions,
        long reviewerId, string? note, DateTimeOffset now)
    {
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var errors = new FieldErrors().MaxLength("note", note, MaxNoteLength);
        for (var i = 0; i < decisions.Count; i++)
        {
            var comment = decisions[i].Comment?.Trim();
            if (decisions[i].Action == ReviewAction.Reject)
            {
                errors.RequiredMax($"decisions[{i}].comment", comment, MaxCommentLength);
            }
            else
            {
                errors.MaxLength($"decisions[{i}].comment", comment, MaxCommentLength);
            }
        }
        errors.ThrowIfAny();

        var asReviewed = version.Steps.ToDictionary(step => step.Id, step => (step.StepOrder, step.ActionText));
        var outcome = version.Review(decisions, reviewerId);

        var review = new RecipeVersionReview
        {
            RecipeVersionId = version.Id, ReviewerId = reviewerId, Outcome = outcome, Note = note, ReviewedAt = now,
        };
        foreach (var decision in decisions.OrderBy(d => asReviewed[d.StepId].StepOrder))
        {
            var (order, text) = asReviewed[decision.StepId];
            review._steps.Add(new RecipeStepReview(order, text, decision.Action,
                string.IsNullOrWhiteSpace(decision.Comment) ? null : decision.Comment.Trim()));
        }
        return review;
    }

    /// <summary>The steps the author has to look at again: rejected or edited by the reviewer.</summary>
    public int StepsToRevisit => _steps.Count(step => step.Action != ReviewAction.Accept);
}

/// <summary>The reviewer's decision on one step, with the step as it was when reviewed.</summary>
public sealed class RecipeStepReview
{
    private RecipeStepReview() { }

    internal RecipeStepReview(int stepOrder, string stepText, ReviewAction action, string? comment)
    {
        StepOrder = stepOrder;
        StepText = stepText;
        Action = action;
        Comment = comment;
    }

    public long Id { get; private set; }
    public long RecipeVersionReviewId { get; private set; }
    public int StepOrder { get; private set; }
    public string StepText { get; private set; } = null!;
    public ReviewAction Action { get; private set; }
    public string? Comment { get; private set; }
}
