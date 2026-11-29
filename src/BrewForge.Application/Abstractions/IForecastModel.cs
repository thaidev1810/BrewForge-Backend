namespace BrewForge.Application.Abstractions;

public static class ForecastIngredients
{
    /// <summary>
    /// Ice and water are made as they are used, so their short control time says
    /// nothing about how much of a drink's ingredients gets thrown away.
    /// </summary>
    public static bool IsIceOrWater(string ingredientCode) => ingredientCode is "ING-ICE" or "ING-WATER";
}

/// <summary>One ingredient of a drink, as far as spoilage is concerned.</summary>
public sealed record ShelfIngredient(string Code, int ShelfLifeHours);

public sealed record SpoilageInput(
    string RecipeCode,
    IReadOnlyList<ShelfIngredient> Ingredients,
    int BatchPrepCount,
    double CertifiedStaffRatio);

public sealed record DemandInput(
    string RecipeCode,
    DateOnly Date,
    double TrafficIndex,
    double CertifiedStaffRatio);

/// <summary>
/// The answers of the model server, in the order of the inputs. An entry is
/// null when the server could not predict that one row.
/// </summary>
public sealed record ForecastResult(string ModelVersion, IReadOnlyList<double?> Values);

/// <summary>How one model did on held-out sales, and the best any model could do on them.</summary>
public sealed record ForecastModelMetric(string Name, double TestR2, double CeilingR2, double TestMapePct);

public sealed record ForecastModelInfo(
    string ModelVersion,
    string TrainedAt,
    bool SimulatedTrainingData,
    IReadOnlyList<ForecastModelMetric> Metrics);

/// <summary>
/// The forecasting models, which run on a server of their own. A null result
/// means that server is not configured or did not answer; the caller then uses
/// its own estimate, so that a dashboard never fails because of the models.
/// </summary>
public interface IForecastModel
{
    /// <summary>Whether an address and a key for the model server are set.</summary>
    bool IsConfigured { get; }

    /// <summary>What the model server is running.</summary>
    Task<ForecastModelInfo?> GetInfoAsync(CancellationToken cancellationToken);

    /// <summary>Share of ingredient cost lost to spoilage, in percent.</summary>
    Task<ForecastResult?> PredictSpoilagePctAsync(IReadOnlyList<SpoilageInput> inputs,
        CancellationToken cancellationToken);

    /// <summary>Cups of a drink one branch sells in a day.</summary>
    Task<ForecastResult?> PredictCupsAsync(IReadOnlyList<DemandInput> inputs, CancellationToken cancellationToken);
}
