"""Huấn luyện model bản triển khai và đóng gói thành model/bundle.json (server không cần scikit-learn).

Khác bản v3: dữ liệu mô phỏng được lấy mẫu phủ kín dải đầu vào backend có thể gửi (nhu cầu nền 1-120,
hạn dùng 2-168 giờ, 1-8 mẻ, tỉ lệ chứng chỉ 0.4-1.0), nên model không bị lạc khi gặp món ngoài tập Phê La.
Doanh số vẫn là MÔ PHỎNG.

Chạy: python serving/tools/export_bundle.py   (cần scikit-learn, numpy, pandas)
"""
import datetime as dt, json, math, random, sys
from pathlib import Path
import numpy as np, pandas as pd, sklearn
from sklearn.ensemble import HistGradientBoostingRegressor
from sklearn.linear_model import PoissonRegressor
from sklearn.pipeline import make_pipeline
from sklearn.preprocessing import StandardScaler

SERVING = Path(__file__).resolve().parents[1]
ML = SERVING.parent
sys.path[:0] = [str(ML / "phela"), str(ML), str(SERVING)]
import build_and_train as bt
import improve_models as im
from generate_dataset import RECIPES as DEMO_RECIPES
from phela_recipes import BACKEND_ALIASES, DRINKS
from app.inference import ModelBundle

SEED, N = 20261129, 120_000
DEMAND_F = im.LOG_FEATS
SPOIL_F = ["inv_shelf_life", "batch_prep_count", "certified_staff_ratio"]  # nhiệt độ không ảnh hưởng hao hụt
RANGES = {"baseDemand": [1.0, 120.0], "trafficIndex": [0.5, 2.0], "temperatureC": [24.0, 35.0],
          "certifiedStaffRatio": [0.4, 1.0], "dayIndex": [0, 107], "shelfLifeHours": [2.0, 168.0],
          "batchPrepCount": [1, 8]}


def uniform(rng, key, n):
    return rng.uniform(*RANGES[key], n)


def coverage_demand(rng, n):
    d = pd.DataFrame(dict(
        recipe_base_demand=np.exp(rng.uniform(0, math.log(RANGES["baseDemand"][1]), n)),
        branch_traffic_idx=uniform(rng, "trafficIndex", n), is_weekend=(rng.random(n) < 2 / 7).astype(int),
        ambient_temp_c=uniform(rng, "temperatureC", n), is_hot=(rng.random(n) < 0.25).astype(int),
        day_index=rng.integers(0, 108, n), certified_staff_ratio=uniform(rng, "certifiedStaffRatio", n)))
    mean = im.oracle_demand(d)
    noise = rng.normal(0, np.sqrt(mean) * 0.6 + mean * 0.05)
    d["cups_sold"] = np.maximum(0, np.round(mean + noise))
    return derive(d)


def derive(d):
    d["log_base_demand"] = np.log(d.recipe_base_demand)
    d["log_traffic"] = np.log(d.branch_traffic_idx)
    d["temp_delta_cold"] = (d.ambient_temp_c - 29.0) * (1 - d.is_hot)
    d["temp_delta_hot"] = (d.ambient_temp_c - 29.0) * d.is_hot
    return d


def coverage_spoilage(rng, n, typical=0.0):
    """typical: tỉ lệ dòng lấy trong dải hay gặp ở quán (dạy kỹ hơn vùng này)."""
    common = np.array([2, 3, 4, 5, 6, 8, 12, 24, 30, 48, 72, 96, 120, 168])
    lo, hi = RANGES["shelfLifeHours"]
    shelf = np.where(rng.random(n) < 0.7, rng.choice(common, n), np.exp(rng.uniform(math.log(lo), math.log(hi), n)))
    d = pd.DataFrame(dict(min_shelf_life_hours=shelf, batch_prep_count=rng.integers(1, 9, n),
                          certified_staff_ratio=uniform(rng, "certifiedStaffRatio", n)))
    k = int(n * typical)
    if k:
        d.loc[:k - 1, "batch_prep_count"] = rng.integers(2, 5, k)
        d.loc[:k - 1, "certified_staff_ratio"] = rng.uniform(0.65, 1.0, k)
        d.loc[:k - 1, "min_shelf_life_hours"] = rng.choice([4, 5, 6, 8, 12, 24, 48, 72, 120], k).astype(float)
    d["inv_shelf_life"] = 1.0 / d.min_shelf_life_hours
    mu = 0.014 + 0.14 / d.min_shelf_life_hours - 0.0055 * (d.batch_prep_count - 1) - 0.018 * d.certified_staff_ratio
    d["spoilage_pct"] = np.clip(mu + rng.uniform(-0.004, 0.006, n), 0.012, 0.14) * 100
    return d


def fit_demand(train):
    return make_pipeline(StandardScaler(), PoissonRegressor(alpha=1e-6, max_iter=3000, tol=1e-8)).fit(
        train[DEMAND_F], train.cups_sold)


def fit_spoilage(train):
    # ràng buộc đơn điệu: hạn càng ngắn hao hụt càng cao; thêm mẻ và thêm chứng chỉ không làm tăng hao hụt
    return HistGradientBoostingRegressor(max_iter=250, max_leaf_nodes=31, learning_rate=0.05, min_samples_leaf=20,
        monotonic_cst=[1, -1, -1], early_stopping=False, random_state=SEED).fit(train[SPOIL_F], train.spoilage_pct)


def catalog(econ):
    recipes = {}
    for d in DRINKS:
        e = econ.set_index("code").loc[d["code"]]
        recipes[d["code"]] = dict(name=d["name"], baseDemand=d["demand"], isHot=bool(d["hot"]),
                                  minShelfLifeHours=float(e.min_shelf), source="phela")
    for alias, code in BACKEND_ALIASES.items():
        recipes[alias] = dict(recipes[code], source=f"phela:{code}")
    for code, r in DEMO_RECIPES.items():
        recipes[code] = dict(name=r["name"], baseDemand=r["baseDemand"], isHot=code in ("R04", "R05"),
                             minShelfLifeHours=float(r["minShelfLifeHours"]), source="demo")
    branches = {k: dict(name=v["name"], trafficIndex=v["trafficMultiplier"],
                        certifiedStaffRatio=v["certifiedStaffRatio"], batchPrepCount=v["avgBatchPrepPerDay"],
                        dailyFixedOverheadVnd=v["dailyFixedOverheadVnd"]) for k, v in bt.BASE["catalog"]["branches"].items()}
    return recipes, branches


def score(y, p):
    return bt.metrics(y, p)


def main():
    rng = np.random.default_rng(SEED)
    econ = bt.economics()
    real = im.make_data(econ, im.MAIN_SEED)          # đúng bộ dữ liệu Phê La đã dùng ở Colab
    real_tr, real_te = im.split(real)
    cov_d, cov_s = coverage_demand(rng, N), coverage_spoilage(rng, N, typical=0.5)
    grid_d, grid_s = coverage_demand(rng, 30_000), coverage_spoilage(rng, 30_000)  # chưa từng dùng để train

    narrow_d, narrow_s = fit_demand(real_tr), fit_spoilage(real_tr)
    demand, spoil = fit_demand(cov_d), fit_spoilage(cov_s)

    report = {}
    for key, wide, narrow, feats, target, oracle, grid in (
            ("demand", demand, narrow_d, DEMAND_F, "cups_sold", im.oracle_demand, grid_d),
            ("spoilage", spoil, narrow_s, SPOIL_F, "spoilage_pct", im.oracle_spoilage, grid_s)):
        truth_grid = oracle(grid)
        # server kẹp hao hụt trong 1.2%-14% như bộ mô phỏng, nên chấm điểm sau khi kẹp
        post = (lambda v: np.clip(v, 1.2, 14.0)) if key == "spoilage" else (lambda v: v)
        report[key] = dict(
            phelaTest=dict(model=score(real_te[target], post(wide.predict(real_te[feats]))),
                           ceiling=score(real_te[target], oracle(real_te))),
            wideRange={name: dict(meanAbsErrorVsTruth=round(float(np.mean(np.abs(post(m.predict(grid[feats])) - truth_grid))), 4),
                                  p99AbsErrorVsTruth=round(float(np.quantile(np.abs(post(m.predict(grid[feats])) - truth_grid), .99)), 4))
                       for name, m in (("deployed", wide), ("trainedOnPhelaOnly", narrow))})

    recipes, branches = catalog(econ)
    d_json = im.export_poisson(demand, DEMAND_F)
    s_json = im.export_trees(spoil, SPOIL_F)
    now = dt.datetime.now(dt.timezone.utc)
    bundle = dict(version=now.strftime("%Y.%m.%d-%H%M"), trainedAt=now.isoformat(),
        dataSource="SIMULATED sales (simulator ranges), real Phe La recipes", sklearnVersion=sklearn.__version__,
        ranges=RANGES, metrics=report, models=dict(demand=d_json, spoilage=s_json), recipes=recipes, branches=branches,
        ignoredShelfIngredients=["ING-ICE", "ING-WATER"], golden={})

    # mẫu đối chứng: service tự so lại khi khởi động
    for key, model, feats, grid in (("demand", demand, DEMAND_F, grid_d), ("spoilage", spoil, SPOIL_F, grid_s)):
        rows = grid.sample(200, random_state=SEED)
        bundle["golden"][key] = [dict(x={f: float(r[f]) for f in feats}, y=float(p))
                                 for (_, r), p in zip(rows.iterrows(), model.predict(rows[feats]))]

    out = SERVING / "model" / "bundle.json"
    out.parent.mkdir(exist_ok=True)
    out.write_text(json.dumps(bundle, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")

    # bộ đọc của server phải khớp sklearn trên toàn bộ lưới kiểm tra
    served = ModelBundle(out)
    for key, model, feats, grid, fn in (("demand", demand, DEMAND_F, grid_d, served.demand_raw),
                                        ("spoilage", spoil, SPOIL_F, grid_s, served.spoilage_raw)):
        own = np.array([fn(r) for r in grid[feats].to_dict("records")])
        diff = float(np.max(np.abs(own - model.predict(grid[feats]))))
        assert diff < 1e-6, f"{key} lệch sklearn: {diff}"
        print(f"{key}: server khớp sklearn trên {len(grid)} dòng, lệch lớn nhất {diff:.2e}")
    print(json.dumps(report, indent=1))
    print(f"bundle: {out} ({out.stat().st_size / 1024:.0f} KB), phiên bản {bundle['version']}")


if __name__ == "__main__":
    main()
