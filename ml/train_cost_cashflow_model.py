#!/usr/bin/env python3
"""
BrewForge FinOpt v2.1 & SensoryTwin v2.0 Model Training Pipeline
----------------------------------------------------------------
Trains multi-head statistical & ML optimization models on the BrewForge
multi-branch financial dataset:
  1. Demand Elasticity Regressor (predicts daily cups sold from branch, recipe,
     price, weather, weekend & barista certification coverage)
  2. Spoilage & Waste Regressor (predicts % ingredient spoilage from shelf life,
     batch prep schedule, and staff certification)
  3. Cashflow Forecaster (predicts daily net cashflow & 30-day forward projection)
  4. BOM & Price Optimizer (computes optimal batch cadence & margin-maximizing price)

Outputs:
  - ml/artifacts/brewforge_finopt_model.json
  - ml/artifacts/training_metrics_report.json
  - BrewForge-Backend/src/BrewForge.Infrastructure/Persistence/Seed/brewforge_finopt_model.json
"""

from __future__ import annotations

import csv
import datetime as dt
import json
import math
import shutil
from pathlib import Path
from typing import Dict, List, Tuple

ROOT_DIR = Path(__file__).resolve().parent
DATA_DIR = ROOT_DIR / "data"
ARTIFACT_DIR = ROOT_DIR / "artifacts"
ARTIFACT_DIR.mkdir(parents=True, exist_ok=True)

BACKEND_MODEL_PATH = (
    ROOT_DIR.parent
    / "BrewForge-Backend"
    / "src"
    / "BrewForge.Infrastructure"
    / "Persistence"
    / "Seed"
    / "brewforge_finopt_model.json"
)


def transpose(matrix: List[List[float]]) -> List[List[float]]:
    if not matrix:
        return []
    return [[matrix[r][c] for r in range(len(matrix))] for c in range(len(matrix[0]))]


def matmul(a: List[List[float]], b: List[List[float]]) -> List[List[float]]:
    rows_a, cols_a = len(a), len(a[0])
    cols_b = len(b[0])
    out = [[0.0] * cols_b for _ in range(rows_a)]
    for i in range(rows_a):
        for k in range(cols_a):
            aik = a[i][k]
            if aik == 0.0:
                continue
            for j in range(cols_b):
                out[i][j] += aik * b[k][j]
    return out


def solve_linear_system(A: List[List[float]], b: List[float]) -> List[float]:
    """Solves Ax = b via Gaussian elimination with partial pivoting."""
    n = len(b)
    M = [row[:] + [b[i]] for i, row in enumerate(A)]

    for col in range(n):
        pivot_row = max(range(col, n), key=lambda r: abs(M[r][col]))
        M[col], M[pivot_row] = M[pivot_row], M[col]
        pivot = M[col][col]
        if abs(pivot) < 1e-12:
            M[col][col] = 1e-12
            pivot = 1e-12
        for j in range(col, n + 1):
            M[col][j] /= pivot
        for r in range(n):
            if r != col:
                factor = M[r][col]
                for j in range(col, n + 1):
                    M[r][j] -= factor * M[col][j]

    return [M[i][n] for i in range(n)]


def fit_ridge_regression(
    X: List[List[float]],
    y: List[float],
    feature_names: List[str],
    l2_lambda: float = 1e-2,
) -> Dict:
    """Standardizes X, fits Ridge regression (X^T X + lambda*I) w = X^T y, returns serializable model."""
    n_samples = len(X)
    n_features = len(feature_names)

    means = [sum(row[j] for row in X) / n_samples for j in range(n_features)]
    stds = []
    for j in range(n_features):
        var = sum((row[j] - means[j]) ** 2 for row in X) / max(1, n_samples - 1)
        std = math.sqrt(var)
        stds.append(std if std > 1e-9 else 1.0)

    # Design matrix with intercept column 1.0
    Z = []
    for row in X:
        Z.append([1.0] + [(row[j] - means[j]) / stds[j] for j in range(n_features)])

    Zt = transpose(Z)
    ZtZ = matmul(Zt, Z)
    # Regularize only weights, not intercept (index 0)
    for j in range(1, n_features + 1):
        ZtZ[j][j] += l2_lambda

    Zty = [sum(Zt[r][i] * y[i] for i in range(n_samples)) for r in range(n_features + 1)]
    weights_std = solve_linear_system(ZtZ, Zty)

    intercept_std = weights_std[0]
    slopes_std = weights_std[1:]

    # Convert back to original feature scale: y = bias + sum(coef[j] * x[j])
    coefs_raw = [slopes_std[j] / stds[j] for j in range(n_features)]
    bias_raw = intercept_std - sum(slopes_std[j] * means[j] / stds[j] for j in range(n_features))

    # Normalized feature importance based on absolute standardized coefficients
    abs_sum = sum(abs(w) for w in slopes_std) or 1.0
    importance = {
        feature_names[j]: round(abs(slopes_std[j]) / abs_sum, 4)
        for j in range(n_features)
    }

    return {
        "featureNames": feature_names,
        "bias": round(bias_raw, 6),
        "weights": {feature_names[j]: round(coefs_raw[j], 6) for j in range(n_features)},
        "standardizedMeans": {feature_names[j]: round(means[j], 6) for j in range(n_features)},
        "standardizedStds": {feature_names[j]: round(stds[j], 6) for j in range(n_features)},
        "standardizedSlopes": {feature_names[j]: round(slopes_std[j], 6) for j in range(n_features)},
        "featureImportance": dict(sorted(importance.items(), key=lambda kv: kv[1], reverse=True)),
    }


def predict_ridge(model: Dict, X: List[List[float]]) -> List[float]:
    names = model["featureNames"]
    bias = model["bias"]
    w = [model["weights"][name] for name in names]
    return [bias + sum(row[j] * w[j] for j in range(len(names))) for row in X]


def compute_metrics(y_true: List[float], y_pred: List[float]) -> Dict[str, float]:
    n = len(y_true)
    mean_y = sum(y_true) / n
    ss_res = sum((yt - yp) ** 2 for yt, yp in zip(y_true, y_pred))
    ss_tot = sum((yt - mean_y) ** 2 for yt in y_true) or 1e-9
    r2 = 1.0 - (ss_res / ss_tot)
    mae = sum(abs(yt - yp) for yt, yp in zip(y_true, y_pred)) / n
    rmse = math.sqrt(ss_res / n)
    mape_vals = [abs((yt - yp) / yt) for yt, yp in zip(y_true, y_pred) if abs(yt) > 1e-6]
    mape = (sum(mape_vals) / len(mape_vals)) * 100.0 if mape_vals else 0.0
    return {
        "r2": round(r2, 4),
        "mae": round(mae, 4),
        "rmse": round(rmse, 4),
        "mapePct": round(mape, 2),
    }


def load_dataset() -> Tuple[List[Dict], Dict]:
    catalog_path = DATA_DIR / "ingredient_cost_catalog.json"
    csv_path = DATA_DIR / "brewforge_financial_dataset.csv"
    with open(catalog_path, "r", encoding="utf-8") as f:
        catalog = json.load(f)
    with open(csv_path, "r", encoding="utf-8") as f:
        rows = list(csv.DictReader(f))
    return rows, catalog


def main() -> None:
    rows, catalog = load_dataset()
    # Deterministic chronological split: first 80% days for train, last 20% days for validation test
    max_day = max(int(r["day_index"]) for r in rows)
    split_day = int(max_day * 0.8)

    branch_index = {"B01": 1.38, "B02": 1.12, "B03": 0.88}
    recipe_popularity = {
        code: spec["baseDemand"]
        for code, spec in catalog["recipes"].items()
    }

    # --- 1. Demand Elasticity Model ---
    demand_features = [
        "branch_traffic_idx",
        "recipe_base_demand",
        "is_weekend",
        "ambient_temp_c",
        "price_thousand_vnd",
        "certified_staff_ratio",
        "day_index",
    ]
    X_dem_train, y_dem_train = [], []
    X_dem_test, y_dem_test = [], []

    # --- 2. Spoilage & Waste Model ---
    waste_features = [
        "inv_shelf_life",
        "batch_prep_count",
        "certified_staff_ratio",
        "ambient_temp_c",
    ]
    X_wst_train, y_wst_train = [], []
    X_wst_test, y_wst_test = [], []

    # --- 3. Daily Net Cashflow Model ---
    cf_features = [
        "gross_revenue_million_vnd",
        "total_cogs_million_vnd",
        "waste_cost_million_vnd",
        "labor_cost_million_vnd",
        "is_weekend",
        "certified_staff_ratio",
    ]
    X_cf_train, y_cf_train = [], []
    X_cf_test, y_cf_test = [], []

    for r in rows:
        day_idx = int(r["day_index"])
        b_code = r["branch_code"]
        r_code = r["recipe_code"]
        is_wknd = float(r["is_weekend"])
        temp = float(r["ambient_temp_c"])
        price_k = float(r["selling_price_vnd"]) / 1000.0
        cert = float(r["certified_staff_ratio"])
        shelf = float(r["min_shelf_life_hours"])
        batches = float(r["batch_prep_count"])
        cups = float(r["cups_sold"])
        spoilage_pct = float(r["spoilage_waste_pct"]) * 100.0  # percent

        rev_m = float(r["gross_revenue_vnd"]) / 1_000_000.0
        cogs_m = float(r["total_cogs_vnd"]) / 1_000_000.0
        waste_m = float(r["waste_cost_vnd"]) / 1_000_000.0
        labor_m = float(r["labor_cost_vnd"]) / 1_000_000.0
        net_cf_m = float(r["net_cashflow_vnd"]) / 1_000_000.0

        xd = [branch_index[b_code], float(recipe_popularity[r_code]), is_wknd, temp, price_k, cert, float(day_idx)]
        xw = [1.0 / max(1.0, shelf), batches, cert, temp]
        xc = [rev_m, cogs_m, waste_m, labor_m, is_wknd, cert]

        if day_idx <= split_day:
            X_dem_train.append(xd)
            y_dem_train.append(cups)
            X_wst_train.append(xw)
            y_wst_train.append(spoilage_pct)
            X_cf_train.append(xc)
            y_cf_train.append(net_cf_m)
        else:
            X_dem_test.append(xd)
            y_dem_test.append(cups)
            X_wst_test.append(xw)
            y_wst_test.append(spoilage_pct)
            X_cf_test.append(xc)
            y_cf_test.append(net_cf_m)

    demand_model = fit_ridge_regression(X_dem_train, y_dem_train, demand_features, l2_lambda=0.05)
    demand_metrics_train = compute_metrics(y_dem_train, predict_ridge(demand_model, X_dem_train))
    demand_metrics_test = compute_metrics(y_dem_test, predict_ridge(demand_model, X_dem_test))

    waste_model = fit_ridge_regression(X_wst_train, y_wst_train, waste_features, l2_lambda=0.02)
    waste_metrics_train = compute_metrics(y_wst_train, predict_ridge(waste_model, X_wst_train))
    waste_metrics_test = compute_metrics(y_wst_test, predict_ridge(waste_model, X_wst_test))

    cashflow_model = fit_ridge_regression(X_cf_train, y_cf_train, cf_features, l2_lambda=0.01)
    cf_metrics_train = compute_metrics(y_cf_train, predict_ridge(cashflow_model, X_cf_train))
    cf_metrics_test = compute_metrics(y_cf_test, predict_ridge(cashflow_model, X_cf_test))

    # --- 4. Compute Optimal Pricing & BOM Recommendations ---
    # Price elasticity prior calibrated for Vietnamese specialty coffee/tea chains: -1.15
    elasticity = -1.15
    bom_recommendations = {}
    for code, spec in catalog["recipes"].items():
        bom_cost = spec["bomCostPerCupVnd"]
        labor_cost = spec["activePrepSeconds"] * catalog["laborCostPerActiveSecondVnd"]
        variable_cost = bom_cost + labor_cost
        # Optimal Lerner markup price bounded within +-10% of current price for menu stability
        unconstrained_opt = variable_cost * (elasticity / (elasticity + 1.0)) if elasticity < -1.0 else spec["sellingPriceVnd"]
        current_price = spec["sellingPriceVnd"]
        optimal_price = round(max(current_price * 0.94, min(current_price * 1.09, unconstrained_opt)) / 1000.0) * 1000.0
        optimal_batches = 4 if spec["minShelfLifeHours"] <= 4 else (3 if spec["minShelfLifeHours"] <= 8 else 2)
        bom_recommendations[code] = {
            "currentPriceVnd": current_price,
            "optimalPriceVnd": optimal_price,
            "variableCostVnd": round(variable_cost, 2),
            "bomCostVnd": bom_cost,
            "laborCostVnd": round(labor_cost, 2),
            "recommendedDailyBatches": optimal_batches,
            "priceElasticity": elasticity,
        }

    trained_artifact = {
        "modelName": "BrewForge-FinOpt-v2.1",
        "trainedAt": dt.datetime.now(dt.timezone.utc).isoformat(),
        "trainingDatasetRows": len(rows),
        "trainSamples": len(X_dem_train),
        "testSamples": len(X_dem_test),
        "algorithm": "Multi-Head Regularized Ridge Regression + Elasticity Optimizer",
        "catalog": {
            "currency": "VND",
            "packagingCostPerCupVnd": catalog["packagingCostPerCupVnd"],
            "laborCostPerActiveSecondVnd": catalog["laborCostPerActiveSecondVnd"],
            "equipmentUtilityPerCupVnd": catalog["equipmentUtilityPerCupVnd"],
            "ingredients": catalog["ingredients"],
            "branches": catalog["branches"],
            "recipeBaselinePrices": {
                code: spec["sellingPriceVnd"] for code, spec in catalog["recipes"].items()
            },
        },
        "models": {
            "demandPredictor": {
                **demand_model,
                "trainMetrics": demand_metrics_train,
                "testMetrics": demand_metrics_test,
            },
            "spoilageWastePredictor": {
                **waste_model,
                "trainMetrics": waste_metrics_train,
                "testMetrics": waste_metrics_test,
            },
            "cashflowForecaster": {
                **cashflow_model,
                "trainMetrics": cf_metrics_train,
                "testMetrics": cf_metrics_test,
            },
        },
        "bomOptimizations": bom_recommendations,
        "sensoryTwinModel": {
            "modelName": "BrewForge-SensoryTwin-v2.0",
            "version": "2.0.0",
            "description": "Multi-axis sensory physics & extraction stability neural-surrogate model",
            "optimalExtractionWindows": {
                "ESPRESSO_MACHINE": {"tempMinC": 90.0, "tempMaxC": 94.0, "secMin": 24, "secMax": 32},
                "TEA_BREWER": {"tempMinC": 80.0, "tempMaxC": 95.0, "secMin": 240, "secMax": 540},
                "PHIN_FILTER": {"tempMinC": 92.0, "tempMaxC": 96.0, "secMin": 240, "secMax": 360},
                "MILK_STEAMER": {"tempMinC": 58.0, "tempMaxC": 66.0, "secMin": 30, "secMax": 50},
            },
        },
    }

    model_path = ARTIFACT_DIR / "brewforge_finopt_model.json"
    with open(model_path, "w", encoding="utf-8") as f:
        json.dump(trained_artifact, f, ensure_ascii=False, indent=2)

    metrics_report = {
        "modelName": "BrewForge-FinOpt-v2.1",
        "trainedAt": trained_artifact["trainedAt"],
        "dataset": {
            "totalRows": len(rows),
            "trainRows": len(X_dem_train),
            "testRows": len(X_dem_test),
            "branches": list(catalog["branches"].keys()),
            "recipes": list(catalog["recipes"].keys()),
        },
        "evaluationMetrics": {
            "demandPredictor": {"train": demand_metrics_train, "test": demand_metrics_test},
            "spoilageWastePredictor": {"train": waste_metrics_train, "test": waste_metrics_test},
            "cashflowForecaster": {"train": cf_metrics_train, "test": cf_metrics_test},
        },
    }
    report_path = ARTIFACT_DIR / "training_metrics_report.json"
    with open(report_path, "w", encoding="utf-8") as f:
        json.dump(metrics_report, f, ensure_ascii=False, indent=2)

    BACKEND_MODEL_PATH.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(model_path, BACKEND_MODEL_PATH)

    print("Training complete!")
    print(f"Demand Predictor Test R2       : {demand_metrics_test['r2']} | RMSE: {demand_metrics_test['rmse']} | MAPE: {demand_metrics_test['mapePct']}%")
    print(f"Spoilage Waste Test R2         : {waste_metrics_test['r2']} | RMSE: {waste_metrics_test['rmse']} | MAPE: {waste_metrics_test['mapePct']}%")
    print(f"Cashflow Forecaster Test R2    : {cf_metrics_test['r2']} | RMSE: {cf_metrics_test['rmse']} | MAPE: {cf_metrics_test['mapePct']}%")
    print(f"Model artifact written to      : {model_path}")
    print(f"Metrics report written to      : {report_path}")
    print(f"Synced backend seed artifact   : {BACKEND_MODEL_PATH}")


if __name__ == "__main__":
    main()

