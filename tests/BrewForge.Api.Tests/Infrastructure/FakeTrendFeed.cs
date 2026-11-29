using BrewForge.Application.Abstractions;

namespace BrewForge.Api.Tests.Infrastructure;

/// <summary>The outside trend source in tests: says nothing unless a test gives it items.</summary>
public sealed class FakeTrendFeed : ITrendFeed
{
    public IReadOnlyList<ExternalTrend>? Items { get; set; }

    public Task<ExternalTrendBatch> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ExternalTrendBatch(["trends.test"], Items is not null, DateTimeOffset.UtcNow, Items ?? []));
}
