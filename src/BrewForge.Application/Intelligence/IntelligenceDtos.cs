namespace BrewForge.Application.Intelligence;

// ------------------------------------------------------------------ Models Metadata

public sealed record AiModelMetricDto(
    string HeadName,
    double TrainR2,
    double TestR2,
    double TestRmse,
    double TestMapePct,
    IReadOnlyDictionary<string, double> FeatureImportance);

public sealed record AiModelInfoDto(
    string ModelId,
    string Name,
    string Role,
    string Algorithm,
    string Version,
    string TrainingScriptPath,
    string ArtifactPath,
    int TrainingSamples,
    int TestSamples,
    string TrainedAt,
    IReadOnlyList<AiModelMetricDto> Metrics,
    IReadOnlyList<string> Capabilities);

// ------------------------------------------------------------------ Model Server

public sealed record ModelServerMetricDto(string Name, double TestR2, double CeilingR2, double TestMapePct);

/// <summary><c>Status</c> is NOT_CONFIGURED, NO_ANSWER or CONNECTED.</summary>
public sealed record ModelServerStatusDto(
    string Status,
    string? ModelVersion,
    string? TrainedAt,
    bool SimulatedTrainingData,
    IReadOnlyList<ModelServerMetricDto> Metrics);

/// <summary>
/// Which figures of a finance overview came from the model server.
/// <c>Status</c> is NOT_CONFIGURED, NOT_ASKED, NO_ANSWER or CONNECTED. A pair is one drink at one
/// branch. <c>HistoryEstimated</c> means there are no sales, so the history itself is an estimate.
/// </summary>
public sealed record ForecastSourceDto(
    string Status,
    string? ModelVersion,
    int SpoilagePairsPredicted,
    int SpoilagePairsAsked,
    bool DemandForecastFromModel,
    double? WeekendDemandLiftPct,
    bool HistoryEstimated);

// ------------------------------------------------------------------ Sensory Digital Twin

public sealed record SensoryAnalyzeRequest(
    long? RecipeId,
    long? RecipeVersionId,
    double? WaterTempC,
    double? ExtractionSeconds,
    double? IceRatioPct,
    double? SugarLevelPct,
    double? MilkSteamTempC);

public sealed record SensoryAxesDto(
    double Aroma,
    double Body,
    double Sweetness,
    double Bitterness,
    double Creaminess,
    double Refreshment,
    double FoamStability,
    double OverallHarmony);

public sealed record BeveragePhysicsDto(
    int ServingVolumeMl,
    double ServingTempC,
    double BrixLevel,
    double CaffeineMg,
    double CaloriesKcal,
    double DilutionPct,
    int ActivePrepSeconds,
    int ShelfLifeWindowMinutes);

public sealed record SensoryDiagnosticDto(
    string Severity,
    string Code,
    string Parameter,
    string Message,
    string Recommendation);

public sealed record SensoryProfileDto(
    string ModelName,
    long RecipeId,
    string RecipeCode,
    string RecipeName,
    string Category,
    long? RecipeVersionId,
    int? VersionNo,
    SensoryAxesDto Axes,
    BeveragePhysicsDto Physics,
    decimal EstimatedCogsVnd,
    decimal RecommendedPriceVnd,
    double GrossMarginPct,
    IReadOnlyList<SensoryDiagnosticDto> Diagnostics,
    IReadOnlyList<string> OptimizationHints);

// ------------------------------------------------------------------ Finance & Cashflow ML

public sealed record CashflowPointDto(
    string Date,
    bool IsForecast,
    int CupsSold,
    decimal CashInflowVnd,
    decimal CogsOutflowVnd,
    decimal WasteOutflowVnd,
    decimal OperatingOutflowVnd,
    decimal NetCashflowVnd,
    decimal CumulativeCashflowVnd);

public sealed record BranchFinanceBreakdownDto(
    long BranchId,
    string BranchCode,
    string BranchName,
    int TotalCupsSold,
    decimal GrossRevenueVnd,
    decimal TotalCogsVnd,
    decimal WasteCostVnd,
    decimal LaborCostVnd,
    decimal FixedOverheadVnd,
    decimal NetCashflowVnd,
    double GrossMarginPct,
    double CertifiedStaffPct,
    double PredictedSpoilagePct);

public sealed record FinanceOverviewDto(
    string ModelName,
    string ModelTrainedAt,
    double ModelCashflowR2,
    int HistoricalDays,
    int ForecastDays,
    int TotalCupsSold,
    decimal GrossRevenueVnd,
    decimal TotalCogsVnd,
    decimal SpoilageWasteCostVnd,
    decimal DirectLaborCostVnd,
    decimal FixedOverheadVnd,
    decimal GrossProfitVnd,
    decimal NetCashflowVnd,
    double GrossMarginPct,
    double SpoilageRatePct,
    int CashflowHealthScore,
    int BreakEvenDailyCups,
    decimal Forecast30DayInflowVnd,
    decimal Forecast30DayNetCashflowVnd,
    IReadOnlyList<CashflowPointDto> Timeline,
    IReadOnlyList<BranchFinanceBreakdownDto> Branches,
    ForecastSourceDto Sources,
    IReadOnlyList<FinanceFormulaDto> Formulas);

/// <summary>One input of a formula, with where its value comes from.</summary>
public sealed record FormulaInputDto(string Key, string Label, double Value, string Unit, string Source);

/// <summary>
/// A formula behind a figure of the finance page, with the values it was computed from, so the
/// reader can follow and check every number. <c>Key</c> is stable; the frontend re-evaluates the
/// formula for what-if changes.
/// </summary>
public sealed record FinanceFormulaDto(
    string Key,
    string Group,
    string Name,
    string Expression,
    IReadOnlyList<FormulaInputDto> Inputs,
    double Result,
    string Unit,
    string Meaning);

// ------------------------------------------------------------------ BOM Cost & Menu Engineering

public sealed record BomIngredientCostDto(
    string IngredientCode,
    string Name,
    decimal Quantity,
    string Unit,
    decimal UnitCostVnd,
    decimal LineCostVnd,
    int ShelfLifeHours,
    string SpoilageRisk);

public sealed record RecipeUnitEconomicsDto(
    long RecipeId,
    string RecipeCode,
    string Name,
    string Category,
    long? ReleasedVersionId,
    int? ReleasedVersionNo,
    decimal IngredientCostVnd,
    decimal PackagingCostVnd,
    decimal LaborCostVnd,
    decimal UtilityCostVnd,
    decimal EstimatedWasteAllowanceVnd,
    decimal UnitCogsVnd,
    decimal CurrentPriceVnd,
    decimal OptimalPriceVnd,
    decimal GrossProfitPerCupVnd,
    double GrossMarginPct,
    int ActivePrepSeconds,
    int MinShelfLifeHours,
    int Recent30DayCupsSold,
    decimal MonthlyContributionProfitVnd,
    string MenuQuadrant,
    int RecommendedDailyBatches,
    IReadOnlyList<BomIngredientCostDto> BomBreakdown);

// ------------------------------------------------------------------ What-If Cost & Cashflow Optimizer

public sealed record FinanceOptimizeRequest(
    long? BranchId,
    double PriceChangePct = 0,
    double WasteReductionTargetPct = 35,
    int BatchPrepFrequency = 4,
    double MarketingDemandLiftPct = 8,
    double TargetMarginPct = 62);

public sealed record BatchPrepScheduleItemDto(
    string IngredientCode,
    string IngredientName,
    int ShelfLifeHours,
    string SpoilageRisk,
    int RecommendedBatchesPerDay,
    string PrepCadence,
    decimal EstimatedMonthlySavingsVnd);

public sealed record OptimizationActionDto(
    string Priority,
    string Category,
    string Title,
    string ImpactDescription,
    decimal EstimatedMonthlyGainVnd);

public sealed record OptimizedTimelinePointDto(
    string Date,
    decimal BaselineNetCashflowVnd,
    decimal OptimizedNetCashflowVnd,
    decimal BaselineCumulativeVnd,
    decimal OptimizedCumulativeVnd);

public sealed record FinanceOptimizationResultDto(
    string ModelName,
    double ConfidenceR2,
    decimal Baseline30DayRevenueVnd,
    decimal Optimized30DayRevenueVnd,
    decimal Baseline30DayCogsAndWasteVnd,
    decimal Optimized30DayCogsAndWasteVnd,
    decimal Baseline30DayNetCashflowVnd,
    decimal Optimized30DayNetCashflowVnd,
    decimal NetCashflowGain30DayVnd,
    double CashflowImprovementPct,
    double BaselineSpoilagePct,
    double OptimizedSpoilagePct,
    double ExpectedDemandChangePct,
    IReadOnlyList<OptimizedTimelinePointDto> ForecastComparison,
    IReadOnlyList<BatchPrepScheduleItemDto> BatchPrepPlan,
    IReadOnlyList<OptimizationActionDto> Recommendations);

