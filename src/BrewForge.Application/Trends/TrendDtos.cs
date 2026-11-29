namespace BrewForge.Application.Trends;

public sealed record SeasonDto(string Code, string Name, string Weather, string Leaning, IReadOnlyList<string> Keywords);

/// <summary>A drink whose sales moved between the two windows. <c>GrowthPct</c> is null when it sold nothing before.</summary>
public sealed record SalesTrendDto(long RecipeId, string RecipeCode, string Name, int CupsNow, int CupsBefore,
    double? GrowthPct);

public sealed record IngredientTrendDto(string Code, string Name, int CupsNow, int CupsBefore, double? GrowthPct);

/// <summary>A trending search; <c>Matched</c> are the drink keywords found in it or its headlines.</summary>
public sealed record ExternalTrendDto(string Title, string Source, string? ApproxTraffic, DateTimeOffset? PublishedAt,
    string? Link, IReadOnlyList<string> Matched, IReadOnlyList<string> Headlines);

public sealed record ExternalTrendsDto(IReadOnlyList<string> Sources, bool Reachable, DateTimeOffset FetchedAt,
    int TotalItems, IReadOnlyList<ExternalTrendDto> DrinkRelated, IReadOnlyList<ExternalTrendDto> Others);

public sealed record SuggestionIngredientDto(string Code, string? Name, decimal Quantity, string Unit,
    bool InCatalog, decimal? CostVnd);

public sealed record SuggestionStepDto(int StepOrder, string Action, string? Equipment, string? Gate, int Seconds,
    IReadOnlyList<SuggestionIngredientDto> Ingredients);

/// <summary>One part of a suggestion's score, and why it was given.</summary>
public sealed record ScorePartDto(string Label, int Points, string Reason);

/// <summary>
/// A suggested drink. <c>EstimatedCostVnd</c> counts only ingredients the cost model has a price for;
/// <c>CostComplete</c> says whether that is all of them. <c>ExistingRecipeId</c> is set once the idea has
/// been put into the system.
/// </summary>
public sealed record RecipeSuggestionDto(
    string Key,
    string Name,
    string Category,
    bool Hot,
    IReadOnlyList<string> Seasons,
    string Pitch,
    int Score,
    IReadOnlyList<ScorePartDto> ScoreParts,
    decimal SuggestedPriceVnd,
    decimal EstimatedCostVnd,
    bool CostComplete,
    double? EstimatedMarginPct,
    bool Available,
    IReadOnlyList<string> MissingIngredients,
    string DraftRecipeCode,
    long? ExistingRecipeId,
    IReadOnlyList<SuggestionStepDto> Steps);

public sealed record TrendOverviewDto(
    DateOnly Date,
    IReadOnlyList<SeasonDto> CurrentSeasons,
    SeasonDto NextSeason,
    SeasonDto? FocusSeason,
    DateOnly? SalesWindowEnd,
    int SalesWindowDays,
    IReadOnlyList<SalesTrendDto> Rising,
    IReadOnlyList<SalesTrendDto> Falling,
    IReadOnlyList<IngredientTrendDto> IngredientTrends,
    ExternalTrendsDto External,
    IReadOnlyList<RecipeSuggestionDto> Suggestions);

/// <summary>The draft recipe a suggestion became.</summary>
public sealed record TrendDraftResultDto(long RecipeId, string RecipeCode, long VersionId, int VersionNo, int Steps);
