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
            var urls = settings.FeedUrls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var url in urls)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
                    var xml = await http.GetStringAsync(new Uri(url), timeout.Token);
                    items.AddRange(Parse(xml, new Uri(url).Host));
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
                return new ExternalTrend(
                    ((string?)item.Element("title") ?? "").Trim(),
                    source,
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
