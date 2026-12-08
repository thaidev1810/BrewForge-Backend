using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Trends;

namespace BrewForge.Api.Tests.Slice11;

[Collection(ApiCollection.Name)]
public sealed class TrendsAndFormulasTests(BrewForgeApiFactory factory)
{
    private const string Trends = "/api/v1/trends";

    [Fact]
    public async Task Season_and_searches_raise_the_matching_ideas_and_say_why()
    {
        factory.Trends.Items =
        [
            new ExternalTrend("cà phê muối", "trends.test", "20000+", DateTimeOffset.UtcNow, null,
                ["Cà phê muối gây sốt giới trẻ"]),
            new ExternalTrend("bóng đá", "trends.test", "500000+", DateTimeOffset.UtcNow, null, []),
        ];
        try
        {
            using var manager = await factory.ClientForAsync(TestUsers.RdManager);
            var overview = await (await manager.GetAsync($"{Trends}?season=WINTER&date=2026-12-10"))
                .ShouldBeAsync(HttpStatusCode.OK);

            Assert.Equal("WINTER", overview.GetProperty("currentSeasons")[0].GetProperty("code").GetString());
            var external = overview.GetProperty("external");
            Assert.True(external.GetProperty("reachable").GetBoolean());
            var drink = Assert.Single(external.GetProperty("drinkRelated").EnumerateArray());
            Assert.Contains("cà phê muối", drink.GetProperty("matched").EnumerateArray().Select(m => m.GetString()));
            Assert.Single(external.GetProperty("others").EnumerateArray());

            var suggestions = overview.GetProperty("suggestions").EnumerateArray().ToList();
            Assert.Equal(RecipeIdeas.All.Count, suggestions.Count);
            var coffee = suggestions.Single(s => s.GetProperty("key").GetString() == "CA-PHE-KEM");
            var parts = coffee.GetProperty("scoreParts").EnumerateArray()
                .ToDictionary(p => p.GetProperty("label").GetString()!, p => p.GetProperty("points").GetInt32());
            Assert.Equal(40, parts["Đúng mùa"]);
            Assert.Equal(15, parts["Xu hướng tìm kiếm"]);
            Assert.Equal(parts.Values.Sum(), coffee.GetProperty("score").GetInt32());
            Assert.True(coffee.GetProperty("available").GetBoolean());
            Assert.True(coffee.GetProperty("costComplete").GetBoolean());

            // Available ideas come first; among them the highest score.
            var available = suggestions.TakeWhile(s => s.GetProperty("available").GetBoolean()).ToList();
            Assert.Equal(available.OrderByDescending(s => s.GetProperty("score").GetInt32()).Select(s => s.GetProperty("key").GetString()),
                available.Select(s => s.GetProperty("key").GetString()));

            // An idea that needs ingredients the catalogue lacks says which.
            var missing = suggestions.First(s => !s.GetProperty("available").GetBoolean());
            Assert.NotEmpty(missing.GetProperty("missingIngredients").EnumerateArray());
        }
        finally
        {
            factory.Trends.Items = null;
        }
    }

    [Fact]
    public async Task A_suggestion_becomes_a_draft_recipe_once_and_only_for_rd_specialists()
    {
        using var specialist = await factory.ClientForAsync(TestUsers.RdSpecialist);
        using var manager = await factory.ClientForAsync(TestUsers.RdManager);

        await (await manager.PostAsync($"{Trends}/suggestions/CA-PHE-KEM/draft", null))
            .ShouldBeErrorAsync(HttpStatusCode.Forbidden);

        var draft = await (await specialist.PostAsync($"{Trends}/suggestions/CA-PHE-KEM/draft", null))
            .ShouldBeAsync(HttpStatusCode.Created);
        Assert.Equal("TR-CA-PHE-KEM", draft.GetProperty("recipeCode").GetString());
        Assert.Equal(3, draft.GetProperty("steps").GetInt32());

        var version = await (await specialist.GetAsync($"/api/v1/recipe-versions/{draft.GetProperty("versionId").GetInt64()}"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("DRAFT", version.GetProperty("state").GetString());
        var steps = version.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal("PHIN_FILTER", steps[0].GetProperty("equipmentClass").GetString());
        Assert.Contains(steps[1].GetProperty("ingredients").EnumerateArray(),
            i => i.GetProperty("ingredientCode").GetString() == "ING-CREAM");

        // Drafting it again is refused; the overview now points at the recipe.
        await (await specialist.PostAsync($"{Trends}/suggestions/CA-PHE-KEM/draft", null))
            .ShouldBeErrorAsync(HttpStatusCode.Conflict);
        var overview = await (await specialist.GetAsync(Trends)).ShouldBeAsync(HttpStatusCode.OK);
        var coffee = overview.GetProperty("suggestions").EnumerateArray().Single(s => s.GetProperty("key").GetString() == "CA-PHE-KEM");
        Assert.Equal(draft.GetProperty("recipeId").GetInt64(), coffee.GetProperty("existingRecipeId").GetInt64());

        await (await specialist.PostAsync($"{Trends}/suggestions/NO-SUCH-IDEA/draft", null))
            .ShouldBeErrorAsync(HttpStatusCode.NotFound);
        await (await specialist.GetAsync($"{Trends}?season=MONSOON")).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void Calendar_puts_tet_with_winter_and_looks_ahead()
    {
        Assert.Equal(["TET", "WINTER"], SeasonCalendar.For(new DateOnly(2027, 2, 1)).Select(s => s.Code));
        Assert.Equal(["SUMMER"], SeasonCalendar.For(new DateOnly(2026, 6, 1)).Select(s => s.Code));
        Assert.Equal("AUTUMN", SeasonCalendar.Next(new DateOnly(2026, 8, 20)).Code);
        Assert.Contains(" ca phe muoi ", TrendService.Normalize("Cà phê muối!"));

        // One accented word needs its accents; several words, or a word without accents, do not.
        Assert.False(TrendService.Mentions("Giá heo hơi dao động", "đào"));
        Assert.False(TrendService.Mentions("Vai trò mới", "vải"));
        Assert.True(TrendService.Mentions("trà đào cam sả", "đào"));
        Assert.True(TrendService.Mentions("ca phe muoi ha noi", "cà phê muối"));
        Assert.True(TrendService.Mentions("Matcha latte gây sốt", "matcha"));
    }

    [Fact]
    public async Task Finance_formulas_reproduce_the_figures_of_the_overview()
    {
        using var manager = await factory.ClientForAsync(TestUsers.RdManager);
        var overview = await (await manager.GetAsync("/api/v1/intelligence/finance/overview?days=30"))
            .ShouldBeAsync(HttpStatusCode.OK);
        var formulas = overview.GetProperty("formulas").EnumerateArray()
            .ToDictionary(f => f.GetProperty("key").GetString()!);

        double Result(string key) => formulas[key].GetProperty("result").GetDouble();
        Assert.Equal(overview.GetProperty("grossRevenueVnd").GetDouble(), Result("revenue"), 0);
        Assert.Equal(overview.GetProperty("grossProfitVnd").GetDouble(), Result("grossProfit"), 0);
        Assert.Equal(overview.GetProperty("netCashflowVnd").GetDouble(), Result("netCashflow"), 0);
        Assert.Equal(overview.GetProperty("breakEvenDailyCups").GetInt32(), (int)Result("breakEven"));
        Assert.Equal(overview.GetProperty("cashflowHealthScore").GetInt32(), (int)Result("health"));
        Assert.Equal(overview.GetProperty("forecast30DayNetCashflowVnd").GetDouble(), Result("forecastNet"), 0);

        // Every formula names its inputs and where they come from.
        Assert.All(formulas.Values, f =>
        {
            Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("expression").GetString()));
            Assert.All(f.GetProperty("inputs").EnumerateArray(),
                i => Assert.False(string.IsNullOrWhiteSpace(i.GetProperty("source").GetString())));
        });
    }

    [Fact]
    public void Rss_feeds_are_read_with_their_traffic_and_headlines()
    {
        const string xml = """
            <rss xmlns:ht="https://trends.google.com/trending/rss" version="2.0"><channel>
              <item><title>matcha latte</title><ht:approx_traffic>10000+</ht:approx_traffic>
                <pubDate>Sun, 29 Nov 2026 07:00:00 -0800</pubDate>
                <ht:news_item><ht:news_item_title>Matcha hút khách</ht:news_item_title></ht:news_item></item>
              <item><title></title></item>
            </channel></rss>
            """;
        var item = Assert.Single(BrewForge.Infrastructure.Trends.RssTrendFeed.Parse(xml, "trends.google.com"));
        Assert.Equal("matcha latte", item.Title);
        Assert.Equal("10000+", item.ApproxTraffic);
        Assert.Equal(["Matcha hút khách"], item.RelatedHeadlines);
        Assert.NotNull(item.PublishedAt);
    }

    [Fact]
    public void Google_news_items_name_their_publisher_and_drop_it_from_the_title()
    {
        const string xml = """
            <rss version="2.0"><channel>
              <item><title>Trà sữa kem muối gây sốt giới trẻ - VnExpress</title>
                <link>https://news.google.com/rss/articles/abc</link>
                <pubDate>Mon, 07 Dec 2026 02:00:00 GMT</pubDate>
                <source url="https://vnexpress.net">VnExpress</source></item>
            </channel></rss>
            """;
        var item = Assert.Single(BrewForge.Infrastructure.Trends.RssTrendFeed.Parse(xml, "news.google.com"));
        Assert.Equal("Trà sữa kem muối gây sốt giới trẻ", item.Title);
        Assert.Equal("VnExpress", item.Source);
        Assert.Null(item.ApproxTraffic);
        Assert.True(BrewForge.Application.Trends.TrendService.Mentions(item.Title, "trà sữa"));
    }

    [Fact]
    public void Drink_news_searches_are_vietnamese_google_news_feeds_limited_to_recent_days()
    {
        var url = BrewForge.Infrastructure.Trends.TrendFeedOptions.NewsSearchUrl("\"trà sữa\" giới trẻ", 30);
        Assert.StartsWith("https://news.google.com/rss/search?q=", url);
        Assert.Contains(Uri.EscapeDataString("when:30d"), url);
        Assert.EndsWith("&hl=vi&gl=VN&ceid=VN:vi", url);
        Assert.NotEmpty(new BrewForge.Infrastructure.Trends.TrendFeedOptions().DrinkNewsQueries);
    }
}
