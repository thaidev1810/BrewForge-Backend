namespace BrewForge.Application.Abstractions;

/// <summary>One trending search or headline, as an outside source reports it.</summary>
public sealed record ExternalTrend(
    string Title,
    string Source,
    string? ApproxTraffic,
    DateTimeOffset? PublishedAt,
    string? Link,
    IReadOnlyList<string> RelatedHeadlines);

/// <summary>
/// What the outside sources said at <c>FetchedAt</c>. <c>Reachable</c> is false when none of them
/// answered; <c>Items</c> is then empty.
/// </summary>
public sealed record ExternalTrendBatch(
    IReadOnlyList<string> Sources,
    bool Reachable,
    DateTimeOffset FetchedAt,
    IReadOnlyList<ExternalTrend> Items);

/// <summary>Searches and headlines trending outside the chain, such as Google Trends for Vietnam.</summary>
public interface ITrendFeed
{
    Task<ExternalTrendBatch> GetAsync(CancellationToken cancellationToken);
}
