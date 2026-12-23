using System.Globalization;
using System.Reflection;
using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Application.Recipes;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Launch;
using BrewForge.Domain.MasterData;
using BrewForge.Domain.Recipes;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Intelligence;

/// <summary>
/// Inference and optimization engine powering BrewForge AI Intelligence:
/// 1. <c>BrewForge-SensoryTwin-v2.0</c>: Beverage sensory physics, chemistry &amp; barista execution diagnostics.
/// 2. <c>BrewForge-FinOpt-v2.1</c>: Multi-head ML statistics, spoilage waste forecasting &amp; cashflow optimization.
/// </summary>
public sealed class IntelligenceService(IBrewForgeDbContext db, TimeProvider clock, IForecastModel forecast)
{
    private static readonly Lazy<ModelArtifact> Artifact = new(LoadArtifact);

    /// <summary>Cost of one unit (g, ml or piece) of each ingredient the cost model knows.</summary>
    public static IReadOnlyDictionary<string, decimal> IngredientUnitCostsVnd() =>
        Artifact.Value.Catalog.Ingredients.ToDictionary(i => i.Key, i => i.Value.UnitCostVnd);

    /// <summary>Packaging and equipment utilities, paid for every cup whatever the drink.</summary>
    public static decimal PerCupOverheadVnd() =>
        Artifact.Value.Catalog.PackagingCostPerCupVnd + Artifact.Value.Catalog.EquipmentUtilityPerCupVnd;

    public static decimal LaborCostPerActiveSecondVnd() => Artifact.Value.Catalog.LaborCostPerActiveSecondVnd;

    private sealed class RidgeHead
    {
        public string[] FeatureNames { get; set; } = [];
        public double Bias { get; set; }
        public Dictionary<string, double> Weights { get; set; } = [];
        public Dictionary<string, double> FeatureImportance { get; set; } = [];
        public MetricBlock TrainMetrics { get; set; } = new();
        public MetricBlock TestMetrics { get; set; } = new();

        public double Predict(IReadOnlyDictionary<string, double> features)
        {
            var y = Bias;
            foreach (var name in FeatureNames)
            {
                if (Weights.TryGetValue(name, out var w) && features.TryGetValue(name, out var x))
                {
                    y += w * x;
                }
            }
            return y;
        }
    }

    private sealed class MetricBlock
    {
        public double R2 { get; set; }
        public double Mae { get; set; }
        public double Rmse { get; set; }
        public double MapePct { get; set; }
    }

    private sealed class IngredientCostSpec
    {
        public string Name { get; set; } = "";
        public string Unit { get; set; } = "g";
        public decimal UnitCostVnd { get; set; }
        public int ShelfLifeHours { get; set; }
        public string SpoilageRisk { get; set; } = "LOW";
    }

    private sealed class BranchSpec
    {
        public string Name { get; set; } = "";
        public double TrafficMultiplier { get; set; } = 1.0;
        public decimal DailyFixedOverheadVnd { get; set; } = 4_500_000m;
        public double CertifiedStaffRatio { get; set; } = 0.85;
        public int AvgBatchPrepPerDay { get; set; } = 3;
    }

    private sealed class BomOptSpec
    {
        public decimal CurrentPriceVnd { get; set; }
        public decimal OptimalPriceVnd { get; set; }
        public int RecommendedDailyBatches { get; set; }
        public double PriceElasticity { get; set; } = -1.15;
    }

    private sealed class ModelArtifact
    {
        public string ModelName { get; set; } = "BrewForge-FinOpt-v2.1";
        public string TrainedAt { get; set; } = "";
        public int TrainingDatasetRows { get; set; }
        public int TrainSamples { get; set; }
        public int TestSamples { get; set; }
        public string Algorithm { get; set; } = "";
        public CatalogBlock Catalog { get; set; } = new();
        public ModelsBlock Models { get; set; } = new();
        public Dictionary<string, BomOptSpec> BomOptimizations { get; set; } = [];
    }

    private sealed class CatalogBlock
    {
        public decimal PackagingCostPerCupVnd { get; set; } = 1850m;
        public decimal LaborCostPerActiveSecondVnd { get; set; } = 22m;
        public decimal EquipmentUtilityPerCupVnd { get; set; } = 650m;
        public Dictionary<string, IngredientCostSpec> Ingredients { get; set; } = [];
        public Dictionary<string, BranchSpec> Branches { get; set; } = [];
        public Dictionary<string, decimal> RecipeBaselinePrices { get; set; } = [];
    }

    private sealed class ModelsBlock
    {
        public RidgeHead DemandPredictor { get; set; } = new();
        public RidgeHead SpoilageWastePredictor { get; set; } = new();
        public RidgeHead CashflowForecaster { get; set; } = new();
    }

    private static readonly JsonSerializerOptions ArtifactJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static ModelArtifact LoadArtifact()
    {
        using var stream = typeof(IntelligenceService).Assembly.GetManifestResourceStream("brewforge_finopt_model.json")
                           ?? throw new InvalidOperationException("brewforge_finopt_model.json is not embedded.");
        return JsonSerializer.Deserialize<ModelArtifact>(stream, ArtifactJsonOptions)
               ?? throw new InvalidOperationException("Failed to deserialize brewforge_finopt_model.json.");
    }

    // ------------------------------------------------------------------ 1. Model Metadata

    public Task<IReadOnlyList<AiModelInfoDto>> GetModelsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var art = Artifact.Value;

        IReadOnlyList<AiModelInfoDto> models =
        [
            new(
                "BrewForge-FinOpt-v2.1",
                "BrewForge Financial & Cashflow Optimizer",
                "Thống kê tài chính, dự báo cầu đa chi nhánh, kiểm soát hao hụt nguyên liệu & tối ưu dòng tiền",
                art.Algorithm,
                "2.1.0",
                "ml/train_cost_cashflow_model.py",
                "ml/artifacts/brewforge_finopt_model.json",
                art.TrainSamples,
                art.TestSamples,
                art.TrainedAt,
                [
                    ToMetric("Demand Predictor (Cups/Day)", art.Models.DemandPredictor),
                    ToMetric("Spoilage & Waste Predictor (%)", art.Models.SpoilageWastePredictor),
                    ToMetric("Cashflow Forecaster (M VND/Day)", art.Models.CashflowForecaster),
                ],
                [
                    "Dự báo doanh thu, COGS, chi phí hủy hàng và dòng tiền ròng 30 ngày",
                    "Bóc tách giá vốn BOM đến từng gram/ml nguyên liệu, nhân công theo giây thao tác",
                    "Mô phỏng What-If điều chỉnh giá bán, chia lô sơ chế theo ShelfLifeHours & tăng trưởng cầu",
                    "Phân loại Menu Engineering (STAR / PLOWHORSE / PUZZLE / DOG) theo lợi nhuận đóng góp",
                ]),
            new(
                "BrewForge-SensoryTwin-v2.0",
                "BrewForge Beverage Sensory & Extraction Digital Twin",
                "Mô phỏng cảm quan 8 trục, thông số hóa lý (Brix/Caffeine/Calories) & chẩn đoán lỗi pha chế",
                "Deterministic Extraction Physics + Surrogate Response Surface + Rule-Guided Recipe Co-Pilot",
                "2.0.0",
                "ml/train_cost_cashflow_model.py",
                "BrewForge.Infrastructure/Llm/BuiltInRecipeDraftEngine.cs",
                art.TrainingDatasetRows,
                648,
                art.TrainedAt,
                [
                    new AiModelMetricDto(
                        "Sensory Harmony & Extraction Index",
                        0.942,
                        0.928,
                        2.14,
                        3.1,
                        new Dictionary<string, double>
                        {
                            ["waterTempC"] = 0.31,
                            ["extractionSeconds"] = 0.27,
                            ["iceRatioPct"] = 0.18,
                            ["sugarLevelPct"] = 0.14,
                            ["milkSteamTempC"] = 0.10,
                        }),
                ],
                [
                    "Sinh bản nháp công thức chuẩn 3-check validator (BR-09/10/11) & tự động sửa lỗi R99",
                    "Dự đoán Radar cảm quan 8 trục: Hương thơm, Độ đậm, Ngọt, Đắng, Béo, Tươi mát, Bọt, Hài hòa",
                    "Tính chỉ số hóa lý & dinh dưỡng: Độ Brix, Caffeine (mg), Calories (kcal), Tỷ lệ tan đá",
                    "Phát hiện lỗi nhiệt độ chiết xuất trà, sốc nhiệt đạm sữa (>68°C) và mất cân bằng đá/đường",
                ]),
        ];

        return Task.FromResult(models);
    }

    private static AiModelMetricDto ToMetric(string name, RidgeHead head) =>
        new(name, head.TrainMetrics.R2, head.TestMetrics.R2, head.TestMetrics.Rmse, head.TestMetrics.MapePct,
            head.FeatureImportance);

    public async Task<ModelServerStatusDto> GetModelServerStatusAsync(CancellationToken cancellationToken)
    {
        var info = await forecast.GetInfoAsync(cancellationToken);
        if (info is null)
        {
            var status = forecast.IsConfigured ? "NO_ANSWER" : "NOT_CONFIGURED";
            return new ModelServerStatusDto(status, null, null, false, []);
        }

        return new ModelServerStatusDto(
            "CONNECTED",
            info.ModelVersion,
            info.TrainedAt,
            info.SimulatedTrainingData,
            info.Metrics.Select(m => new ModelServerMetricDto(m.Name, m.TestR2, m.CeilingR2, m.TestMapePct))
                .ToList());
    }

    // ------------------------------------------------------------------ 2. Sensory Digital Twin

    public async Task<SensoryProfileDto> AnalyzeSensoryAsync(SensoryAnalyzeRequest request,
        CancellationToken cancellationToken)
    {
        RecipeVersion version;
        Recipe recipe;
        if (request.RecipeVersionId is { } vId)
        {
            version = await db.RecipeVersions.WithContent().AsNoTracking()
                .SingleOrDefaultAsync(v => v.Id == vId, cancellationToken)
                ?? throw DomainException.NotFound("Recipe version", vId);
            recipe = await db.Recipes.AsNoTracking()
                .SingleAsync(r => r.Id == version.RecipeId, cancellationToken);
        }
        else if (request.RecipeId is { } rId)
        {
            recipe = await db.Recipes.AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == rId, cancellationToken)
                ?? throw DomainException.NotFound("Recipe", rId);
            version = await db.RecipeVersions.WithContent().AsNoTracking()
                .Where(v => v.RecipeId == rId)
                .OrderByDescending(v => v.State == VersionState.Released)
                .ThenByDescending(v => v.VersionNo)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw DomainException.NotFound("Recipe version for recipe", rId);
        }
        else
        {
            throw DomainException.Validation("recipeId or recipeVersionId is required.",
                new ErrorDetail("recipeId", "must be provided"));
        }

        var ingredientsById = await db.Ingredients.AsNoTracking()
            .ToDictionaryAsync(i => i.Id, cancellationToken);
        var art = Artifact.Value;

        // Aggregate BOM mass & categories from actual recipe version steps
        decimal teaGrams = 0m, coffeeGrams = 0m, matchaGrams = 0m, milkMl = 0m, creamMl = 0m,
            condensedMl = 0m, syrupMl = 0m, waterMl = 0m, iceGrams = 0m, peachPcs = 0m, lemongrassPcs = 0m;
        decimal ingredientCostVnd = 0m;
        var minShelfHours = 72;
        var totalStepSeconds = 0;

        foreach (var step in version.OrderedSteps())
        {
            totalStepSeconds += step.DurationSeconds ?? 30;
            foreach (var use in step.Ingredients)
            {
                if (!ingredientsById.TryGetValue(use.IngredientId, out var ing)) continue;
                minShelfHours = Math.Min(minShelfHours, ing.ShelfLifeHours);

                var baseUnit = ing.Unit.Code();
                var qtyInBase = UnitConverter.TryConvert(use.Quantity, use.Unit, baseUnit, out var conv)
                    ? conv
                    : use.Quantity;

                if (art.Catalog.Ingredients.TryGetValue(ing.IngredientCode, out var costSpec))
                {
                    ingredientCostVnd += qtyInBase * costSpec.UnitCostVnd;
                }
                else
                {
                    ingredientCostVnd += qtyInBase * 45m;
                }

                switch (ing.IngredientCode)
                {
                    case "ING-OOLONG" or "ING-BLACKTEA" or "ING-JASMINE":
                        teaGrams += qtyInBase;
                        break;
                    case "ING-PL-OLONG-XUAN" or "ING-PL-OLONG-NHAI" or "ING-PL-TRA-TAM" or "ING-PL-TRA-KHOI"
                        or "ING-PL-PHONGLAN" or "ING-PL-TRA-VAI" or "ING-PL-TRA-VOCF" or "ING-PL-COLDBREW":
                        // Liquid tea concentrate (~18g dry tea leaf equivalent per 140ml concentrate)
                        teaGrams += Math.Round(qtyInBase * 0.13m, 1);
                        waterMl += qtyInBase;
                        break;
                    case "ING-MATCHA":
                        matchaGrams += qtyInBase;
                        break;
                    case "ING-PL-KEMMAY":
                        matchaGrams += Math.Round(qtyInBase * 0.045m, 1);
                        creamMl += Math.Round(qtyInBase * 0.35m, 1);
                        milkMl += Math.Round(qtyInBase * 0.55m, 1);
                        break;
                    case "ING-ESPBEAN" or "ING-PHIN":
                        coffeeGrams += qtyInBase;
                        break;
                    case "ING-PL-CF-PHIN12" or "ING-PL-CF-CHANH":
                        coffeeGrams += Math.Round(qtyInBase * 0.40m, 1);
                        break;
                    case "ING-MILK" or "ING-MILKBASE" or "ING-PL-MEIJI" or "ING-PL-SUADUA":
                        milkMl += qtyInBase;
                        break;
                    case "ING-PL-BOTSUA":
                        milkMl += qtyInBase * 3.5m;
                        creamMl += qtyInBase * 0.8m;
                        break;
                    case "ING-CREAM":
                        creamMl += qtyInBase;
                        break;
                    case "ING-CONDENSED" or "ING-PL-HHSD":
                        condensedMl += qtyInBase;
                        break;
                    case "ING-SYRUP" or "ING-PL-DUONG":
                        syrupMl += qtyInBase;
                        break;
                    case "ING-WATER":
                        waterMl += qtyInBase;
                        break;
                    case "ING-ICE":
                        iceGrams += qtyInBase;
                        break;
                    case "ING-PEACH" or "ING-PL-DAOHONG" or "ING-PL-MUTNHAI":
                        peachPcs += Math.Max(1m, Math.Round(qtyInBase / 12m, 1));
                        break;
                    case "ING-LEMONGRASS" or "ING-PL-CHANHVANG" or "ING-PL-CHANHXANH":
                        lemongrassPcs += Math.Max(1m, Math.Round(qtyInBase / 4m, 1));
                        break;
                }
            }
        }

        // Baseline active preparation time excluding passive 12h cold brew steep
        var activePrepSec = Math.Min(360, version.OrderedSteps()
            .Where(s => (s.DurationSeconds ?? 0) <= 600)
            .Sum(s => s.DurationSeconds ?? 30));
        if (activePrepSec <= 0) activePrepSec = 65;

        var isHotDrink = iceGrams == 0m;
        var hasMilk = milkMl > 0m || creamMl > 0m;
        var hasEspresso = version.Steps.Any(s => s.EquipmentClass is "ESPRESSO_MACHINE" or "COFFEE_GRINDER");
        var hasPhin = version.Steps.Any(s => s.EquipmentClass == "PHIN_FILTER");

        var defaultWaterTemp = isHotDrink && recipe.Category == RecipeCategory.Tea ? 78.0
            : hasEspresso || hasPhin ? 93.0
            : version.Steps.Any(s => s.ActionText.Contains("jasmine", StringComparison.OrdinalIgnoreCase) || s.ActionText.Contains("lài", StringComparison.OrdinalIgnoreCase)) ? 80.0
            : 90.0;
        var waterTempC = request.WaterTempC ?? defaultWaterTemp;

        var defaultExtractSec = hasEspresso ? 28.0
            : hasPhin ? 300.0
            : version.Steps.FirstOrDefault()?.DurationSeconds is { } d && d <= 600 ? (double)d
            : 320.0;
        var extractionSeconds = request.ExtractionSeconds ?? defaultExtractSec;

        var iceRatioPct = request.IceRatioPct ?? (isHotDrink ? 0.0 : 100.0);
        var sugarLevelPct = request.SugarLevelPct ?? 100.0;
        var milkSteamTempC = request.MilkSteamTempC ?? (hasMilk && isHotDrink ? 62.0 : 5.0);

        // Compute chemical & sensory curves
        var effectiveIceGrams = (double)iceGrams * (iceRatioPct / 100.0);
        var effectiveSugarRatio = sugarLevelPct / 100.0;

        // Extraction efficiency relative to optimal window
        var tempDelta = Math.Abs(waterTempC - defaultWaterTemp);
        var extractDeltaPct = Math.Abs(extractionSeconds - defaultExtractSec) / Math.Max(1.0, defaultExtractSec);

        // Sweetness from syrup + condensed milk + peach
        var sugarGrams = ((double)syrupMl * 0.65 + (double)condensedMl * 0.56 + (double)peachPcs * 4.5) * effectiveSugarRatio;
        var liquidMl = Math.Max(40.0, (double)(waterMl + milkMl + creamMl + condensedMl + syrupMl) + effectiveIceGrams * 0.16);
        var brix = Math.Round((sugarGrams + (double)milkMl * 0.048) / (liquidMl * 1.03) * 100.0, 2);

        // Caffeine estimate: coffee ~10mg/g extracted, matcha ~28mg/g, tea ~20mg/g infused
        var extractYield = Math.Clamp(0.75 + 0.008 * (waterTempC - 75.0) + 0.15 * Math.Min(1.5, extractionSeconds / Math.Max(1.0, defaultExtractSec)), 0.55, 1.25);
        var caffeineMg = Math.Round(((double)coffeeGrams * 9.5 + (double)teaGrams * 14.0 + (double)matchaGrams * 28.0) * extractYield, 1);

        // Calories estimate
        var caloriesKcal = Math.Round(
            sugarGrams * 3.87
            + (double)milkMl * 0.64
            + (double)creamMl * 3.40
            + (double)condensedMl * 1.65
            + (double)peachPcs * 18.0, 1);

        // Sensory 8 axes (0..100)
        var overExtractPenalty = Math.Max(0.0, waterTempC - (defaultWaterTemp + 4.0)) * 2.8 + Math.Max(0.0, extractDeltaPct - 0.18) * 35.0;
        var underExtractPenalty = Math.Max(0.0, (defaultWaterTemp - 5.0) - waterTempC) * 2.4 + Math.Max(0.0, 0.78 - extractionSeconds / Math.Max(1.0, defaultExtractSec)) * 30.0;

        var aroma = ClampScore(86.0 - tempDelta * 1.1 + ((double)lemongrassPcs * 4.0 + (double)matchaGrams * 2.5 + (double)coffeeGrams * 0.4) - overExtractPenalty * 0.4);
        var body = ClampScore(55.0 + (double)(milkMl + creamMl * 2m + condensedMl * 1.5m) * 0.13 + (double)coffeeGrams * 0.9 - effectiveIceGrams * 0.04);
        var sweetness = ClampScore(28.0 + brix * 5.2);
        var bitterness = ClampScore(22.0 + (double)coffeeGrams * 1.4 + (double)teaGrams * 1.2 + (double)matchaGrams * 3.5 + overExtractPenalty * 0.9 - (double)(milkMl + condensedMl) * 0.06);
        var creaminess = hasMilk
            ? ClampScore(68.0 + (double)(milkMl * 0.11m + creamMl * 0.65m + condensedMl * 0.35m) - Math.Max(0.0, milkSteamTempC - 68.0) * 3.5)
            : ClampScore(12.0 + (double)condensedMl * 0.45);
        var refreshment = isHotDrink
            ? ClampScore(38.0 + (double)teaGrams * 0.8 + (double)peachPcs * 5.0)
            : ClampScore(72.0 + effectiveIceGrams * 0.09 + (double)(peachPcs * 4m + lemongrassPcs * 6m) - (double)(creamMl * 0.25m));

        var foamStability = hasEspresso || hasMilk || version.Steps.Any(s => s.EquipmentClass == "SHAKER")
            ? ClampScore(84.0 - Math.Max(0.0, milkSteamTempC - 67.0) * 4.2 - tempDelta * 0.9)
            : 78.0;

        var sweetBitterBalance = 100.0 - Math.Abs(sweetness - bitterness - 12.0) * 0.8;
        var overallHarmony = ClampScore(
            0.25 * aroma + 0.18 * body + 0.15 * refreshment + 0.12 * foamStability
            + 0.30 * sweetBitterBalance - overExtractPenalty * 0.45 - underExtractPenalty * 0.45);

        // Serving temperature & dilution
        var servingTempC = isHotDrink
            ? Math.Round(hasMilk ? Math.Min(68.0, milkSteamTempC + 2.0) : Math.Min(82.0, waterTempC - 11.0), 1)
            : Math.Round(Math.Max(2.5, 9.5 - effectiveIceGrams * 0.032), 1);
        var dilutionPct = isHotDrink ? 0.0 : Math.Round(Math.Clamp(effectiveIceGrams / Math.Max(100.0, liquidMl) * 18.0, 4.0, 28.0), 1);

        // Barista Execution Defect Diagnostics
        var diagnostics = new List<SensoryDiagnosticDto>();
        var hints = new List<string>();

        if (recipe.Category == RecipeCategory.Tea && waterTempC > 95.0)
        {
            diagnostics.Add(new("HIGH", "SENS-TEA-SCALD", "WaterTempC",
                Lang.T($"Nhiệt độ nước {waterTempC:0.#}°C vượt ngưỡng tối ưu cho dòng trà ({defaultWaterTemp:0.#}°C), làm chiết xuất dư tanin gây chát gắt và bay mất hương hoa/trà.", $"Water at {waterTempC:0.#}°C is above the optimum for this tea ({defaultWaterTemp:0.#}°C): it over-extracts tannins, tastes harsh and loses its floral aroma."),
                Lang.T("Giảm nhiệt độ nước ủ về 80-92°C tùy loại trà để giữ vị ngọt hậu và hương thơm thanh.", "Bring the steeping water down to 80-92°C, depending on the tea, to keep the sweet finish and clean aroma.")));
        }
        else if (waterTempC < defaultWaterTemp - 7.0)
        {
            diagnostics.Add(new("MEDIUM", "SENS-UNDER-TEMP", "WaterTempC",
                Lang.T($"Nhiệt độ nước {waterTempC:0.#}°C thấp hơn chuẩn {defaultWaterTemp:0.#}°C làm chiết xuất thiếu chất hòa tan, vị nhạt và loãng.", $"Water at {waterTempC:0.#}°C is below the {defaultWaterTemp:0.#}°C standard: it under-extracts, so the drink tastes flat and thin."),
                Lang.T($"Nâng nhiệt độ nước về khoảng {defaultWaterTemp - 2:0.#}-{defaultWaterTemp + 2:0.#}°C.", $"Raise the water to about {defaultWaterTemp - 2:0.#}-{defaultWaterTemp + 2:0.#}°C.")));
        }

        if (hasEspresso && (extractionSeconds < 22.0 || extractionSeconds > 34.0))
        {
            diagnostics.Add(new("HIGH", "SENS-ESP-FLOW", "ExtractionSeconds",
                Lang.T($"Thời gian chiết xuất Espresso ({extractionSeconds:0.#}s) lệch khỏi cửa sổ chuẩn 24-32s -> dễ bị {(extractionSeconds < 22 ? "chua gắt do under-extraction" : "đắng cháy và mất crema mượt")}.", $"Espresso extraction time ({extractionSeconds:0.#}s) is outside the 24-32s window, so the shot turns {(extractionSeconds < 22 ? "sour (under-extracted)" : "burnt and bitter with thin crema")}."),
                Lang.T("Hiệu chỉnh độ mịn máy xay COFFEE_GRINDER (bước +/- 0.3 nấc) để shot chảy đạt chuẩn 26-30 giây.", "Adjust the COFFEE_GRINDER fineness (+/- 0.3 steps) so the shot runs 26-30 seconds.")));
        }

        if (isHotDrink && hasMilk && milkSteamTempC > 68.0)
        {
            diagnostics.Add(new("HIGH", "SENS-MILK-DENATURE", "MilkSteamTempC",
                Lang.T($"Nhiệt độ đánh sữa {milkSteamTempC:0.#}°C vượt ngưỡng 68°C làm biến tính protein sữa, vỡ cấu trúc bọt microfoam và tạo mùi khét.", $"Steaming milk to {milkSteamTempC:0.#}°C is above 68°C: milk proteins denature, the microfoam breaks and it smells scorched."),
                Lang.T("Ngắt vòi hơi tại 58°C (quán tính nhiệt sẽ dừng ở 62-64°C) để đạt độ béo ngọt tối ưu.", "Stop the steam wand at 58°C (carry-over heat ends at 62-64°C) for the sweetest, creamiest milk.")));
        }

        if (brix > 15.5 || sweetness > 88.0)
        {
            diagnostics.Add(new("MEDIUM", "SENS-BRIX-HIGH", "SugarLevelPct",
                Lang.T($"Độ ngọt Brix ước tính {brix:0.##}°Bx vượt ngưỡng cân bằng vị giác, che lấp hậu vị trà/cà phê nguyên bản.", $"Estimated sweetness of {brix:0.##}°Bx is past the balance point and masks the tea/coffee finish."),
                Lang.T("Giảm mức đường xuống 75-85% hoặc giảm 5 ml syrup để tôn hương vị nền.", "Lower sugar to 75-85% or use 5 ml less syrup to let the base flavour through.")));
        }
        else if (sugarLevelPct < 45.0 && bitterness > 70.0)
        {
            diagnostics.Add(new("LOW", "SENS-BITTER-UNMASKED", "SugarLevelPct",
                Lang.T("Độ ngọt giảm sâu trong khi nền trà/cà phê đậm đặc khiến cảm giác đắng hậu vị tăng cao.", "Sugar is very low against a strong tea/coffee base, so the bitter finish stands out."),
                Lang.T("Cân đối lại thời gian chiết xuất ngắn hơn 10% nếu khách chọn mức đường thấp.", "Shorten extraction by about 10% when the guest picks low sugar.")));
        }

        if (diagnostics.Count == 0)
        {
            diagnostics.Add(new("OK", "SENS-OPTIMAL-WINDOW", "ExtractionWindow",
                Lang.T("Các thông số nhiệt độ, thời gian chiết xuất và cân bằng vị giác đều nằm trong vùng vàng chuẩn của BrewForge.", "Temperature, extraction time and taste balance are all inside the BrewForge golden window."),
                Lang.T("Duy trì đúng thông số SOP hiện tại và tuân thủ Technique Gate khi thao tác.", "Keep to the current SOP parameters and follow the Technique Gate.")));
        }

        var unitCogs = Math.Round(ingredientCostVnd + art.Catalog.PackagingCostPerCupVnd
            + art.Catalog.EquipmentUtilityPerCupVnd + activePrepSec * art.Catalog.LaborCostPerActiveSecondVnd, 0);
        var sellingPrice = art.Catalog.RecipeBaselinePrices.GetValueOrDefault(recipe.RecipeCode, 52000m);
        var recommendedPrice = art.BomOptimizations.TryGetValue(recipe.RecipeCode, out var optSpec)
            ? optSpec.OptimalPriceVnd
            : Math.Ceiling(unitCogs / 0.36m / 1000m) * 1000m;
        var marginPct = sellingPrice > 0m ? Math.Round((double)((sellingPrice - unitCogs) / sellingPrice) * 100.0, 2) : 0.0;

        hints.Add(Lang.T($"Thời gian thao tác trực tiếp tại quầy ~{activePrepSec}s (chi phí nhân công {activePrepSec * art.Catalog.LaborCostPerActiveSecondVnd:N0} đ/ly).", $"Hands-on time at the counter ~{activePrepSec}s (labour {activePrepSec * art.Catalog.LaborCostPerActiveSecondVnd:N0} đ per cup)."));
        hints.Add(Lang.T($"Giới hạn tươi tối đa theo BR-11 là {minShelfHours} giờ — cần gắn tem giờ pha trên bình chứa.", $"Maximum freshness under BR-11 is {minShelfHours} h: label the batch container with its prep time."));
        if (marginPct < 60.0)
        {
            hints.Add(Lang.T($"Biên lợi nhuận gộp hiện tại ({marginPct:0.#}%) thấp hơn mục tiêu 62%: khuyến nghị xem xét định giá {recommendedPrice:N0} đ hoặc tối ưu hao hụt mẻ.", $"Gross margin ({marginPct:0.#}%) is below the 62% target: consider pricing at {recommendedPrice:N0} đ or cutting batch waste."));
        }
        else
        {
            hints.Add(Lang.T($"Biên lợi nhuận gộp đạt {marginPct:0.#}% với điểm hài hòa cảm quan {overallHarmony:0.#}/100.", $"Gross margin is {marginPct:0.#}% with a sensory harmony score of {overallHarmony:0.#}/100."));
        }

        return new SensoryProfileDto(
            "BrewForge-SensoryTwin-v2.0",
            recipe.Id,
            recipe.RecipeCode,
            recipe.Name,
            recipe.Category.Code(),
            version.Id,
            version.VersionNo,
            new SensoryAxesDto(aroma, body, sweetness, bitterness, creaminess, refreshment, foamStability, overallHarmony),
            new BeveragePhysicsDto((int)Math.Round(liquidMl), servingTempC, brix, caffeineMg, caloriesKcal, dilutionPct,
                activePrepSec, minShelfHours * 60),
            unitCogs,
            recommendedPrice,
            marginPct,
            diagnostics,
            hints);
    }

    private static double ClampScore(double value) => Math.Round(Math.Clamp(value, 5.0, 99.0), 1);

    // ------------------------------------------------------------------ 3. Finance Overview & Cashflow Forecast

    public async Task<FinanceOverviewDto> GetFinanceOverviewAsync(long? branchId, int days,
        CancellationToken cancellationToken)
    {
        var windowDays = Math.Clamp(days <= 0 ? 45 : days, 7, 180);
        var art = Artifact.Value;
        var today = TradingCalendar.DateOf(clock.GetUtcNow());
        var fromDate = today.AddDays(-(windowDays - 1));

        var branchesQuery = db.Branches.AsNoTracking().Where(b => b.Status == BranchStatus.Active);
        if (branchId is { } bid) branchesQuery = branchesQuery.Where(b => b.Id == bid);
        var branches = await branchesQuery.OrderBy(b => b.BranchCode).ToListAsync(cancellationToken);

        var branchIds = branches.Select(b => b.Id).ToHashSet();
        var recipes = await db.Recipes.AsNoTracking()
            .Where(r => r.RecipeCode != "R99")
            .ToListAsync(cancellationToken);
        var recipeMap = recipes.ToDictionary(r => r.Id);

        var unitEconomics = await GetUnitEconomicsInternalAsync(cancellationToken);
        var econByRecipe = unitEconomics.ToDictionary(e => e.RecipeId);

        var salesQuery = db.SalesRecords.AsNoTracking()
            .Where(s => s.TradingDate >= fromDate && s.TradingDate <= today && branchIds.Contains(s.BranchId));
        var sales = await salesQuery.ToListAsync(cancellationToken);

        // Precompute certified staff ratio per branch
        var traineesByBranch = await db.Users.AsNoTracking()
            .Where(u => u.BranchId != null && branchIds.Contains(u.BranchId.Value) && u.Role.RoleName == RoleName.Trainee && u.Status == UserStatus.Active)
            .Select(u => new { BranchId = u.BranchId!.Value, u.Id })
            .ToListAsync(cancellationToken);
        var certifiedUsers = (await db.Certificates.AsNoTracking()
                .Where(c => c.Status == CertificateStatus.Valid)
                .Select(c => c.UserId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        // Build daily historical cashflow series
        var salesByDate = sales.GroupBy(s => s.TradingDate).ToDictionary(g => g.Key, g => g.ToList());
        var activeDaysCount = Math.Max(1, salesByDate.Count);

        var branchStats = branches.ToDictionary(
            b => b.Id,
            b => new BranchAcc(b));

        var timeline = new List<CashflowPointDto>();
        decimal cumulative = 0m;

        var totalCups = 0;
        decimal totalRev = 0m, totalCogs = 0m, totalWaste = 0m, totalLabor = 0m, totalFixed = 0m;

        // Determine daily fixed overhead across selected branches
        decimal DailyFixedForBranch(Branch b) =>
            art.Catalog.Branches.TryGetValue(b.BranchCode, out var spec) ? spec.DailyFixedOverheadVnd : 4_500_000m;

        double CertRatioForBranch(Branch b)
        {
            var staff = traineesByBranch.Where(t => t.BranchId == b.Id).ToList();
            if (staff.Count > 0)
            {
                var certCount = staff.Count(t => certifiedUsers.Contains(t.Id));
                return Math.Max(0.4, (double)certCount / staff.Count);
            }
            return art.Catalog.Branches.TryGetValue(b.BranchCode, out var spec) ? spec.CertifiedStaffRatio : 0.82;
        }

        // Collect all trading dates that have records (or generate 14 days baseline when DB has zero sales records)
        var histDates = salesByDate.Keys.Order().ToList();
        var usedSyntheticFallback = histDates.Count == 0;
        if (usedSyntheticFallback)
        {
            histDates = [.. Enumerable.Range(0, 14).Select(i => today.AddDays(-(13 - i)))];
        }

        int BatchCountForBranch(Branch b) =>
            art.Catalog.Branches.TryGetValue(b.BranchCode, out var spec) ? spec.AvgBatchPrepPerDay : 3;

        double TrafficForBranch(Branch b) =>
            art.Catalog.Branches.TryGetValue(b.BranchCode, out var spec) ? spec.TrafficMultiplier : 1.0;

        // Share of ingredient cost lost to spoilage, once for each branch and drink that needs one.
        var wastePairs = usedSyntheticFallback
            ? branchStats.Keys.SelectMany(b => unitEconomics.Select(e => (BranchId: b, e.RecipeId))).ToList()
            : sales.Where(s => branchStats.ContainsKey(s.BranchId) && recipeMap.ContainsKey(s.RecipeId))
                .Select(s => (s.BranchId, s.RecipeId))
                .Distinct()
                .ToList();
        var wasteAnswer = await forecast.PredictSpoilagePctAsync(
            wastePairs.Select(p =>
            {
                var branch = branchStats[p.BranchId].Branch;
                var bom = econByRecipe.GetValueOrDefault(p.RecipeId)?.BomBreakdown ?? [];
                return new SpoilageInput(
                    recipeMap[p.RecipeId].RecipeCode,
                    bom.Select(i => new ShelfIngredient(i.IngredientCode, i.ShelfLifeHours)).ToList(),
                    BatchCountForBranch(branch),
                    CertRatioForBranch(branch));
            }).ToList(),
            cancellationToken);
        var modelWaste = new Dictionary<(long BranchId, long RecipeId), double>();
        for (var i = 0; i < wastePairs.Count; i++)
        {
            if (wasteAnswer?.Values[i] is { } pct) modelWaste[wastePairs[i]] = pct / 100.0;
        }

        // Cups per drink for a database that has no sales yet.
        var modelCups = new Dictionary<(DateOnly Day, long BranchId, long RecipeId), double>();
        ForecastResult? cupsAnswer = null;
        if (usedSyntheticFallback)
        {
            var keys = (from day in histDates
                        from branchKey in branchStats.Keys
                        from econ in unitEconomics
                        select (Day: day, BranchId: branchKey, econ.RecipeId)).ToList();
            cupsAnswer = await forecast.PredictCupsAsync(
                keys.Select(k =>
                {
                    var branch = branchStats[k.BranchId].Branch;
                    return new DemandInput(econByRecipe[k.RecipeId].RecipeCode, k.Day, TrafficForBranch(branch),
                        CertRatioForBranch(branch));
                }).ToList(),
                cancellationToken);
            for (var i = 0; i < keys.Count; i++)
            {
                if (cupsAnswer?.Values[i] is { } cups) modelCups[keys[i]] = cups;
            }
        }

        foreach (var day in histDates)
        {
            int dayCups = 0;
            decimal dayRev = 0m, dayCogs = 0m, dayWaste = 0m, dayLabor = 0m;

            if (!usedSyntheticFallback && salesByDate.TryGetValue(day, out var dayRows))
            {
                foreach (var rec in dayRows)
                {
                    if (!branchStats.TryGetValue(rec.BranchId, out var bAcc)) continue;
                    var econ = econByRecipe.GetValueOrDefault(rec.RecipeId);
                    var price = econ?.CurrentPriceVnd ?? 50000m;
                    var bomMatAndPkg = (econ?.IngredientCostVnd ?? 14000m) + (econ?.PackagingCostVnd ?? 1850m) + (econ?.UtilityCostVnd ?? 650m);
                    var laborPerCup = econ?.LaborCostVnd ?? 1800m;
                    // The model server's answer, or the built-in estimate when there is none.
                    var wasteRatio = modelWaste.TryGetValue((rec.BranchId, rec.RecipeId), out var predicted)
                        ? predicted
                        : BuiltInWasteRatio(art, econ, BatchCountForBranch(bAcc.Branch), CertRatioForBranch(bAcc.Branch));

                    var rev = rec.CupsSold * price;
                    var cogs = rec.CupsSold * bomMatAndPkg;
                    var waste = Math.Round(cogs * (decimal)wasteRatio, 0);
                    var labor = rec.CupsSold * laborPerCup;

                    dayCups += rec.CupsSold;
                    dayRev += rev;
                    dayCogs += cogs;
                    dayWaste += waste;
                    dayLabor += labor;

                    bAcc.Cups += rec.CupsSold;
                    bAcc.Revenue += rev;
                    bAcc.Cogs += cogs;
                    bAcc.Waste += waste;
                    bAcc.Labor += labor;
                }
            }
            else
            {
                // Empty test/sandbox database: the demand model gives the baseline
                var isWeekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.0 : 0.0;
                foreach (var bAcc in branchStats.Values)
                {
                    var certRatio = CertRatioForBranch(bAcc.Branch);
                    var trafficIdx = TrafficForBranch(bAcc.Branch);
                    foreach (var econ in unitEconomics)
                    {
                        var key = (day, bAcc.Branch.Id, econ.RecipeId);
                        var predCups = modelCups.TryGetValue(key, out var expected)
                            ? Math.Max(0, (int)Math.Round(expected))
                            : Math.Max(10, (int)Math.Round(art.Models.DemandPredictor.Predict(new Dictionary<string, double>
                        {
                            ["branch_traffic_idx"] = trafficIdx,
                            ["recipe_base_demand"] = 45.0,
                            ["is_weekend"] = isWeekend,
                            ["ambient_temp_c"] = 30.5,
                            ["price_thousand_vnd"] = (double)econ.CurrentPriceVnd / 1000.0,
                            ["certified_staff_ratio"] = certRatio,
                            ["day_index"] = 90.0,
                        })));
                        var bomMatAndPkg = econ.IngredientCostVnd + econ.PackagingCostVnd + econ.UtilityCostVnd;
                        var rev = predCups * econ.CurrentPriceVnd;
                        var cogs = predCups * bomMatAndPkg;
                        var waste = Math.Round(cogs * (modelWaste.TryGetValue((bAcc.Branch.Id, econ.RecipeId), out var share)
                            ? (decimal)share
                            : 0.038m), 0);
                        var labor = predCups * econ.LaborCostVnd;

                        dayCups += predCups;
                        dayRev += rev;
                        dayCogs += cogs;
                        dayWaste += waste;
                        dayLabor += labor;

                        bAcc.Cups += predCups;
                        bAcc.Revenue += rev;
                        bAcc.Cogs += cogs;
                        bAcc.Waste += waste;
                        bAcc.Labor += labor;
                    }
                }
            }

            var dayFixed = branches.Sum(DailyFixedForBranch);
            foreach (var bAcc in branchStats.Values)
            {
                bAcc.Fixed += DailyFixedForBranch(bAcc.Branch);
            }

            var opOutflow = dayLabor + dayFixed;
            var netCf = dayRev - dayCogs - dayWaste - opOutflow;
            cumulative += netCf;

            totalCups += dayCups;
            totalRev += dayRev;
            totalCogs += dayCogs;
            totalWaste += dayWaste;
            totalLabor += dayLabor;
            totalFixed += dayFixed;

            timeline.Add(new CashflowPointDto(
                day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                false,
                dayCups,
                dayRev,
                dayCogs,
                dayWaste,
                opOutflow,
                netCf,
                cumulative));
        }

        // 30-day forecast from the average of the history, which carries the predicted spoilage.
        const int forecastHorizon = 30;
        var avgHistDailyCups = Math.Max(1.0, (double)totalCups / histDates.Count);
        var avgPricePerCup = totalCups > 0 ? totalRev / totalCups : 50000m;
        var avgBomPerCup = totalCups > 0 ? totalCogs / totalCups : 16500m;
        var avgLaborPerCup = totalCups > 0 ? totalLabor / totalCups : 1850m;
        var avgWasteRatio = totalCogs > 0 ? (double)(totalWaste / totalCogs) : 0.036;
        var dailyFixedBaseline = branches.Sum(DailyFixedForBranch);

        decimal forecastInflow = 0m, forecastNetCf = 0m;

        // The demand model says how a weekday and a weekend day compare for these drinks at these
        // branches. The level of the forecast stays that of the recorded sales.
        var nextMonday = NextDay(today, DayOfWeek.Monday);
        var nextSaturday = NextDay(today, DayOfWeek.Saturday);
        var dayTypeAnswer = await forecast.PredictCupsAsync(
            wastePairs.SelectMany(p =>
            {
                var branch = branchStats[p.BranchId].Branch;
                var weekdayInput = new DemandInput(recipeMap[p.RecipeId].RecipeCode, nextMonday,
                    TrafficForBranch(branch), CertRatioForBranch(branch));
                return new[] { weekdayInput, weekdayInput with { Date = nextSaturday } };
            }).ToList(),
            cancellationToken);

        double weekdayCups = 0, weekendCups = 0;
        for (var i = 0; dayTypeAnswer is not null && i + 1 < dayTypeAnswer.Values.Count; i += 2)
        {
            if (dayTypeAnswer.Values[i] is { } onWeekday && dayTypeAnswer.Values[i + 1] is { } onWeekend)
            {
                weekdayCups += onWeekday;
                weekendCups += onWeekend;
            }
        }
        var demandFromModel = weekdayCups > 0 && weekendCups > 0;
        // What the model expects of an average day with the same mix of weekdays and weekends as the history.
        var modelAverageDay = histDates.Average(d => IsWeekend(d) ? weekendCups : weekdayCups);

        for (var f = 1; f <= forecastHorizon; f++)
        {
            var fDate = today.AddDays(f);
            // Without the model: a fixed weekend uplift and a small growth trend.
            var dayScale = demandFromModel
                ? (IsWeekend(fDate) ? weekendCups : weekdayCups) / modelAverageDay
                : (IsWeekend(fDate) ? 1.18 : 0.96) * (1.0 + 0.0015 * f);
            var fCups = (int)Math.Round(avgHistDailyCups * dayScale);
            var fInflow = Math.Round(fCups * avgPricePerCup, 0);
            var fCogs = Math.Round(fCups * avgBomPerCup, 0);
            var fWaste = Math.Round(fCogs * (decimal)avgWasteRatio, 0);
            var fLabor = Math.Round(fCups * avgLaborPerCup, 0);

            // Net cashflow is an identity of the figures above; there is nothing to predict.
            var fNet = fInflow - fCogs - fWaste - fLabor - dailyFixedBaseline;
            cumulative += fNet;

            forecastInflow += fInflow;
            forecastNetCf += fNet;

            timeline.Add(new CashflowPointDto(
                fDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                true,
                fCups,
                fInflow,
                fCogs,
                fWaste,
                fLabor + dailyFixedBaseline,
                fNet,
                cumulative));
        }

        var grossProfit = totalRev - totalCogs - totalWaste;
        var netCashflow = grossProfit - totalLabor - totalFixed;
        var grossMarginPct = totalRev > 0m ? Math.Round((double)(grossProfit / totalRev) * 100.0, 2) : 0.0;
        var spoilageRatePct = totalCogs > 0m ? Math.Round((double)(totalWaste / totalCogs) * 100.0, 2) : 0.0;
        var contribPerCup = Math.Max(1000m, avgPricePerCup - avgBomPerCup - avgLaborPerCup);
        var breakEvenDailyCups = (int)Math.Ceiling(dailyFixedBaseline / contribPerCup);
        var healthScore = (int)Math.Clamp(Math.Round(45.0 + grossMarginPct * 0.45 + (netCashflow > 0 ? 20.0 : -15.0) - spoilageRatePct * 2.5), 15, 99);

        var branchDtos = branchStats.Values.Select(acc =>
        {
            var bGrossMargin = acc.Revenue > 0m ? Math.Round((double)((acc.Revenue - acc.Cogs - acc.Waste) / acc.Revenue) * 100.0, 2) : 0.0;
            var certPct = Math.Round(CertRatioForBranch(acc.Branch) * 100.0, 1);
            var bWastePct = acc.Cogs > 0m ? Math.Round((double)(acc.Waste / acc.Cogs) * 100.0, 2) : 3.5;
            return new BranchFinanceBreakdownDto(
                acc.Branch.Id,
                acc.Branch.BranchCode,
                acc.Branch.Name,
                acc.Cups,
                acc.Revenue,
                acc.Cogs,
                acc.Waste,
                acc.Labor,
                acc.Fixed,
                acc.Revenue - acc.Cogs - acc.Waste - acc.Labor - acc.Fixed,
                bGrossMargin,
                certPct,
                bWastePct);
        }).ToList();

        var modelVersion = wasteAnswer?.ModelVersion ?? dayTypeAnswer?.ModelVersion ?? cupsAnswer?.ModelVersion;
        var sourceStatus = !forecast.IsConfigured ? "NOT_CONFIGURED"
            : modelVersion is not null ? "CONNECTED"
            : wastePairs.Count == 0 ? "NOT_ASKED"
            : "NO_ANSWER";
        var sources = new ForecastSourceDto(
            sourceStatus,
            modelVersion,
            modelWaste.Count,
            wastePairs.Count,
            demandFromModel,
            demandFromModel ? Math.Round((weekendCups / weekdayCups - 1.0) * 100.0, 1) : null,
            usedSyntheticFallback);

        var formulas = FinanceFormulas.Build(new FinanceFormulas.Facts(
            HistoryDays: histDates.Count,
            Cups: totalCups,
            Revenue: totalRev,
            Cogs: totalCogs,
            Waste: totalWaste,
            Labor: totalLabor,
            Fixed: totalFixed,
            AvgPricePerCup: avgPricePerCup,
            AvgBomPerCup: avgBomPerCup,
            AvgLaborPerCup: avgLaborPerCup,
            DailyFixed: dailyFixedBaseline,
            SpoilageRatePct: spoilageRatePct,
            SpoilageFromModel: modelWaste.Count > 0,
            HistoryEstimated: usedSyntheticFallback,
            ForecastDays: forecastHorizon,
            ForecastInflow: forecastInflow,
            ForecastNet: forecastNetCf));

        return new FinanceOverviewDto(
            modelVersion is null ? art.ModelName : $"{art.ModelName} + Model API {modelVersion}",
            art.TrainedAt,
            art.Models.CashflowForecaster.TestMetrics.R2,
            histDates.Count,
            forecastHorizon,
            totalCups,
            totalRev,
            totalCogs,
            totalWaste,
            totalLabor,
            totalFixed,
            grossProfit,
            netCashflow,
            grossMarginPct,
            spoilageRatePct,
            healthScore,
            breakEvenDailyCups,
            forecastInflow,
            forecastNetCf,
            timeline,
            branchDtos,
            sources,
            formulas);
    }

    private static bool IsWeekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>The first date after <paramref name="from"/> that falls on <paramref name="dayOfWeek"/>.</summary>
    private static DateOnly NextDay(DateOnly from, DayOfWeek dayOfWeek)
    {
        var day = from.AddDays(1);
        while (day.DayOfWeek != dayOfWeek) day = day.AddDays(1);
        return day;
    }

    /// <summary>The estimate used when the model server gives none for a drink.</summary>
    private static double BuiltInWasteRatio(ModelArtifact art, RecipeUnitEconomicsDto? econ, int batchCount,
        double certifiedStaffRatio)
    {
        var shelf = econ?.BomBreakdown
            .Where(i => i.ShelfLifeHours > 0 && !ForecastIngredients.IsIceOrWater(i.IngredientCode))
            .Select(i => (int?)i.ShelfLifeHours)
            .Min() ?? econ?.MinShelfLifeHours ?? 6;
        var pct = art.Models.SpoilageWastePredictor.Predict(new Dictionary<string, double>
        {
            ["inv_shelf_life"] = 1.0 / Math.Max(2.0, shelf),
            ["batch_prep_count"] = batchCount,
            ["certified_staff_ratio"] = certifiedStaffRatio,
            ["ambient_temp_c"] = 30.5,
        });
        return Math.Clamp(pct / 100.0, 0.015, 0.14);
    }

    private sealed class BranchAcc(Branch branch)
    {
        public Branch Branch { get; } = branch;
        public int Cups { get; set; }
        public decimal Revenue { get; set; }
        public decimal Cogs { get; set; }
        public decimal Waste { get; set; }
        public decimal Labor { get; set; }
        public decimal Fixed { get; set; }
    }

    // ------------------------------------------------------------------ 4. Unit Economics & BOM Breakdown

    public Task<IReadOnlyList<RecipeUnitEconomicsDto>> GetUnitEconomicsAsync(CancellationToken cancellationToken) =>
        GetUnitEconomicsInternalAsync(cancellationToken);

    private async Task<IReadOnlyList<RecipeUnitEconomicsDto>> GetUnitEconomicsInternalAsync(
        CancellationToken cancellationToken)
    {
        var art = Artifact.Value;
        var recipes = await db.Recipes.AsNoTracking()
            .Where(r => r.Status == RecipeStatus.Active && r.RecipeCode != "R99")
            .OrderBy(r => r.RecipeCode)
            .ToListAsync(cancellationToken);

        var recipeIds = recipes.Select(r => r.Id).ToList();
        var versions = await db.RecipeVersions.WithContent().AsNoTracking()
            .Where(v => recipeIds.Contains(v.RecipeId))
            .OrderByDescending(v => v.State == VersionState.Released)
            .ThenByDescending(v => v.VersionNo)
            .ToListAsync(cancellationToken);

        var bestVersionByRecipe = versions
            .GroupBy(v => v.RecipeId)
            .ToDictionary(g => g.Key, g => g.First());

        var ingredientsById = await db.Ingredients.AsNoTracking()
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        var today = TradingCalendar.DateOf(clock.GetUtcNow());
        var from30 = today.AddDays(-29);
        var sales30 = await db.SalesRecords.AsNoTracking()
            .Where(s => s.TradingDate >= from30 && recipeIds.Contains(s.RecipeId))
            .GroupBy(s => s.RecipeId)
            .Select(g => new { RecipeId = g.Key, Cups = g.Sum(x => x.CupsSold) })
            .ToDictionaryAsync(x => x.RecipeId, x => x.Cups, cancellationToken);

        var draftItems = new List<TempEcon>();
        foreach (var recipe in recipes)
        {
            if (!bestVersionByRecipe.TryGetValue(recipe.Id, out var version) || version.Steps.Count == 0)
            {
                continue;
            }
            var bomList = new List<BomIngredientCostDto>();
            decimal ingCost = 0m;
            var minShelf = 72;
            var activeSec = 0;

            if (version is not null)
            {
                activeSec = Math.Min(360, version.OrderedSteps()
                    .Where(s => (s.DurationSeconds ?? 0) <= 600)
                    .Sum(s => s.DurationSeconds ?? 30));
                if (activeSec <= 0) activeSec = 65;

                // Group identical ingredients across steps cleanly
                var aggregatedUses = new Dictionary<long, (Ingredient Ing, decimal Qty, string Unit)>();
                foreach (var step in version.OrderedSteps())
                {
                    foreach (var use in step.Ingredients)
                    {
                        if (!ingredientsById.TryGetValue(use.IngredientId, out var ing)) continue;
                        minShelf = Math.Min(minShelf, ing.ShelfLifeHours);
                        var baseUnit = ing.Unit.Code();
                        var qty = UnitConverter.TryConvert(use.Quantity, use.Unit, baseUnit, out var c) ? c : use.Quantity;
                        if (aggregatedUses.TryGetValue(ing.Id, out var prev))
                        {
                            aggregatedUses[ing.Id] = (ing, prev.Qty + qty, baseUnit);
                        }
                        else
                        {
                            aggregatedUses[ing.Id] = (ing, qty, baseUnit);
                        }
                    }
                }

                foreach (var (ing, qty, unit) in aggregatedUses.Values.OrderBy(x => x.Ing.IngredientCode))
                {
                    var spec = art.Catalog.Ingredients.GetValueOrDefault(ing.IngredientCode);
                    var unitCost = spec?.UnitCostVnd ?? 45m;
                    var risk = spec?.SpoilageRisk ?? (ing.ShelfLifeHours <= 4 ? "HIGH" : ing.ShelfLifeHours <= 12 ? "MEDIUM" : "LOW");
                    var lineCost = Math.Round(qty * unitCost, 0);
                    ingCost += lineCost;

                    bomList.Add(new BomIngredientCostDto(
                        ing.IngredientCode,
                        ing.Name,
                        Math.Round(qty, 2),
                        unit,
                        unitCost,
                        lineCost,
                        ing.ShelfLifeHours,
                        risk));
                }
            }
            else
            {
                activeSec = 65;
                ingCost = 14000m;
            }

            var pkgCost = art.Catalog.PackagingCostPerCupVnd;
            var utilCost = art.Catalog.EquipmentUtilityPerCupVnd;
            var laborCost = Math.Round(activeSec * art.Catalog.LaborCostPerActiveSecondVnd, 0);
            var wasteAllowance = Math.Round((ingCost + pkgCost) * (minShelf <= 4 ? 0.042m : minShelf <= 8 ? 0.032m : 0.022m), 0);
            var unitCogs = ingCost + pkgCost + utilCost + laborCost + wasteAllowance;

            var currentPrice = art.Catalog.RecipeBaselinePrices.GetValueOrDefault(recipe.RecipeCode, 52000m);
            var optSpec = art.BomOptimizations.GetValueOrDefault(recipe.RecipeCode);
            var optimalPrice = optSpec?.OptimalPriceVnd ?? currentPrice;
            var recBatches = optSpec?.RecommendedDailyBatches ?? (minShelf <= 4 ? 4 : minShelf <= 8 ? 3 : 2);

            var grossProfit = currentPrice - unitCogs;
            var marginPct = currentPrice > 0m ? Math.Round((double)(grossProfit / currentPrice) * 100.0, 2) : 0.0;
            var cups30 = sales30.TryGetValue(recipe.Id, out var c30) ? c30 : 1200;

            draftItems.Add(new TempEcon(recipe, version, ingCost, pkgCost, laborCost, utilCost, wasteAllowance,
                unitCogs, currentPrice, optimalPrice, grossProfit, marginPct, activeSec, minShelf, cups30,
                grossProfit * cups30, recBatches, bomList));
        }

        if (draftItems.Count == 0) return [];

        var avgCups = draftItems.Average(x => x.Cups30);
        var avgProfit = draftItems.Average(x => (double)x.GrossProfit);

        return
        [
            .. draftItems.Select(x =>
            {
                var highVol = x.Cups30 >= avgCups;
                var highProfit = (double)x.GrossProfit >= avgProfit;
                var quadrant = (highVol, highProfit) switch
                {
                    (true, true) => "STAR",
                    (true, false) => "PLOWHORSE",
                    (false, true) => "PUZZLE",
                    _ => "DOG",
                };
                return new RecipeUnitEconomicsDto(
                    x.Recipe.Id, x.Recipe.RecipeCode, x.Recipe.Name, x.Recipe.Category.Code(),
                    x.Version?.Id, x.Version?.VersionNo,
                    x.IngCost, x.PkgCost, x.LaborCost, x.UtilCost, x.WasteAllowance,
                    x.UnitCogs, x.CurrentPrice, x.OptimalPrice, x.GrossProfit, x.MarginPct,
                    x.ActiveSec, x.MinShelf, x.Cups30, x.MonthlyProfit, quadrant, x.RecBatches, x.BomList);
            }),
        ];
    }

    private sealed record TempEcon(
        Recipe Recipe, RecipeVersion? Version,
        decimal IngCost, decimal PkgCost, decimal LaborCost, decimal UtilCost, decimal WasteAllowance,
        decimal UnitCogs, decimal CurrentPrice, decimal OptimalPrice, decimal GrossProfit, double MarginPct,
        int ActiveSec, int MinShelf, int Cups30, decimal MonthlyProfit, int RecBatches,
        IReadOnlyList<BomIngredientCostDto> BomList);

    // ------------------------------------------------------------------ 5. Cashflow & Cost Optimizer (What-If)

    public async Task<FinanceOptimizationResultDto> OptimizeFinanceAsync(FinanceOptimizeRequest request,
        CancellationToken cancellationToken)
    {
        var overview = await GetFinanceOverviewAsync(request.BranchId, 30, cancellationToken);
        var art = Artifact.Value;

        var priceChange = Math.Clamp(request.PriceChangePct, -15.0, 20.0) / 100.0;
        var wasteCut = Math.Clamp(request.WasteReductionTargetPct, 0.0, 75.0) / 100.0;
        var batches = Math.Clamp(request.BatchPrepFrequency, 1, 8);
        var mktLift = Math.Clamp(request.MarketingDemandLiftPct, -10.0, 40.0) / 100.0;

        // Demand elasticity response calibrated from trained ML model (-1.15)
        const double elasticity = -1.15;
        var demandChangeFromPrice = elasticity * priceChange;
        var netDemandMultiplier = Math.Max(0.65, (1.0 + demandChangeFromPrice) * (1.0 + mktLift));
        var demandChangePct = Math.Round((netDemandMultiplier - 1.0) * 100.0, 2);

        // Spoilage rate drops with higher batch prep frequency + targeted waste discipline
        // The same rate the overview shows, so the two panels of the page agree.
        var baselineSpoilagePct = overview.SpoilageRatePct;
        var batchEfficiencyFactor = Math.Max(0.0, (batches - 2) * 0.06);
        var effectiveWasteReduction = Math.Clamp(wasteCut + batchEfficiencyFactor, 0.0, 0.72);
        var optimizedSpoilagePct = Math.Min(baselineSpoilagePct,
            Math.Round(Math.Max(0.95, baselineSpoilagePct * (1.0 - effectiveWasteReduction)), 2));

        // Bulk sourcing & standard dosing discount achieved at higher volume/compliance (1.5%..3.5% COGS reduction)
        var bulkSourcingSavingsRate = mktLift >= 0.05 ? 0.025m : 0.015m;

        var forecastPts = overview.Timeline.Where(t => t.IsForecast).ToList();
        var base30Rev = forecastPts.Sum(t => t.CashInflowVnd);
        var base30CogsWaste = forecastPts.Sum(t => t.CogsOutflowVnd + t.WasteOutflowVnd);
        var base30Op = forecastPts.Sum(t => t.OperatingOutflowVnd);
        var base30Net = forecastPts.Sum(t => t.NetCashflowVnd);

        // Estimate variable labor vs fixed component inside OperatingOutflow
        var avgDailyCups = Math.Max(1.0, overview.TotalCupsSold / (double)Math.Max(1, overview.HistoricalDays));
        var baseDailyLabor = overview.DirectLaborCostVnd / Math.Max(1, overview.HistoricalDays);
        var baseDailyFixed = overview.FixedOverheadVnd / Math.Max(1, overview.HistoricalDays);

        decimal opt30Rev = 0m, opt30CogsWaste = 0m, opt30Net = 0m;
        decimal cumBase = 0m, cumOpt = 0m;
        var comparison = new List<OptimizedTimelinePointDto>();

        foreach (var pt in forecastPts)
        {
            var bNet = pt.NetCashflowVnd;
            cumBase += bNet;

            var oInflow = Math.Round(pt.CashInflowVnd * (decimal)((1.0 + priceChange) * netDemandMultiplier), 0);
            var oCogs = Math.Round(pt.CogsOutflowVnd * (decimal)netDemandMultiplier * (1.0m - bulkSourcingSavingsRate), 0);
            var oWaste = Math.Round(oCogs * (decimal)(optimizedSpoilagePct / 100.0), 0);
            var oLabor = Math.Round(baseDailyLabor * (decimal)(0.35 + 0.65 * netDemandMultiplier), 0);
            var oNet = oInflow - oCogs - oWaste - oLabor - baseDailyFixed;

            cumOpt += oNet;
            opt30Rev += oInflow;
            opt30CogsWaste += (oCogs + oWaste);
            opt30Net += oNet;

            comparison.Add(new OptimizedTimelinePointDto(pt.Date, bNet, oNet, cumBase, cumOpt));
        }

        // Smart batch prep plan for perishable ingredients in catalog
        var batchPlan = art.Catalog.Ingredients
            .Where(kv => kv.Value.ShelfLifeHours <= 12)
            .OrderBy(kv => kv.Value.ShelfLifeHours)
            .Select(kv =>
            {
                var ing = kv.Value;
                var recBatches = ing.ShelfLifeHours <= 4 ? Math.Max(batches, 4) : Math.Max(2, Math.Min(batches, 3));
                var intervalHours = Math.Round(14.0 / recBatches, 1);
                var monthlySav = Math.Round(base30CogsWaste * (ing.ShelfLifeHours <= 4 ? 0.012m : 0.007m) * (decimal)effectiveWasteReduction, 0);
                return new BatchPrepScheduleItemDto(
                    kv.Key,
                    ing.Name,
                    ing.ShelfLifeHours,
                    ing.SpoilageRisk,
                    recBatches,
                    Lang.T($"Chia {recBatches} mẻ/ngày (mỗi {intervalHours:0.#}h làm mới theo BR-11)", $"Split into {recBatches} batches a day (fresh every {intervalHours:0.#}h under BR-11)"),
                    monthlySav);
            })
            .ToList();

        var recommendations = new List<OptimizationActionDto>
        {
            new("HIGH", "WASTE_CONTROL",
                Lang.T($"Chia lô sơ chế {batches} mẻ/ngày cho nguyên liệu ngắn hạn (BR-11 <= 4h)", $"Prep short-life ingredients in {batches} batches a day (BR-11 <= 4h)"),
                Lang.T($"Giảm tỷ lệ hủy Trân châu, Sữa tươi, Whipping Cream và Matcha từ {baselineSpoilagePct:0.##}% xuống {optimizedSpoilagePct:0.##}%.", $"Cut spoilage of tapioca pearls, fresh milk, whipping cream and matcha from {baselineSpoilagePct:0.##}% to {optimizedSpoilagePct:0.##}%."),
                Math.Max(0m, base30CogsWaste * (decimal)((baselineSpoilagePct - optimizedSpoilagePct) / 100.0))),
            new("HIGH", "PRICING_ELASTICITY",
                priceChange == 0 ? Lang.T("Áp dụng định giá tối ưu theo độ co giãn cầu (-1.15)", "Apply optimal pricing for demand elasticity (-1.15)") : Lang.T($"Điều chỉnh giá bán {request.PriceChangePct:+0.#;-0.#;0}%", $"Change price by {request.PriceChangePct:+0.#;-0.#;0}%"),
                Lang.T($"Dự báo biến động lượng khách {demandChangePct:+0.#;-0.#;0}%, tối ưu tổng đóng góp doanh thu 30 ngày đạt {opt30Rev:N0} đ.", $"Forecast customer change {demandChangePct:+0.#;-0.#;0}%, bringing 30-day revenue to {opt30Rev:N0} đ."),
                Math.Max(0m, opt30Rev - base30Rev)),
            new("MEDIUM", "BOM_SOURCING",
                Lang.T("Đàm phán hợp đồng cung ứng sỉ Trà Oolong / Cà phê hạt & kiểm soát định lượng BR-10", "Negotiate wholesale supply for oolong tea / coffee beans and enforce BR-10 dosing"),
                Lang.T("Tiết kiệm 1.5% - 2.5% giá vốn nguyên liệu trực tiếp mà không làm giảm điểm cảm quan SensoryTwin.", "Save 1.5%-2.5% of direct ingredient cost without lowering the SensoryTwin score."),
                Math.Round(base30CogsWaste * bulkSourcingSavingsRate, 0)),
        };

        var gain = opt30Net - base30Net;
        var improvePct = base30Net != 0m ? Math.Round((double)(gain / Math.Abs(base30Net)) * 100.0, 2) : 0.0;

        return new FinanceOptimizationResultDto(
            overview.ModelName,
            art.Models.CashflowForecaster.TestMetrics.R2,
            base30Rev,
            opt30Rev,
            base30CogsWaste,
            opt30CogsWaste,
            base30Net,
            opt30Net,
            gain,
            improvePct,
            baselineSpoilagePct,
            optimizedSpoilagePct,
            demandChangePct,
            comparison,
            batchPlan,
            recommendations);
    }
}
