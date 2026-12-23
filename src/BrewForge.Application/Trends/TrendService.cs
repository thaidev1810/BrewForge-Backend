using System.Text;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Intelligence;
using BrewForge.Application.Recipes;
using BrewForge.Domain.Common;
using BrewForge.Domain.MasterData;
using BrewForge.Domain.Recipes;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Trends;

/// <summary>
/// Pulls what is trending (the chain's own sales, the season, and outside searches), scores the drink
/// ideas against it, and turns a chosen idea into a draft recipe.
/// </summary>
public sealed class TrendService(
    IBrewForgeDbContext db,
    ITrendFeed feed,
    RecipeService recipes,
    TimeProvider clock)
{
    public const int WindowDays = 14;

    /// <summary>Words that make an outside trend about drinks, on top of the ideas' own keywords.</summary>
    private static readonly string[] DrinkWords =
    [
        "trà", "cà phê", "cafe", "coffee", "tea", "matcha", "trà sữa", "đồ uống", "nước uống", "latte",
        "phê la", "highlands", "starbucks", "katinat", "cộng cà phê", "bubble tea", "cold brew", "sinh tố",
        "espresso", "americano", "cappuccino", "bạc xỉu", "ô long", "oolong", "trà đào", "trà vải",
        "trà chanh", "trân châu", "kem muối", "cà phê muối", "sữa tươi", "đá xay", "milk tea",
    ];

    /// <summary>Generic seasonal/descriptive words that should NOT classify a non-F&B headline as a drink trend.</summary>
    private static readonly HashSet<string> NonSpecificWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "hoa", "tết", "xuân", "hè", "thu", "đông", "nóng", "ấm", "mát", "khói", "giải nhiệt", "đỏ", "quà tết", "lạnh",
    };

    /// <summary>Sports/entertainment noise terms that should never appear in drink-related trends.</summary>
    private static readonly string[] NoiseWords =
    [
        "đấu với", "bóng đá", "trận đấu", "nhận định bóng đá", "phim", "u17", "u23", "world cup",
        "ngoại hạng", "la liga", "serie a", "bundesliga", "champions league", "tỷ số", "ghi bàn", "hlv",
    ];

    public async Task<TrendOverviewDto> GetOverviewAsync(DateOnly? date, string? season,
        CancellationToken cancellationToken)
    {
        var today = date ?? DateOnly.FromDateTime(clock.GetUtcNow().AddHours(7).Date);
        var focus = SeasonCalendar.Find(season);
        if (!string.IsNullOrWhiteSpace(season) && focus is null)
        {
            throw DomainException.Validation("Unknown season.",
                new ErrorDetail("season", $"must be one of {string.Join(", ", SeasonCalendar.All.Select(s => s.Code))}"));
        }

        var current = SeasonCalendar.For(today);
        var next = SeasonCalendar.Next(today);

        var (windowEnd, recipeTrends, ingredientTrends) = await SalesTrendsAsync(cancellationToken);
        var external = await ExternalAsync(cancellationToken);
        var suggestions = await SuggestAsync(focus is null ? current : [focus], external, ingredientTrends,
            cancellationToken);

        return new TrendOverviewDto(
            today,
            [.. current.Select(ToDto)],
            ToDto(next),
            focus is null ? null : ToDto(focus),
            windowEnd,
            WindowDays,
            [.. recipeTrends.Where(t => t.CupsNow > t.CupsBefore).OrderByDescending(t => t.GrowthPct ?? double.MaxValue).Take(6)],
            [.. recipeTrends.Where(t => t.CupsNow < t.CupsBefore).OrderBy(t => t.GrowthPct).Take(6)],
            [.. ingredientTrends.OrderByDescending(t => t.GrowthPct ?? double.MaxValue).Take(10)],
            external,
            suggestions);
    }

    /// <summary>
    /// Puts a suggestion into the system as a NEW recipe with a DRAFT version holding its steps, so the
    /// R&amp;D specialist validates and submits it like any other recipe.
    /// </summary>
    public async Task<TrendDraftResultDto> CreateDraftAsync(string key, CancellationToken cancellationToken)
    {
        var idea = RecipeIdeas.Find(key) ?? throw DomainException.NotFound("Suggestion", key);
        var code = DraftCode(idea);

        var missing = await MissingIngredientsAsync(idea, cancellationToken);
        if (missing.Count > 0)
        {
            throw DomainException.RuleViolation("TREND-01",
                $"The catalogue has no active {string.Join(", ", missing)}; add them before drafting this recipe.",
                details: new ErrorDetail("ingredients", string.Join(", ", missing)));
        }

        var recipe = await recipes.CreateAsync(
            new CreateRecipeRequest(code, idea.Name, idea.Category, RecipeOrigin.New), cancellationToken);
        var version = await recipes.CreateVersionAsync(recipe.Id, null, cancellationToken);
        var content = new RecipeContentRequest(
        [
            .. idea.Steps.Select((step, index) => new StepRequest(
                index + 1,
                step.Action,
                step.Equipment,
                step.Gate,
                step.Seconds,
                [.. step.Uses.Select(u => new StepIngredientRequest(null, u.Code, u.Quantity, u.Unit))],
                index == 0 ? [] : [new StepDependencyRequest(index, null, DependencyType.FinishToStart)])),
        ]);
        var filled = await recipes.UpdateVersionAsync(version.Id, content, cancellationToken);
        return new TrendDraftResultDto(recipe.Id, recipe.RecipeCode, filled.Id, filled.VersionNo, filled.Steps.Count);
    }

    /// <summary>The recipe code a suggestion is drafted under, so drafting it twice is refused as a duplicate.</summary>
    public static string DraftCode(RecipeIdea idea)
    {
        var code = "TR-" + idea.Key;
        return code.Length <= 24 ? code : code[..24];
    }

    private async Task<(DateOnly? End, List<SalesTrendDto> Recipes, List<IngredientTrendDto> Ingredients)>
        SalesTrendsAsync(CancellationToken cancellationToken)
    {
        var end = await db.SalesRecords.AsNoTracking().MaxAsync(s => (DateOnly?)s.TradingDate, cancellationToken);
        if (end is null) return (null, [], []);

        var nowFrom = end.Value.AddDays(-(WindowDays - 1));
        var beforeFrom = nowFrom.AddDays(-WindowDays);
        var rows = await db.SalesRecords.AsNoTracking()
            .Where(s => s.TradingDate >= beforeFrom && s.TradingDate <= end)
            .GroupBy(s => s.RecipeId)
            .Select(g => new
            {
                RecipeId = g.Key,
                Now = g.Where(s => s.TradingDate >= nowFrom).Sum(s => s.CupsSold),
                Before = g.Where(s => s.TradingDate < nowFrom).Sum(s => s.CupsSold),
            })
            .ToListAsync(cancellationToken);

        var ids = rows.Select(r => r.RecipeId).ToList();
        var names = await db.Recipes.AsNoTracking().Where(r => ids.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => (r.RecipeCode, r.Name), cancellationToken);
        var recipeTrends = rows.Where(r => names.ContainsKey(r.RecipeId))
            .Select(r => new SalesTrendDto(r.RecipeId, names[r.RecipeId].RecipeCode, names[r.RecipeId].Name, r.Now,
                r.Before, Growth(r.Now, r.Before)))
            .ToList();

        // Cups that used each ingredient: every drink sold counts once for each ingredient of its released recipe.
        var uses = await db.RecipeVersions.AsNoTracking()
            .Where(v => ids.Contains(v.RecipeId) && v.State == VersionState.Released)
            .SelectMany(v => v.Steps.SelectMany(s => s.Ingredients.Select(i => new { v.RecipeId, i.IngredientId })))
            .Distinct()
            .ToListAsync(cancellationToken);
        var ingredientIds = uses.Select(u => u.IngredientId).Distinct().ToList();
        var ingredients = await db.Ingredients.AsNoTracking().Where(i => ingredientIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);
        var byRecipe = rows.ToDictionary(r => r.RecipeId);
        var ingredientTrends = uses
            .Where(u => ingredients.ContainsKey(u.IngredientId)
                && !ForecastIngredients.IsIceOrWater(ingredients[u.IngredientId].IngredientCode))
            .GroupBy(u => u.IngredientId)
            .Select(g =>
            {
                var now = g.Sum(u => byRecipe[u.RecipeId].Now);
                var before = g.Sum(u => byRecipe[u.RecipeId].Before);
                var ingredient = ingredients[g.Key];
                return new IngredientTrendDto(ingredient.IngredientCode, ingredient.Name, now, before, Growth(now, before));
            })
            .ToList();

        return (end, recipeTrends, ingredientTrends);
    }

    private async Task<ExternalTrendsDto> ExternalAsync(CancellationToken cancellationToken)
    {
        var batch = await feed.GetAsync(cancellationToken);
        var vocabulary = RecipeIdeas.All.SelectMany(i => i.Keywords)
            .Where(w => !NonSpecificWords.Contains(w.Trim()))
            .Concat(DrinkWords)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = batch.Items.DistinctBy(item => Normalize(item.Title)).Select(item =>
        {
            var text = string.Join(" ", [item.Title, .. item.RelatedHeadlines]);
            var isNoise = NoiseWords.Any(nw => Mentions(text, nw));
            var matched = isNoise ? new List<string>() : vocabulary.Where(word => Mentions(text, word)).ToList();
            return new ExternalTrendDto(item.Title, item.Source, item.ApproxTraffic, item.PublishedAt, item.Link,
                matched, [.. item.RelatedHeadlines.Take(3)]);
        }).ToList();

        return new ExternalTrendsDto(batch.Sources, batch.Reachable, batch.FetchedAt, items.Count,
            [.. items.Where(i => i.Matched.Count > 0)],
            [.. items.Where(i => i.Matched.Count == 0 && i.ApproxTraffic is not null).Take(12)]);
    }

    private async Task<IReadOnlyList<RecipeSuggestionDto>> SuggestAsync(IReadOnlyList<Season> seasons,
        ExternalTrendsDto external, IReadOnlyList<IngredientTrendDto> ingredientTrends,
        CancellationToken cancellationToken)
    {
        var codes = RecipeIdeas.All.SelectMany(i => i.Ingredients.Select(u => u.Code)).Distinct().ToList();
        var catalog = await db.Ingredients.AsNoTracking()
            .Where(i => codes.Contains(i.IngredientCode) && i.Status == CatalogStatus.Active)
            .ToDictionaryAsync(i => i.IngredientCode, cancellationToken);
        var draftCodes = RecipeIdeas.All.Select(DraftCode).ToList();
        var drafted = await db.Recipes.AsNoTracking().Where(r => draftCodes.Contains(r.RecipeCode))
            .ToDictionaryAsync(r => r.RecipeCode, r => r.Id, cancellationToken);
        var existingNames = (await db.Recipes.AsNoTracking().Select(r => r.Name).ToListAsync(cancellationToken))
            .Select(Normalize).ToHashSet();

        var costs = IntelligenceService.IngredientUnitCostsVnd();
        var overhead = IntelligenceService.PerCupOverheadVnd();
        var laborPerSecond = IntelligenceService.LaborCostPerActiveSecondVnd();
        var trendWords = external.DrinkRelated.SelectMany(t => t.Matched).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var risingIngredients = ingredientTrends.Where(t => t.GrowthPct is null or >= 10).Select(t => t.Code).ToHashSet();
        var seasonCodes = seasons.Select(s => s.Code).ToHashSet();

        return
        [
            .. RecipeIdeas.All.Select(idea =>
            {
                var parts = new List<ScorePartDto>();
                var inSeason = idea.Seasons.Where(seasonCodes.Contains).ToList();
                parts.Add(inSeason.Count > 0
                    ? new ScorePartDto(Lang.T("Đúng mùa", "In season"), 40, Lang.T("Hợp mùa ", "Fits ") + string.Join(", ", seasons.Where(s => inSeason.Contains(s.Code)).Select(s => SeasonCalendar.Localized(s).Name)))
                    : new ScorePartDto(Lang.T("Đúng mùa", "In season"), 0, Lang.T("Món cho mùa ", "Made for ") + string.Join(", ", idea.Seasons.Select(c => SeasonCalendar.Find(c) is { } found ? SeasonCalendar.Localized(found).Name : c))));

                var searched = idea.Keywords.Where(trendWords.Contains).ToList();
                parts.Add(new ScorePartDto(Lang.T("Xu hướng tìm kiếm", "Search trend"), Math.Min(30, searched.Count * 15),
                    searched.Count > 0
                        ? Lang.T("Đang được tìm/nhắc tới: ", "Being searched/mentioned: ") + string.Join(", ", searched)
                        : external.Reachable ? Lang.T("Không trùng từ khóa đang hot", "No match with hot keywords") : Lang.T("Chưa đọc được nguồn xu hướng bên ngoài", "External trend sources could not be read")));

                var rising = idea.Ingredients.Select(u => u.Code).Distinct().Where(risingIngredients.Contains).ToList();
                parts.Add(new ScorePartDto(Lang.T("Nguyên liệu bán chạy", "Rising ingredients"), Math.Min(20, rising.Count * 10),
                    rising.Count > 0
                        ? Lang.T("Món có {0} đang tăng doanh số", "Uses {0}, rising in sales").Replace("{0}", string.Join(", ", rising.Select(c => catalog.TryGetValue(c, out var i) ? i.Name : c)))
                        : Lang.T("Nguyên liệu chưa có tín hiệu tăng trong doanh số", "No ingredient is rising in sales yet")));

                var isNew = !existingNames.Contains(Normalize(idea.Name));
                parts.Add(new ScorePartDto(Lang.T("Món mới", "New item"), isNew ? 10 : 0, isNew ? Lang.T("Chưa có trên menu", "Not on the menu yet") : Lang.T("Đã có món trùng tên", "A drink with this name exists")));

                var lines = idea.Ingredients.Select(u =>
                {
                    decimal? cost = costs.TryGetValue(u.Code, out var unit) ? Math.Round(unit * u.Quantity, 0) : null;
                    return (u, cost);
                }).ToList();
                var ingredientCost = lines.Sum(l => l.cost ?? 0m);
                var labor = idea.Steps.Sum(s => s.Seconds is > 120 ? 30 : s.Seconds) * laborPerSecond;
                var estimated = Math.Round(ingredientCost + overhead + labor, 0);
                var complete = lines.All(l => l.cost is not null);
                double? margin = idea.SuggestedPriceVnd > 0
                    ? Math.Round((double)((idea.SuggestedPriceVnd - estimated) / idea.SuggestedPriceVnd) * 100, 1)
                    : null;
                var marginPoints = complete && margin >= 60 ? 10 : 0;
                parts.Add(new ScorePartDto(Lang.T("Biên lợi nhuận", "Margin"), marginPoints,
                    complete
                        ? Lang.T($"Biên ước tính {margin:0.#}% với giá {idea.SuggestedPriceVnd:N0} đ", $"Estimated margin {margin:0.#}% at {idea.SuggestedPriceVnd:N0} đ")
                        : Lang.T("Một số nguyên liệu chưa có giá trong mô hình chi phí, biên chỉ là ước tính một phần", "Some ingredients have no cost yet, so the margin is a partial estimate")));

                var missing = idea.Ingredients.Select(u => u.Code).Distinct().Where(c => !catalog.ContainsKey(c)).ToList();
                var code = DraftCode(idea);
                var order = 0;
                var english = Lang.IsEnglish && RecipeIdeas.English.TryGetValue(idea.Key, out var en) ? en : ((string, string)?)null;
                return new RecipeSuggestionDto(
                    idea.Key,
                    english?.Item1 ?? idea.Name,
                    idea.Category.Code(),
                    idea.Hot,
                    idea.Seasons,
                    english?.Item2 ?? idea.Pitch,
                    parts.Sum(p => p.Points),
                    parts,
                    idea.SuggestedPriceVnd,
                    estimated,
                    complete,
                    margin,
                    missing.Count == 0,
                    missing,
                    code,
                    drafted.TryGetValue(code, out var recipeId) ? recipeId : null,
                    [
                        .. idea.Steps.Select(step => new SuggestionStepDto(++order, step.Action, step.Equipment, step.Gate,
                            step.Seconds,
                            [
                                .. step.Uses.Select(u => new SuggestionIngredientDto(u.Code,
                                    catalog.TryGetValue(u.Code, out var i) ? i.Name : null, u.Quantity, u.Unit,
                                    catalog.ContainsKey(u.Code),
                                    costs.TryGetValue(u.Code, out var unit) ? Math.Round(unit * u.Quantity, 0) : null)),
                            ])),
                    ]);
            })
            .OrderByDescending(s => s.Available)
            .ThenByDescending(s => s.Score)
            .ThenBy(s => s.Name, StringComparer.Ordinal),
        ];
    }

    private async Task<List<string>> MissingIngredientsAsync(RecipeIdea idea, CancellationToken cancellationToken)
    {
        var codes = idea.Ingredients.Select(u => u.Code).Distinct().ToList();
        var present = await db.Ingredients.AsNoTracking()
            .Where(i => codes.Contains(i.IngredientCode) && i.Status == CatalogStatus.Active)
            .Select(i => i.IngredientCode)
            .ToListAsync(cancellationToken);
        return [.. codes.Except(present)];
    }

    private static double? Growth(int now, int before) =>
        before == 0 ? (now == 0 ? 0 : null) : Math.Round((now - before) * 100.0 / before, 1);

    private static SeasonDto ToDto(Season season)
    {
        var s = SeasonCalendar.Localized(season);
        return new(s.Code, s.Name, s.Weather, s.Leaning, s.Keywords);
    }

    /// <summary>Vietnamese letters with their accents taken off. Works without ICU (invariant globalization).</summary>
    private static readonly Dictionary<char, char> Plain = new()
    {
        ['à'] = 'a', ['á'] = 'a', ['ạ'] = 'a', ['ả'] = 'a', ['ã'] = 'a', ['â'] = 'a', ['ầ'] = 'a', ['ấ'] = 'a', ['ậ'] = 'a', ['ẩ'] = 'a', ['ẫ'] = 'a', ['ă'] = 'a', ['ằ'] = 'a', ['ắ'] = 'a', ['ặ'] = 'a', ['ẳ'] = 'a', ['ẵ'] = 'a', ['è'] = 'e', ['é'] = 'e', ['ẹ'] = 'e', ['ẻ'] = 'e', ['ẽ'] = 'e', ['ê'] = 'e', ['ề'] = 'e', ['ế'] = 'e', ['ệ'] = 'e', ['ể'] = 'e', ['ễ'] = 'e', ['ì'] = 'i', ['í'] = 'i', ['ị'] = 'i', ['ỉ'] = 'i', ['ĩ'] = 'i', ['ò'] = 'o', ['ó'] = 'o', ['ọ'] = 'o', ['ỏ'] = 'o', ['õ'] = 'o', ['ô'] = 'o', ['ồ'] = 'o', ['ố'] = 'o', ['ộ'] = 'o', ['ổ'] = 'o', ['ỗ'] = 'o', ['ơ'] = 'o', ['ờ'] = 'o', ['ớ'] = 'o', ['ợ'] = 'o', ['ở'] = 'o', ['ỡ'] = 'o', ['ù'] = 'u', ['ú'] = 'u', ['ụ'] = 'u', ['ủ'] = 'u', ['ũ'] = 'u', ['ư'] = 'u', ['ừ'] = 'u', ['ứ'] = 'u', ['ự'] = 'u', ['ử'] = 'u', ['ữ'] = 'u', ['ỳ'] = 'y', ['ý'] = 'y', ['ỵ'] = 'y', ['ỷ'] = 'y', ['ỹ'] = 'y', ['đ'] = 'd', 
    };

    /// <summary>Lower case, no Vietnamese accents, punctuation turned into spaces, padded with spaces.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length + 2).Append(' ');
        foreach (var raw in text.ToLowerInvariant())
        {
            var c = Plain.TryGetValue(raw, out var plain) ? plain : raw;
            builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return builder.Append(' ').ToString();
    }

    /// <summary>Lower case, punctuation turned into spaces, accents kept, padded with spaces.</summary>
    private static string Words(string text)
    {
        var builder = new StringBuilder(text.Length + 2).Append(' ');
        foreach (var c in text.ToLowerInvariant()) builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return builder.Append(' ').ToString();
    }

    /// <summary>
    /// Whether <paramref name="text"/> mentions <paramref name="word"/>. Without its accents a single
    /// Vietnamese word means many things ("đào" and "dao động"), so a one-word keyword with accents must
    /// match with its accents. A keyword of several words, or one with no accents, may match without them,
    /// since searches are often typed that way ("ca phe muoi").
    /// </summary>
    public static bool Mentions(string text, string word)
    {
        if (Words(text).Contains(Words(word), StringComparison.Ordinal)) return true;
        var plain = Normalize(word);
        var hasAccents = plain != Words(word);
        var severalWords = word.Trim().Contains(' ', StringComparison.Ordinal);
        return (!hasAccents || severalWords) && Normalize(text).Contains(plain, StringComparison.Ordinal);
    }
}
