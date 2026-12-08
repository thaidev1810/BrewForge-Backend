using System.Globalization;
using System.Xml.Linq;
using BrewForge.Application.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BrewForge.Infrastructure.Trends;

public sealed class TrendFeedOptions
{
    public const string Section = "Trends";

    public bool Enabled { get; set; } = true;

    /// <summary>RSS feeds to read. Google Trends' daily trending searches for Vietnam by default.</summary>
    public string[] FeedUrls { get; set; } = ["https://trends.google.com/trending/rss?geo=VN"];

    /// <summary>
    /// Google News searches about drinks. Trending searches for the whole country rarely include a drink,
    /// so these keep the page fed with what young customers are reading about drinks right now.
    /// </summary>
    public string[] DrinkNewsQueries { get; set; } =
    [
        "\"trà sữa\" OR \"đồ uống\" giới trẻ",
        "\"cà phê\" xu hướng mới",
        "matcha OR \"trà trái cây\" OR \"cà phê muối\" gây sốt",
        "\"đồ uống\" OR \"món nước\" hot trend",
    ];

    /// <summary>Only news from the last this-many days counts.</summary>
    public int NewsMaxAgeDays { get; set; } = 30;

    /// <summary>Newest headlines kept from each news search.</summary>
    public int NewsItemsPerQuery { get; set; } = 10;

    /// <summary>The Google News RSS address for one search, in Vietnamese for Vietnam.</summary>
    public static string NewsSearchUrl(string query, int maxAgeDays) =>
        "https://news.google.com/rss/search?q=" + Uri.EscapeDataString($"{query} when:{maxAgeDays}d") +
        "&hl=vi&gl=VN&ceid=VN:vi";

    public int CacheMinutes { get; set; } = 60;
    public int TimeoutSeconds { get; set; } = 6;
}

/// <summary>Remembers the last answer, so a page load does not call the outside source every time.</summary>
public sealed class TrendFeedCache
{
    public readonly SemaphoreSlim Gate = new(1, 1);
    public ExternalTrendBatch? Last { get; set; }
    public DateTimeOffset ValidUntil { get; set; }
}

/// <summary>Reads RSS trend feeds. A feed that does not answer is skipped; none answering is not an error.</summary>
public sealed class RssTrendFeed(
    HttpClient http,
    IOptions<TrendFeedOptions> options,
    TrendFeedCache cache,
    TimeProvider clock,
    ILogger<RssTrendFeed> logger) : ITrendFeed
{
    private static readonly XNamespace Ht = "https://trends.google.com/trending/rss";

    public async Task<ExternalTrendBatch> GetAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = clock.GetUtcNow();
        if (!settings.Enabled || settings.FeedUrls.Length == 0)
        {
            return new ExternalTrendBatch([], false, now, []);
        }

        if (cache.Last is { } fresh && now < cache.ValidUntil) return fresh;

        await cache.Gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.Last is { } again && now < cache.ValidUntil) return again;

            var items = new List<ExternalTrend>();
            var answered = 0;
            // Configuration binding adds configured items to the default ones; read each feed once.
            var trendUrls = settings.FeedUrls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var newsUrls = settings.DrinkNewsQueries.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(q => TrendFeedOptions.NewsSearchUrl(q, settings.NewsMaxAgeDays)).ToList();
            var urls = trendUrls.Concat(newsUrls).ToList();
            var oldest = now.AddDays(-settings.NewsMaxAgeDays);
            foreach (var url in urls)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
                    var xml = await http.GetStringAsync(new Uri(url), timeout.Token);
                    var parsed = Parse(xml, new Uri(url).Host);
                    if (newsUrls.Contains(url))
                    {
                        parsed = [.. parsed.Where(t => t.PublishedAt is null || t.PublishedAt >= oldest)
                            .OrderByDescending(t => t.PublishedAt).Take(settings.NewsItemsPerQuery)];
                    }
                    items.AddRange(parsed);
                    answered++;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                    or System.Xml.XmlException or UriFormatException && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Trend feed {Url} did not answer", url);
                }
            }

            var batch = new ExternalTrendBatch([.. urls.Select(u => new Uri(u).Host).Distinct()],
                answered > 0, now, items);
            cache.Last = batch;
            // A source that is down is asked again after 5 minutes, not after the full hour.
            cache.ValidUntil = now.AddMinutes(answered > 0 ? settings.CacheMinutes : 5);
            return batch;
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    public static IReadOnlyList<ExternalTrend> Parse(string xml, string source)
    {
        var document = XDocument.Parse(xml);
        return
        [
            .. document.Descendants("item").Select(item =>
            {
                DateTimeOffset? published = DateTimeOffset.TryParse((string?)item.Element("pubDate"),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                // Google News items name their publisher in <source> and repeat it after " - " in the title.
                var publisher = ((string?)item.Element("source"))?.Trim();
                var title = ((string?)item.Element("title") ?? "").Trim();
                if (!string.IsNullOrEmpty(publisher) && title.EndsWith(" - " + publisher, StringComparison.Ordinal))
                {
                    title = title[..^(publisher.Length + 3)].TrimEnd();
                }
                return new ExternalTrend(
                    title,
                    string.IsNullOrEmpty(publisher) ? source : publisher,
                    (string?)item.Element(Ht + "approx_traffic"),
                    published,
                    (string?)item.Element("link"),
                    [
                        .. item.Elements(Ht + "news_item")
                            .Select(n => ((string?)n.Element(Ht + "news_item_title") ?? "").Trim())
                            .Where(t => t.Length > 0),
                    ]);
            }).Where(t => t.Title.Length > 0),
        ];
    }
}
