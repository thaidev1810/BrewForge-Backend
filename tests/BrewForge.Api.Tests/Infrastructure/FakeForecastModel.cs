using BrewForge.Application.Abstractions;

namespace BrewForge.Api.Tests.Infrastructure;

public sealed class FakeForecastModel : IForecastModel
{
    /// <summary>The spoilage percentage to answer for every row; null behaves like an unreachable server.</summary>
    public double? SpoilagePct { get; set; }

    public List<SpoilageInput> SpoilageAsked { get; } = [];

    public Task<ForecastResult?> PredictSpoilagePctAsync(IReadOnlyList<SpoilageInput> inputs,
        CancellationToken cancellationToken)
    {
        SpoilageAsked.AddRange(inputs);
        return Task.FromResult(SpoilagePct is { } pct
            ? new ForecastResult("test", inputs.Select(_ => (double?)pct).ToList())
            : null);
    }

    /// <summary>Cups to answer for a weekday and a weekend row; null behaves like an unreachable server.</summary>
    public (double Weekday, double Weekend)? Cups { get; set; }

    public bool IsConfigured => SpoilagePct is not null || Cups is not null;

    public Task<ForecastModelInfo?> GetInfoAsync(CancellationToken cancellationToken) =>
        Task.FromResult(IsConfigured
            ? new ForecastModelInfo("test", "2026-01-01T00:00:00Z", true,
                [new ForecastModelMetric("demand", 0.9, 0.91, 25), new ForecastModelMetric("spoilage", 0.8, 0.84, 2.5)])
            : null);

    public Task<ForecastResult?> PredictCupsAsync(IReadOnlyList<DemandInput> inputs,
        CancellationToken cancellationToken) =>
        Task.FromResult(Cups is { } cups
            ? new ForecastResult("test", inputs
                .Select(i => (double?)(i.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? cups.Weekend
                    : cups.Weekday))
                .ToList())
            : null);
}
