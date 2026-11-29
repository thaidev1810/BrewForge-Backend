"""Suy luận thuần Python từ model/bundle.json. Không cần numpy hay scikit-learn."""
import json
import math
from pathlib import Path


class ItemError(ValueError):
    """Lỗi của riêng một dòng trong batch; các dòng khác vẫn được tính."""


class ModelBundle:
    def __init__(self, path: Path):
        data = json.loads(Path(path).read_text(encoding="utf-8"))
        self.version: str = data["version"]
        self.info = {k: data[k] for k in ("version", "trainedAt", "dataSource", "metrics", "ranges")}
        self.ranges: dict = data["ranges"]
        self.recipes: dict = data["recipes"]
        self.branches: dict = data["branches"]
        self.ignored = frozenset(data["ignoredShelfIngredients"])
        demand = data["models"]["demand"]
        self._d_bias = demand["bias"]
        self._d_weights = tuple(demand["weights"].items())
        spoil = data["models"]["spoilage"]
        self._s_bias = spoil["bias"]
        self._s_features = tuple(spoil["featureNames"])
        # mỗi nút: (feature, ngưỡng, trái, phải) hoặc (-1, giá trị lá, 0, 0)
        self._trees = tuple(
            tuple((-1, n["v"], 0, 0) if "v" in n else (n["f"], n["t"], n["l"], n["r"]) for n in tree)
            for tree in spoil["trees"])
        self._golden = data["golden"]
        self.self_test()

    def self_test(self) -> None:
        for name, fn in (("demand", self.demand_raw), ("spoilage", self.spoilage_raw)):
            for case in self._golden[name]:
                got = fn(case["x"])
                if abs(got - case["y"]) > 1e-6:
                    raise RuntimeError(f"model {name} cho kết quả sai: {got} != {case['y']}")

    # ----- model gốc -----
    def demand_raw(self, x: dict) -> float:
        return math.exp(self._d_bias + sum(w * x[f] for f, w in self._d_weights))

    def spoilage_raw(self, x: dict) -> float:
        values = [x[f] for f in self._s_features]
        total = self._s_bias
        for tree in self._trees:
            feature, threshold, left, right = tree[0]
            while feature >= 0:
                feature, threshold, left, right = tree[left if values[feature] <= threshold else right]
            total += threshold
        return total

    # ----- API nghiệp vụ -----
    def _clamp(self, key: str, value: float, warnings: list) -> float:
        low, high = self.ranges[key]
        if value < low or value > high:
            clamped = min(high, max(low, value))
            warnings.append(f"{key}={value:g} ngoài dải {low:g}-{high:g}, đã dùng {clamped:g}")
            return clamped
        return value

    def _recipe(self, code):
        if code is None:
            return None
        recipe = self.recipes.get(code)
        if recipe is None:
            raise ItemError(f"không có món '{code}' trong catalog")
        return recipe

    def _branch(self, code):
        if code is None:
            return None
        branch = self.branches.get(code)
        if branch is None:
            raise ItemError(f"không có chi nhánh '{code}' trong catalog")
        return branch

    @staticmethod
    def _pick(explicit, source, key, label):
        if explicit is not None:
            return explicit
        if source is not None:
            return source[key]
        raise ItemError(f"thiếu {label}")

    def demand(self, item) -> dict:
        warnings: list = []
        # món lạ vẫn dự báo được nếu người gọi gửi đủ baseDemand và isHot
        known = item.baseDemand is not None and item.isHot is not None
        recipe = self.recipes.get(item.recipeCode) if known else self._recipe(item.recipeCode)
        need_branch = item.trafficIndex is None or item.certifiedStaffRatio is None
        branch = self._branch(item.branchCode) if need_branch else None
        base = self._pick(item.baseDemand, recipe, "baseDemand", "recipeCode hoặc baseDemand")
        hot = self._pick(item.isHot, recipe, "isHot", "recipeCode hoặc isHot")
        traffic = self._pick(item.trafficIndex, branch, "trafficIndex", "branchCode hoặc trafficIndex")
        cert = self._pick(item.certifiedStaffRatio, branch, "certifiedStaffRatio",
                          "branchCode hoặc certifiedStaffRatio")
        if item.isWeekend is not None:
            weekend = item.isWeekend
        elif item.date is not None:
            weekend = item.date.weekday() >= 5
        else:
            raise ItemError("thiếu date hoặc isWeekend")
        base = self._clamp("baseDemand", base, warnings)
        traffic = self._clamp("trafficIndex", traffic, warnings)
        cert = self._clamp("certifiedStaffRatio", cert, warnings)
        temp = self._clamp("temperatureC", item.temperatureC, warnings)
        day = self._clamp("dayIndex", item.dayIndex, warnings)
        cups = self.demand_raw({
            "log_base_demand": math.log(base), "log_traffic": math.log(traffic), "is_weekend": float(weekend),
            "temp_delta_cold": (temp - 29.0) * (not hot), "temp_delta_hot": (temp - 29.0) * hot,
            "day_index": day, "certified_staff_ratio": cert})
        return {"predictedCups": round(cups, 2), "warnings": warnings}

    def shelf_life(self, item) -> float:
        """Hạn dùng ngắn nhất, bỏ đá và nước (cách model được huấn luyện)."""
        if item.ingredients:
            hours = [i.shelfLifeHours for i in item.ingredients if i.code not in self.ignored]
            if not hours:
                raise ItemError("ingredients chỉ có đá/nước, không tính được hạn dùng")
            return min(hours)
        if item.minShelfLifeHours is not None:
            return item.minShelfLifeHours
        return self._pick(None, self._recipe(item.recipeCode), "minShelfLifeHours",
                          "ingredients, minShelfLifeHours hoặc recipeCode")

    def spoilage(self, item) -> dict:
        warnings: list = []
        need_branch = item.certifiedStaffRatio is None or item.batchPrepCount is None
        branch = self._branch(item.branchCode) if need_branch else None
        shelf = self._clamp("shelfLifeHours", self.shelf_life(item), warnings)
        cert = self._clamp("certifiedStaffRatio", self._pick(
            item.certifiedStaffRatio, branch, "certifiedStaffRatio", "branchCode hoặc certifiedStaffRatio"), warnings)
        batches = self._clamp("batchPrepCount", self._pick(
            item.batchPrepCount, branch, "batchPrepCount", "branchCode hoặc batchPrepCount"), warnings)
        pct = self.spoilage_raw({"inv_shelf_life": 1.0 / shelf, "batch_prep_count": batches,
                                 "certified_staff_ratio": cert})
        return {"spoilagePct": round(min(14.0, max(1.2, pct)), 3), "shelfLifeHoursUsed": shelf,
                "warnings": warnings}

    def cashflow(self, item) -> dict:
        """Dòng tiền ròng là phép kế toán, không dùng model."""
        branch = self._branch(item.branchCode) if item.fixedOverheadVnd is None else None
        fixed = self._pick(item.fixedOverheadVnd, branch, "dailyFixedOverheadVnd",
                           "branchCode hoặc fixedOverheadVnd")
        gross = item.revenueVnd - item.cogsVnd - item.wasteVnd
        return {"grossProfitVnd": round(gross, 2), "fixedOverheadVnd": fixed,
                "netCashflowVnd": round(gross - item.laborVnd - fixed, 2), "warnings": []}

