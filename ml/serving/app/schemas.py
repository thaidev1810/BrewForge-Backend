"""Kiểu dữ liệu vào của API. Tên trường dùng camelCase để khớp JSON mặc định của .NET."""
import datetime as dt

from pydantic import BaseModel, ConfigDict, Field

MAX_ITEMS = 1000


class Strict(BaseModel):
    # trường lạ (gõ sai tên) bị từ chối thay vì bị bỏ qua âm thầm; không nhận NaN/Infinity
    model_config = ConfigDict(extra="forbid", allow_inf_nan=False)


class DemandItem(Strict):
    recipeCode: str | None = Field(None, max_length=64)
    branchCode: str | None = Field(None, max_length=64)
    date: dt.date | None = None
    isWeekend: bool | None = None
    baseDemand: float | None = Field(None, gt=0)
    isHot: bool | None = None
    trafficIndex: float | None = Field(None, gt=0)
    certifiedStaffRatio: float | None = Field(None, ge=0, le=1)
    temperatureC: float = Field(30.5, ge=-20, le=60)
    dayIndex: int = Field(90, ge=0)


class Ingredient(Strict):
    code: str = Field(max_length=64)
    shelfLifeHours: float = Field(gt=0)


class SpoilageItem(Strict):
    recipeCode: str | None = Field(None, max_length=64)
    branchCode: str | None = Field(None, max_length=64)
    ingredients: list[Ingredient] | None = Field(None, max_length=60)
    minShelfLifeHours: float | None = Field(None, gt=0)
    batchPrepCount: float | None = Field(None, ge=0)
    certifiedStaffRatio: float | None = Field(None, ge=0, le=1)


class CashflowItem(Strict):
    branchCode: str | None = Field(None, max_length=64)
    revenueVnd: float = Field(ge=0)
    cogsVnd: float = Field(ge=0)
    wasteVnd: float = Field(ge=0)
    laborVnd: float = Field(ge=0)
    fixedOverheadVnd: float | None = Field(None, ge=0)


class DemandRequest(Strict):
    items: list[DemandItem] = Field(min_length=1, max_length=MAX_ITEMS)


class SpoilageRequest(Strict):
    items: list[SpoilageItem] = Field(min_length=1, max_length=MAX_ITEMS)


class CashflowRequest(Strict):
    items: list[CashflowItem] = Field(min_length=1, max_length=MAX_ITEMS)
