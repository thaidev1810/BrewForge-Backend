#!/usr/bin/env python3
"""
BrewForge Financial & Operations Dataset Generator
--------------------------------------------------
Generates realistic multi-branch Vietnamese F&B chain operational records
aligned with SeedData.cs and SeedRecipes.cs (R01..R10, 16 ingredients, 3 branches).

Outputs:
  - ml/data/ingredient_cost_catalog.json
  - ml/data/brewforge_financial_dataset.csv  (3,240 daily branch-recipe records)
"""

from __future__ import annotations

import csv
import datetime as dt
import json
import math
import os
import random
from pathlib import Path

ROOT_DIR = Path(__file__).resolve().parent
DATA_DIR = ROOT_DIR / "data"
DATA_DIR.mkdir(parents=True, exist_ok=True)

SEED = 20261117
DAYS_COUNT = 108

# Exact 16 ingredients from SeedData.cs with realistic Vietnamese wholesale unit costs (VND)
INGREDIENT_CATALOG = {
    "ING-OOLONG": {"name": "Oolong tea leaf", "unit": "g", "unitCostVnd": 360.0, "shelfLifeHours": 8, "spoilageRisk": "MEDIUM"},
    "ING-BLACKTEA": {"name": "Assam black tea leaf", "unit": "g", "unitCostVnd": 280.0, "shelfLifeHours": 8, "spoilageRisk": "MEDIUM"},
    "ING-JASMINE": {"name": "Jasmine green tea leaf", "unit": "g", "unitCostVnd": 310.0, "shelfLifeHours": 6, "spoilageRisk": "MEDIUM"},
    "ING-MATCHA": {"name": "Matcha powder", "unit": "g", "unitCostVnd": 1450.0, "shelfLifeHours": 4, "spoilageRisk": "HIGH"},
    "ING-ESPBEAN": {"name": "Espresso blend coffee bean", "unit": "g", "unitCostVnd": 420.0, "shelfLifeHours": 72, "spoilageRisk": "LOW"},
    "ING-PHIN": {"name": "Robusta ground coffee for phin", "unit": "g", "unitCostVnd": 290.0, "shelfLifeHours": 24, "spoilageRisk": "LOW"},
    "ING-WATER": {"name": "Filtered water", "unit": "ml", "unitCostVnd": 1.2, "shelfLifeHours": 24, "spoilageRisk": "LOW"},
    "ING-MILK": {"name": "Fresh milk", "unit": "ml", "unitCostVnd": 36.0, "shelfLifeHours": 4, "spoilageRisk": "HIGH"},
    "ING-MILKBASE": {"name": "Milk tea base", "unit": "ml", "unitCostVnd": 42.0, "shelfLifeHours": 8, "spoilageRisk": "MEDIUM"},
    "ING-CONDENSED": {"name": "Sweetened condensed milk", "unit": "ml", "unitCostVnd": 58.0, "shelfLifeHours": 48, "spoilageRisk": "LOW"},
    "ING-CREAM": {"name": "Whipping cream", "unit": "ml", "unitCostVnd": 88.0, "shelfLifeHours": 4, "spoilageRisk": "HIGH"},
    "ING-SYRUP": {"name": "Cane sugar syrup", "unit": "ml", "unitCostVnd": 24.0, "shelfLifeHours": 72, "spoilageRisk": "LOW"},
    "ING-TAPIOCA": {"name": "Cooked tapioca pearl", "unit": "g", "unitCostVnd": 52.0, "shelfLifeHours": 4, "spoilageRisk": "HIGH"},
    "ING-ICE": {"name": "Ice cube", "unit": "g", "unitCostVnd": 2.5, "shelfLifeHours": 2, "spoilageRisk": "HIGH"},
    "ING-PEACH": {"name": "Canned peach slice", "unit": "pcs", "unitCostVnd": 2150.0, "shelfLifeHours": 24, "spoilageRisk": "LOW"},
    "ING-LEMONGRASS": {"name": "Lemongrass stalk", "unit": "pcs", "unitCostVnd": 1100.0, "shelfLifeHours": 12, "spoilageRisk": "MEDIUM"},
}

PACKAGING_COST_VND = 1850.0  # Cup + lid + straw + sleeve + napkin
LABOR_COST_PER_ACTIVE_SEC_VND = 22.0  # ~79,200 VND/hr loaded barista cost during active drink assembly
EQUIPMENT_UTILITY_PER_CUP_VND = 650.0

BRANCHES = {
    "B01": {
        "name": "BrewForge Nguyễn Huệ",
        "trafficMultiplier": 1.38,
        "dailyFixedOverheadVnd": 6_800_000.0,
        "certifiedStaffRatio": 0.92,
        "avgBatchPrepPerDay": 4,
    },
    "B02": {
        "name": "BrewForge Thảo Điền",
        "trafficMultiplier": 1.12,
        "dailyFixedOverheadVnd": 4_900_000.0,
        "certifiedStaffRatio": 0.85,
        "avgBatchPrepPerDay": 3,
    },
    "B03": {
        "name": "BrewForge Phú Mỹ Hưng",
        "trafficMultiplier": 0.88,
        "dailyFixedOverheadVnd": 4_200_000.0,
        "certifiedStaffRatio": 0.72,
        "avgBatchPrepPerDay": 2,
    },
}

# Exact BOM quantities & active prep timing matching SeedRecipes.cs
RECIPES = {
    "R01": {
        "name": "Trà sữa Oolong",
        "category": "TEA",
        "sellingPriceVnd": 55000.0,
        "baseDemand": 54,
        "activePrepSeconds": 115,
        "minShelfLifeHours": 4,
        "bom": [("ING-OOLONG", 18), ("ING-WATER", 300), ("ING-MILKBASE", 120), ("ING-SYRUP", 20), ("ING-ICE", 150), ("ING-TAPIOCA", 50)],
    },
    "R02": {
        "name": "Trà đào cam sả",
        "category": "TEA",
        "sellingPriceVnd": 52000.0,
        "baseDemand": 61,
        "activePrepSeconds": 110,
        "minShelfLifeHours": 8,
        "bom": [("ING-BLACKTEA", 20), ("ING-WATER", 350), ("ING-LEMONGRASS", 2), ("ING-SYRUP", 30), ("ING-ICE", 180), ("ING-PEACH", 3)],
    },
    "R03": {
        "name": "Trà sữa hoa lài",
        "category": "TEA",
        "sellingPriceVnd": 49000.0,
        "baseDemand": 42,
        "activePrepSeconds": 85,
        "minShelfLifeHours": 6,
        "bom": [("ING-JASMINE", 16), ("ING-WATER", 300), ("ING-MILKBASE", 100), ("ING-SYRUP", 15), ("ING-ICE", 150)],
    },
    "R04": {
        "name": "Matcha latte nóng",
        "category": "TEA",
        "sellingPriceVnd": 59000.0,
        "baseDemand": 36,
        "activePrepSeconds": 105,
        "minShelfLifeHours": 4,
        "bom": [("ING-MATCHA", 4), ("ING-WATER", 60), ("ING-MILK", 200)],
    },
    "R05": {
        "name": "Espresso",
        "category": "COFFEE",
        "sellingPriceVnd": 39000.0,
        "baseDemand": 48,
        "activePrepSeconds": 43,
        "minShelfLifeHours": 24,
        "bom": [("ING-ESPBEAN", 18), ("ING-WATER", 40)],
    },
    "R06": {
        "name": "Cà phê latte",
        "category": "COFFEE",
        "sellingPriceVnd": 54000.0,
        "baseDemand": 52,
        "activePrepSeconds": 103,
        "minShelfLifeHours": 4,
        "bom": [("ING-ESPBEAN", 18), ("ING-WATER", 40), ("ING-MILK", 220)],
    },
    "R07": {
        "name": "Cà phê sữa đá",
        "category": "COFFEE",
        "sellingPriceVnd": 42000.0,
        "baseDemand": 74,
        "activePrepSeconds": 75,
        "minShelfLifeHours": 24,
        "bom": [("ING-CONDENSED", 30), ("ING-PHIN", 22), ("ING-WATER", 90), ("ING-ICE", 120)],
    },
    "R08": {
        "name": "Bạc xỉu",
        "category": "COFFEE",
        "sellingPriceVnd": 45000.0,
        "baseDemand": 58,
        "activePrepSeconds": 80,
        "minShelfLifeHours": 4,
        "bom": [("ING-CONDENSED", 35), ("ING-MILK", 80), ("ING-PHIN", 18), ("ING-WATER", 60), ("ING-ICE", 120)],
    },
    "R09": {
        "name": "Cold brew cam sả",
        "category": "COFFEE",
        "sellingPriceVnd": 58000.0,
        "baseDemand": 28,
        "activePrepSeconds": 95,
        "minShelfLifeHours": 12,
        "bom": [("ING-PHIN", 60), ("ING-WATER", 600), ("ING-SYRUP", 20), ("ING-LEMONGRASS", 1), ("ING-ICE", 150)],
    },
    "R10": {
        "name": "Matcha đá xay",
        "category": "OTHER",
        "sellingPriceVnd": 64000.0,
        "baseDemand": 39,
        "activePrepSeconds": 60,
        "minShelfLifeHours": 4,
        "bom": [("ING-MILK", 150), ("ING-MATCHA", 5), ("ING-SYRUP", 25), ("ING-ICE", 200), ("ING-CREAM", 30)],
    },
}


def compute_bom_cost(recipe_code: str) -> float:
    recipe = RECIPES[recipe_code]
    ingredient_cost = sum(INGREDIENT_CATALOG[code]["unitCostVnd"] * qty for code, qty in recipe["bom"])
    return round(ingredient_cost + PACKAGING_COST_VND + EQUIPMENT_UTILITY_PER_CUP_VND, 2)


def main() -> None:
    rng = random.Random(SEED)

    # Save catalog JSON
    catalog_payload = {
        "generatedAt": dt.datetime.now(dt.timezone.utc).isoformat(),
        "currency": "VND",
        "packagingCostPerCupVnd": PACKAGING_COST_VND,
        "laborCostPerActiveSecondVnd": LABOR_COST_PER_ACTIVE_SEC_VND,
        "equipmentUtilityPerCupVnd": EQUIPMENT_UTILITY_PER_CUP_VND,
        "ingredients": INGREDIENT_CATALOG,
        "branches": BRANCHES,
        "recipes": {
            code: {
                **spec,
                "bomCostPerCupVnd": compute_bom_cost(code),
            }
            for code, spec in RECIPES.items()
        },
    }
    catalog_path = DATA_DIR / "ingredient_cost_catalog.json"
    with open(catalog_path, "w", encoding="utf-8") as f:
        json.dump(catalog_payload, f, ensure_ascii=False, indent=2)

    # Generate 3,240 daily rows (3 branches * 10 recipes * 108 days)
    start_date = dt.date(2026, 8, 1)
    csv_path = DATA_DIR / "brewforge_financial_dataset.csv"
    fieldnames = [
        "date",
        "day_index",
        "branch_code",
        "recipe_code",
        "category",
        "is_weekend",
        "ambient_temp_c",
        "selling_price_vnd",
        "bom_cost_vnd",
        "min_shelf_life_hours",
        "batch_prep_count",
        "certified_staff_ratio",
        "cups_sold",
        "spoilage_waste_pct",
        "gross_revenue_vnd",
        "total_cogs_vnd",
        "waste_cost_vnd",
        "labor_cost_vnd",
        "fixed_overhead_vnd",
        "net_cashflow_vnd",
    ]

    rows = []
    for day_idx in range(DAYS_COUNT):
        current_date = start_date + dt.timedelta(days=day_idx)
        is_weekend = 1 if current_date.weekday() >= 5 else 0
        # Saigon ambient temperature pattern: 27..35 C
        ambient_temp = round(29.8 + 2.4 * math.sin(day_idx / 11.0) + rng.uniform(-1.3, 1.5), 2)

        for branch_code, b_info in BRANCHES.items():
            allocated_fixed_per_recipe = round(b_info["dailyFixedOverheadVnd"] / len(RECIPES), 2)
            for recipe_code, r_info in RECIPES.items():
                bom_cost = compute_bom_cost(recipe_code)
                price = r_info["sellingPriceVnd"]
                shelf_life = r_info["minShelfLifeHours"]
                batches = b_info["avgBatchPrepPerDay"]
                cert_ratio = min(1.0, max(0.5, b_info["certifiedStaffRatio"] + rng.uniform(-0.04, 0.04)))

                # Demand physics:
                # Base demand * branch multiplier * weekend effect * temp effect (cold drinks boost in heat) * cert quality boost
                weekend_factor = 1.24 if is_weekend else 1.0
                cold_drink_bonus = 1.0 + (0.018 * (ambient_temp - 29.0) if recipe_code != "R04" and recipe_code != "R05" else -0.008 * (ambient_temp - 29.0))
                trend_factor = 1.0 + 0.0012 * day_idx
                quality_factor = 0.88 + 0.16 * cert_ratio

                expected_cups = (
                    r_info["baseDemand"]
                    * b_info["trafficMultiplier"]
                    * weekend_factor
                    * cold_drink_bonus
                    * trend_factor
                    * quality_factor
                )
                cups_sold = max(8, int(round(expected_cups + rng.gauss(0, expected_cups * 0.075))))

                # Spoilage waste model:
                # Shorter shelf-life + fewer batches per day + uncertified staff => higher waste
                base_waste = 0.014 + 0.14 / max(2.0, float(shelf_life))
                batch_reduction = 0.0055 * (batches - 1)
                skill_reduction = 0.018 * cert_ratio
                noise = rng.uniform(-0.004, 0.006)
                spoilage_pct = min(0.14, max(0.012, base_waste - batch_reduction - skill_reduction + noise))

                gross_revenue = round(cups_sold * price, 2)
                total_cogs = round(cups_sold * bom_cost, 2)
                waste_cost = round(total_cogs * spoilage_pct, 2)
                labor_cost = round(cups_sold * r_info["activePrepSeconds"] * LABOR_COST_PER_ACTIVE_SEC_VND, 2)
                net_cashflow = round(gross_revenue - total_cogs - waste_cost - labor_cost - allocated_fixed_per_recipe, 2)

                rows.append({
                    "date": current_date.isoformat(),
                    "day_index": day_idx,
                    "branch_code": branch_code,
                    "recipe_code": recipe_code,
                    "category": r_info["category"],
                    "is_weekend": is_weekend,
                    "ambient_temp_c": ambient_temp,
                    "selling_price_vnd": price,
                    "bom_cost_vnd": bom_cost,
                    "min_shelf_life_hours": shelf_life,
                    "batch_prep_count": batches,
                    "certified_staff_ratio": round(cert_ratio, 4),
                    "cups_sold": cups_sold,
                    "spoilage_waste_pct": round(spoilage_pct, 5),
                    "gross_revenue_vnd": gross_revenue,
                    "total_cogs_vnd": total_cogs,
                    "waste_cost_vnd": waste_cost,
                    "labor_cost_vnd": labor_cost,
                    "fixed_overhead_vnd": allocated_fixed_per_recipe,
                    "net_cashflow_vnd": net_cashflow,
                })

    with open(csv_path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(rows)

    print(f"Generated ingredient cost catalog: {catalog_path}")
    print(f"Generated financial dataset: {csv_path} ({len(rows)} rows)")


if __name__ == "__main__":
    main()

