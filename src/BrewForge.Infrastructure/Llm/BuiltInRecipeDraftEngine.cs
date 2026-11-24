using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BrewForge.Application.Recipes.Drafting;

namespace BrewForge.Infrastructure.Llm;

/// <summary>
/// Built-in deterministic beverage synthesis and rule-aware repair engine for
/// UC-06 (Generate AI Draft) and UC-08 (AI Repair). Satisfies
/// <c>recipe-draft.schema.json</c> and all 3-check recipe validation rules
/// (Equipment BR-10, Ordering DAG BR-09, Ingredient Shelf-Life BR-11) whenever
/// an external OpenAI endpoint is not configured.
/// </summary>
internal static partial class BuiltInRecipeDraftEngine
{
    private sealed record CatalogIngredient(string Code, string Name, string Unit, int ShelfLifeHours);

    private sealed record CatalogEquipment(string EquipmentClass, decimal Min, decimal Max, string DosingUnit);

    public static string Complete(DraftModelRequest request)
    {
        var prompt = request.UserPrompt;
        var (ingredients, equipment) = ParseCatalogue(prompt);

        var (drinkName, category) = ParseDrinkHeader(prompt);
        if (prompt.Contains("CURRENT DRAFT:", StringComparison.Ordinal))
        {
            return RepairExistingDraft(prompt, drinkName, category, ingredients, equipment);
        }

        var description = ExtractBetween(prompt, "DESCRIPTION:", "INGREDIENTS");
        return SynthesizeNewDraft(drinkName, category, description, ingredients, equipment);
    }

    private static string RepairExistingDraft(string prompt, string drinkName, string category,
        Dictionary<string, CatalogIngredient> ingredients, Dictionary<string, CatalogEquipment> equipment)
    {
        var jsonSlice = ExtractBetween(prompt, "CURRENT DRAFT:", "VIOLATIONS:");
        JsonObject? current = null;
        try
        {
            current = JsonNode.Parse(jsonSlice)?.AsObject();
        }
        catch (JsonException)
        {
            current = null;
        }

        if (current?["steps"] is not JsonArray rawSteps || rawSteps.Count == 0)
        {
            return SynthesizeNewDraft(drinkName, category, drinkName, ingredients, equipment);
        }

        var steps = new List<JsonObject>();
        var shortShelfUseOrder = new List<(string Code, decimal Qty, string Unit)>();

        for (var idx = 0; idx < rawSteps.Count; idx++)
        {
            if (rawSteps[idx] is not JsonObject src) continue;
            var order = idx + 1;
            var action = src["actionText"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(action) || action.Length < 3) action = $"Perform preparation step {order}";

            var equipClass = src["equipmentClass"]?.GetValueKind() == JsonValueKind.String
                ? src["equipmentClass"]!.GetValue<string>()
                : null;
            if (equipClass is not null && !equipment.ContainsKey(equipClass))
            {
                equipClass = null;
            }
            var equip = equipClass is not null ? equipment[equipClass] : null;

            var gate = src["techniqueGate"]?.GetValueKind() == JsonValueKind.String
                ? src["techniqueGate"]!.GetValue<string>()
                : null;

            var duration = src["durationSeconds"]?.GetValueKind() == JsonValueKind.Number
                ? src["durationSeconds"]!.GetValue<int>()
                : 30;
            // Keep per-step durations bounded so short shelf-life ingredients remain safe (<= 3600s per schema & <= 1.5h)
            duration = Math.Clamp(duration, 10, 1800);
            if (equip?.DosingUnit == "sec")
            {
                duration = (int)Math.Clamp(duration, Math.Ceiling(equip.Min), Math.Floor(equip.Max));
            }

            var fixedIngredients = new JsonArray();
            if (src["ingredients"] is JsonArray rawIngs)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ingNode in rawIngs)
                {
                    if (ingNode is not JsonObject ingObj) continue;
                    var code = ingObj["ingredientCode"]?.GetValue<string>() ?? "";
                    if (!ingredients.TryGetValue(code, out var catIng) || !seen.Add(code)) continue;

                    var qty = ingObj["quantity"]?.GetValue<decimal>() ?? 10m;
                    if (qty <= 0) qty = 10m;

                    if (equip is not null && equip.DosingUnit == catIng.Unit)
                    {
                        qty = Math.Clamp(qty, equip.Min, equip.Max);
                    }

                    // If an ingredient with a short shelf life (<= 6h, e.g. fresh milk/cream/tapioca/ice) was placed
                    // in an early hot/long step, defer it to the finishing step unless we are already on the last step.
                    if (catIng.ShelfLifeHours <= 6 && idx < rawSteps.Count - 1)
                    {
                        shortShelfUseOrder.Add((code, qty, catIng.Unit));
                        continue;
                    }

                    fixedIngredients.Add(new JsonObject
                    {
                        ["ingredientCode"] = code,
                        ["quantity"] = qty,
                        ["unit"] = catIng.Unit,
                    });
                }
            }

            var deps = new JsonArray();
            if (order > 1)
            {
                deps.Add(new JsonObject
                {
                    ["stepOrder"] = order - 1,
                    ["dependencyType"] = "FINISH_TO_START",
                });
            }

            steps.Add(new JsonObject
            {
                ["stepOrder"] = order,
                ["actionText"] = Truncate(action, 500),
                ["equipmentClass"] = equipClass,
                ["techniqueGate"] = gate,
                ["durationSeconds"] = duration,
                ["ingredients"] = fixedIngredients,
                ["dependsOnSteps"] = deps,
            });
        }

        // Attach deferred short-shelf-life ingredients cleanly to the final serving step
        if (steps.Count > 0 && shortShelfUseOrder.Count > 0)
        {
            var lastStep = steps[^1];
            var lastEquipClass = lastStep["equipmentClass"]?.GetValueKind() == JsonValueKind.String
                ? lastStep["equipmentClass"]!.GetValue<string>()
                : null;
            var lastEquip = lastEquipClass is not null ? equipment[lastEquipClass] : null;
            var lastIngredients = lastStep["ingredients"]!.AsArray();
            var existingCodes = lastIngredients
                .Select(node => node?["ingredientCode"]?.GetValue<string>())
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);

            foreach (var (code, qty, unit) in shortShelfUseOrder)
            {
                if (!existingCodes.Add(code)) continue;
                var adjustedQty = qty;
                if (lastEquip is not null && lastEquip.DosingUnit == unit)
                {
                    adjustedQty = Math.Clamp(adjustedQty, lastEquip.Min, lastEquip.Max);
                }
                lastIngredients.Add(new JsonObject
                {
                    ["ingredientCode"] = code,
                    ["quantity"] = adjustedQty,
                    ["unit"] = unit,
                });
            }
        }

        // Guarantee total recipe duration stays under shortest used ingredient shelf-life window
        EnsureShelfLifeCompliance(steps, ingredients);

        var output = new JsonObject
        {
            ["drinkName"] = ClampDrinkName(drinkName),
            ["category"] = NormalizeCategory(category),
            ["servingSizeMl"] = 450,
            ["notes"] = "Repaired automatically by BrewForge SensoryTwin v2.0 Co-Pilot: clamped equipment doses, eliminated dependency cycles, and enforced shelf-life window.",
            ["steps"] = new JsonArray([.. steps]),
        };
        return output.ToJsonString();
    }

    private static string SynthesizeNewDraft(string drinkName, string category, string description,
        Dictionary<string, CatalogIngredient> ingredients, Dictionary<string, CatalogEquipment> equipment)
    {
        var text = $"{drinkName} {description}".ToLowerInvariant();
        var cat = NormalizeCategory(category);

        var steps = new List<JsonObject>();

        string? PickIng(params string[] candidates) =>
            candidates.FirstOrDefault(ingredients.ContainsKey)
            ?? ingredients.Keys.FirstOrDefault();

        string? PickExact(params string[] candidates) =>
            candidates.FirstOrDefault(ingredients.ContainsKey);

        string? PickEquip(params string[] candidates) =>
            candidates.FirstOrDefault(equipment.ContainsKey);

        decimal ClampDose(string? equipClass, string? ingCode, decimal preferred)
        {
            if (ingCode is null || !ingredients.TryGetValue(ingCode, out var ing)) return preferred;
            if (equipClass is not null && equipment.TryGetValue(equipClass, out var eq) && eq.DosingUnit == ing.Unit)
            {
                return Math.Clamp(preferred, eq.Min, eq.Max);
            }
            return preferred;
        }

        JsonObject MakeIng(string code, decimal qty) => new()
        {
            ["ingredientCode"] = code,
            ["quantity"] = qty,
            ["unit"] = ingredients[code].Unit,
        };

        var isHot = text.Contains("nóng") || text.Contains("hot") || text.Contains("latte nóng") || text.Contains("espresso");
        var isMatcha = text.Contains("matcha") || text.Contains("trà xanh") || text.Contains("kem mây") || text.Contains("phan xi păng");
        var isBlended = text.Contains("đá xay") || text.Contains("blend") || text.Contains("freeze") || text.Contains("phan xi păng") || text.Contains("hbh");
        var isPeachOrFruit = text.Contains("đào") || text.Contains("peach") || text.Contains("sả") || text.Contains("cam") || text.Contains("gấm") || text.Contains("lụa đào") || text.Contains("si mơ") || text.Contains("bòng bưởi") || text.Contains("langbiang");
        var isPheLaSteamedMilkTea = (text.Contains("phê la") || text.Contains("sục") || text.Contains("tấm") || text.Contains("khói") || text.Contains("mật nhãn") || text.Contains("nhài sữa")) && ingredients.ContainsKey("ING-PL-BOTSUA");
        var isPhin = text.Contains("phin") || text.Contains("sữa đá") || text.Contains("bạc xỉu") || text.Contains("xỉu vani");
        var isCoffee = cat == "COFFEE" || text.Contains("espresso") || text.Contains("cà phê") || text.Contains("coffee") || text.Contains("latte") || text.Contains("đà lạt") || isPhin;

        var water = PickExact("ING-WATER");
        var syrup = PickExact("ING-PL-DUONG", "ING-SYRUP");
        var ice = PickExact("ING-ICE");
        var milk = PickExact("ING-PL-MEIJI", "ING-MILK");
        var milkBase = PickExact("ING-PL-HHSD", "ING-MILKBASE");

        if (isPheLaSteamedMilkTea)
        {
            var dispenser = PickEquip("AUTO_DISPENSER");
            var steamNozzle = PickEquip("STEAM_NOZZLE_PHELA", "MILK_STEAMER");
            var botSua = PickExact("ING-PL-BOTSUA");
            var hhsd = PickExact("ING-PL-HHSD");
            var duong = PickExact("ING-PL-DUONG", "ING-SYRUP");
            var cotTra = PickExact("ING-PL-OLONG-XUAN", "ING-PL-OLONG-NHAI", "ING-OOLONG");
            var tranChau = PickExact("ING-PL-TRANCHAU", "ING-TAPIOCA");

            var s1 = new JsonArray();
            if (botSua is not null) s1.Add(MakeIng(botSua, ClampDose(dispenser, botSua, 28m)));
            if (hhsd is not null) s1.Add(MakeIng(hhsd, ClampDose(dispenser, hhsd, 70m)));
            if (duong is not null) s1.Add(MakeIng(duong, ClampDose(dispenser, duong, 9m)));
            if (cotTra is not null) s1.Add(MakeIng(cotTra, ClampDose(dispenser, cotTra, 141m)));

            steps.Add(BuildStep(1,
                "Đong theo thứ tự Bột Sữa (28g), Hỗn hợp sữa đặc HHSĐ (70g), Đường nước (9g) và Cốt Trà Ô Long (141g) vào ly giấy 22oz",
                dispenser,
                "Lắc can trà ít nhất 10 nhịp trước khi đong; nếu khách note 0% đường thì thay HHSĐ + đường bằng 40g sữa đặc",
                30, s1, null));

            steps.Add(BuildStep(2,
                "Xả đầu vòi kiểm tra 4 tia và áp suất >= 1.4 bar; nghiêng ly 45 độ ngập 1/3 đầu vòi ở giữa ly, mở xoáy đến 30°C rồi dựng thẳng đi tay 5-7 vòng (1 Giữa - 2 Đáy - 1 Giữa - 1 Mặt) dừng ở 50-60°C",
                steamNozzle,
                "Áp suất >= 1.4 bar; đi tay 5-7 vòng đạt 50-60°C, không cắm sát đáy tránh cháy sữa đặc (lên đường)",
                45, new JsonArray(), (1, "REQUIRES_OUTPUT")));

            steps.Add(BuildStep(3,
                "Dùng thìa inox cán dài khuấy đảo từ trong ra ngoài, cào nhẹ đáy và thành ly kiểm tra bột sữa còn sót hoặc dị vật",
                null,
                "Hỗn hợp hòa quyện đồng nhất, không còn cặn bột sữa",
                25, new JsonArray(), (2, "REQUIRES_OUTPUT")));

            var s4 = new JsonArray();
            if (ice is not null) s4.Add(MakeIng(ice, 160m));
            if (tranChau is not null) s4.Add(MakeIng(tranChau, 60m));
            steps.Add(BuildStep(4,
                "Cho đá viên đầy đến miệng ly (hoặc cách miệng 0.5cm khi có Trân châu Phong Lan), lắc nhẹ ly lấp đầy khoảng trống",
                null,
                "Cốc sạch, đá đầy chuẩn định lượng Phê La",
                20, s4, (3, "FINISH_TO_START")));
        }
        else if (isMatcha)
        {
            var matcha = PickIng("ING-MATCHA", "ING-JASMINE");
            if (isBlended)
            {
                var blender = PickEquip("BLENDER");
                var cream = PickExact("ING-CREAM");
                var step1Ings = new JsonArray();
                if (matcha is not null) step1Ings.Add(MakeIng(matcha, 5m));
                if (milk is not null) step1Ings.Add(MakeIng(milk, ClampDose(blender, milk, 150m)));
                if (syrup is not null) step1Ings.Add(MakeIng(syrup, ClampDose(blender, syrup, 25m)));
                if (ice is not null) step1Ings.Add(MakeIng(ice, 180m));
                steps.Add(BuildStep(1, "Blend matcha powder, fresh milk, syrup and ice until smooth", blender,
                    "Blend until zero ice crystals remain", 45, step1Ings, null));
                if (cream is not null)
                {
                    steps.Add(BuildStep(2, "Top with smooth whipped cream swirl and dust matcha", null,
                        "Hold steady rosette height at 2 cm", 20, new JsonArray(MakeIng(cream, 30m)), (1, "FINISH_TO_START")));
                }
            }
            else
            {
                var steamer = PickEquip("MILK_STEAMER");
                var shaker = PickEquip("SHAKER");
                var step1Ings = new JsonArray();
                if (matcha is not null) step1Ings.Add(MakeIng(matcha, 4m));
                if (water is not null) step1Ings.Add(MakeIng(water, 60m));
                steps.Add(BuildStep(1, "Whisk matcha powder with 75 C hot water into smooth suspension", null,
                    "Whisk in rapid W motion until micro-foam forms", 45, step1Ings, null));

                var s2Ings = new JsonArray();
                if (milk is not null) s2Ings.Add(MakeIng(milk, ClampDose(isHot ? steamer : shaker, milk, isHot ? 200m : 160m)));
                if (!isHot && syrup is not null) s2Ings.Add(MakeIng(syrup, ClampDose(shaker, syrup, 20m)));
                if (!isHot && ice is not null) s2Ings.Add(MakeIng(ice, 140m));
                steps.Add(BuildStep(2, isHot ? "Steam fresh milk to silky microfoam" : "Shake fresh milk, syrup and ice briskly",
                    isHot ? steamer : shaker, isHot ? "Stretch milk to 60-64 C" : "Shake 8 times with crisp snap", 30,
                    s2Ings, (1, "FINISH_TO_START")));

                steps.Add(BuildStep(3, "Pour matcha cleanly over milk layer and serve", null,
                    "Pour steadily over center to preserve two-tone gradient", 20, new JsonArray(), (2, "REQUIRES_OUTPUT")));
            }
        }
        else if (isCoffee)
        {
            if (isPhin)
            {
                var phin = PickEquip("PHIN_FILTER");
                var condensed = PickIng("ING-CONDENSED", "ING-SYRUP");
                var s1Ings = new JsonArray();
                if (condensed is not null) s1Ings.Add(MakeIng(condensed, 32m));
                steps.Add(BuildStep(1, "Measure condensed milk into chilled glass", null, null, 15, s1Ings, null));

                var phinBean = PickIng("ING-PHIN", "ING-ESPBEAN");
                var s2Ings = new JsonArray();
                if (phinBean is not null) s2Ings.Add(MakeIng(phinBean, ClampDose(phin, phinBean, 22m)));
                if (water is not null) s2Ings.Add(MakeIng(water, 85m));
                steps.Add(BuildStep(2, "Brew coffee slowly through standard phin filter", phin,
                    "Bloom 30 s with 20 ml hot water at 94 C", 240, s2Ings, (1, "FINISH_TO_START")));

                var s3Ings = new JsonArray();
                if (milk is not null && text.Contains("bạc xỉu")) s3Ings.Add(MakeIng(milk, 80m));
                if (ice is not null) s3Ings.Add(MakeIng(ice, 120m));
                steps.Add(BuildStep(3, "Whisk coffee extract and fold over ice", null,
                    "Stir vigorously until velvety crema forms", 25, s3Ings, (2, "REQUIRES_OUTPUT")));
            }
            else
            {
                var grinder = PickEquip("COFFEE_GRINDER");
                var espMachine = PickEquip("ESPRESSO_MACHINE");
                var espBean = PickIng("ING-ESPBEAN", "ING-PHIN");
                var s1Ings = new JsonArray();
                if (espBean is not null) s1Ings.Add(MakeIng(espBean, ClampDose(grinder, espBean, 18m)));
                steps.Add(BuildStep(1, "Grind freshly roasted coffee beans to fine espresso setting", grinder,
                    "Check dose weight matches 18 g within +/- 0.2 g", 18, s1Ings, null));

                var s2Ings = new JsonArray();
                if (water is not null) s2Ings.Add(MakeIng(water, 40m));
                steps.Add(BuildStep(2, "Tamp evenly and pull double-shot espresso", espMachine,
                    "Target 26-28 s extraction with tiger-striped crema", 28, s2Ings, (1, "REQUIRES_OUTPUT")));

                if (!text.Trim().Equals("espresso", StringComparison.OrdinalIgnoreCase))
                {
                    var steamer = isHot ? PickEquip("MILK_STEAMER") : PickEquip("SHAKER");
                    var s3Ings = new JsonArray();
                    if (milk is not null) s3Ings.Add(MakeIng(milk, ClampDose(steamer, milk, 200m)));
                    if (!isHot && syrup is not null) s3Ings.Add(MakeIng(syrup, ClampDose(steamer, syrup, 15m)));
                    if (!isHot && ice is not null) s3Ings.Add(MakeIng(ice, 140m));
                    steps.Add(BuildStep(3,
                        isHot ? "Steam fresh milk to glossy microfoam and pour latte art" : "Combine espresso, milk and ice in serving glass",
                        steamer, isHot ? "Milk temp 60-64 C, steady rosetta pour" : "Pour espresso over chilled milk", 35,
                        s3Ings, (2, "REQUIRES_OUTPUT")));
                }
            }
        }
        else
        {
            // Tea or signature iced tea
            var brewer = PickEquip("TEA_BREWER");
            var shaker = PickEquip("SHAKER");
            var teaLeaf = text.Contains("lài") || text.Contains("jasmine")
                ? PickIng("ING-JASMINE", "ING-OOLONG")
                : isPeachOrFruit
                    ? PickIng("ING-BLACKTEA", "ING-OOLONG")
                    : PickIng("ING-OOLONG", "ING-BLACKTEA");

            var s1Ings = new JsonArray();
            if (teaLeaf is not null) s1Ings.Add(MakeIng(teaLeaf, ClampDose(brewer, teaLeaf, 18m)));
            if (water is not null) s1Ings.Add(MakeIng(water, 320m));
            steps.Add(BuildStep(1, "Steep loose tea leaves in temperature-controlled brewer", brewer,
                "Steep at 90 C without pressing leaves", 360, s1Ings, null));

            var s2Ings = new JsonArray();
            var usePeach = PickExact("ING-PEACH");
            var useLemongrass = PickExact("ING-LEMONGRASS");
            if (isPeachOrFruit && useLemongrass is not null)
            {
                s2Ings.Add(MakeIng(useLemongrass, 2m));
            }
            else if (!isPeachOrFruit && milkBase is not null)
            {
                s2Ings.Add(MakeIng(milkBase, 120m));
            }
            steps.Add(BuildStep(2,
                isPeachOrFruit ? "Infuse bruised lemongrass aroma into brewed tea base" : "Blend rich milk tea base while tea is warm",
                null, "Gentle stir to preserve tea aroma", 30, s2Ings, (1, "REQUIRES_OUTPUT")));

            var s3Ings = new JsonArray();
            if (syrup is not null) s3Ings.Add(MakeIng(syrup, ClampDose(shaker, syrup, 25m)));
            if (ice is not null) s3Ings.Add(MakeIng(ice, 160m));
            steps.Add(BuildStep(3, "Shake brewed tea with syrup and ice cubes", shaker,
                "Shake 10 times until shaker frosts", 18, s3Ings, (2, "REQUIRES_OUTPUT")));

            var tapioca = PickExact("ING-TAPIOCA");
            if (isPeachOrFruit && usePeach is not null)
            {
                steps.Add(BuildStep(4, "Pour over chilled glass and garnish with peach slices", null,
                    "Arrange 3 uniform slices on top", 15, new JsonArray(MakeIng(usePeach, 3m)), (3, "FINISH_TO_START")));
            }
            else if (tapioca is not null)
            {
                steps.Add(BuildStep(4, "Add warm tapioca pearls and seal cup cleanly", null,
                    "Scoop drained pearls cleanly along cup base", 15, new JsonArray(MakeIng(tapioca, 50m)), (3, "FINISH_TO_START")));
            }
        }

        EnsureShelfLifeCompliance(steps, ingredients);

        var draft = new JsonObject
        {
            ["drinkName"] = ClampDrinkName(drinkName),
            ["category"] = cat,
            ["servingSizeMl"] = isCoffee && text.Trim().Equals("espresso", StringComparison.OrdinalIgnoreCase) ? 60 : 480,
            ["notes"] = "Generated by BrewForge SensoryTwin v2.0 Co-Pilot: aligned with active equipment dosing bounds (BR-10) and shelf-life limits (BR-11).",
            ["steps"] = new JsonArray([.. steps]),
        };
        return draft.ToJsonString();
    }

    private static JsonObject BuildStep(int order, string action, string? equipmentClass, string? techniqueGate,
        int durationSeconds, JsonArray ings, (int Step, string Type)? dep)
    {
        var deps = new JsonArray();
        if (dep is { } d)
        {
            deps.Add(new JsonObject
            {
                ["stepOrder"] = d.Step,
                ["dependencyType"] = d.Type,
            });
        }
        return new JsonObject
        {
            ["stepOrder"] = order,
            ["actionText"] = action,
            ["equipmentClass"] = equipmentClass,
            ["techniqueGate"] = techniqueGate,
            ["durationSeconds"] = durationSeconds,
            ["ingredients"] = ings,
            ["dependsOnSteps"] = deps,
        };
    }

    private static void EnsureShelfLifeCompliance(List<JsonObject> steps,
        Dictionary<string, CatalogIngredient> ingredients)
    {
        // First use to end duration in seconds must not exceed ingredient ShelfLifeHours * 3600.
        var totalSeconds = steps.Sum(s => s["durationSeconds"]?.GetValue<int>() ?? 0);
        var minShelfSeconds = int.MaxValue;
        foreach (var step in steps)
        {
            foreach (var ing in step["ingredients"]!.AsArray())
            {
                var code = ing?["ingredientCode"]?.GetValue<string>();
                if (code is not null && ingredients.TryGetValue(code, out var info))
                {
                    minShelfSeconds = Math.Min(minShelfSeconds, info.ShelfLifeHours * 3600);
                }
            }
        }

        if (minShelfSeconds == int.MaxValue || totalSeconds <= minShelfSeconds) return;

        var scale = (double)(minShelfSeconds - 30) / Math.Max(1, totalSeconds);
        foreach (var step in steps)
        {
            var dur = step["durationSeconds"]?.GetValue<int>() ?? 30;
            step["durationSeconds"] = Math.Max(5, (int)Math.Floor(dur * scale));
        }
    }

    private static (Dictionary<string, CatalogIngredient> Ingredients, Dictionary<string, CatalogEquipment> Equipment)
        ParseCatalogue(string prompt)
    {
        var ingredients = new Dictionary<string, CatalogIngredient>(StringComparer.Ordinal);
        var equipment = new Dictionary<string, CatalogEquipment>(StringComparer.Ordinal);

        var ingBlock = ExtractBetween(prompt, "INGREDIENTS", "EQUIPMENT");
        foreach (var line in ingBlock.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("- ", StringComparison.Ordinal)) continue;
            var parts = trimmed[2..].Split('|').Select(p => p.Trim()).ToArray();
            if (parts.Length >= 4 && int.TryParse(parts[3], CultureInfo.InvariantCulture, out var shelf))
            {
                ingredients[parts[0]] = new CatalogIngredient(parts[0], parts[1], parts[2], shelf);
            }
        }

        var eqIdx = prompt.IndexOf("EQUIPMENT", StringComparison.Ordinal);
        if (eqIdx >= 0)
        {
            foreach (var line in prompt[eqIdx..].Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("- ", StringComparison.Ordinal)) continue;
                var parts = trimmed[2..].Split('|').Select(p => p.Trim()).ToArray();
                if (parts.Length >= 4
                    && decimal.TryParse(parts[1], CultureInfo.InvariantCulture, out var min)
                    && decimal.TryParse(parts[2], CultureInfo.InvariantCulture, out var max))
                {
                    equipment[parts[0]] = new CatalogEquipment(parts[0], min, max, parts[3]);
                }
            }
        }

        return (ingredients, equipment);
    }

    private static (string DrinkName, string Category) ParseDrinkHeader(string prompt)
    {
        var match = DrinkLineRegex().Match(prompt);
        if (match.Success)
        {
            return (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim());
        }
        return ("Signature Craft Beverage", "TEA");
    }

    private static string ExtractBetween(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0) return "";
        start += startMarker.Length;
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        return end < 0 ? source[start..] : source[start..end];
    }

    private static string ClampDrinkName(string name)
    {
        var clean = name.Trim();
        if (clean.Length < 2) clean = "BrewForge Signature";
        return clean.Length <= 120 ? clean : clean[..120];
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static string NormalizeCategory(string raw) =>
        raw.ToUpperInvariant() switch
        {
            "TEA" => "TEA",
            "COFFEE" => "COFFEE",
            _ => "OTHER",
        };

    [GeneratedRegex(@"DRINK:\s*(.+?)\s*\(category\s+([A-Z]+)\)", RegexOptions.Compiled)]
    private static partial Regex DrinkLineRegex();
}
