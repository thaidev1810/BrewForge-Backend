"""Chạy: pip install -r requirements-dev.txt && python -m pytest -q"""
import json
import os

import pytest
from fastapi.testclient import TestClient

KEY = "test-key-0123456789abcdefghij"
os.environ["MODEL_API_KEY"] = KEY

from app.inference import ModelBundle  # noqa: E402
from app.main import create_app  # noqa: E402

AUTH = {"X-API-Key": KEY}


@pytest.fixture(scope="module")
def client():
    with TestClient(create_app()) as c:
        yield c


def post(client, path, *items):
    response = client.post(path, json={"items": list(items)}, headers=AUTH)
    assert response.status_code == 200, response.text
    return response.json()["results"]


def test_health_needs_no_key_everything_else_does(client):
    assert client.get("/health").json()["status"] == "ok"
    assert client.get("/v1/models").status_code == 401
    assert client.get("/v1/models", headers={"X-API-Key": "sai"}).status_code == 401
    assert client.post("/v1/demand", content=b"khong phai json").status_code == 401
    assert client.get("/v1/models", headers=AUTH).json()["dataSource"].startswith("SIMULATED")
    assert client.get("/docs", headers=AUTH).status_code == 404


def test_short_key_refuses_to_start(monkeypatch):
    monkeypatch.setenv("MODEL_API_KEY", "ngan")
    with pytest.raises(RuntimeError):
        create_app()


def test_demand_follows_inputs(client):
    base = dict(recipeCode="PL01", branchCode="B01", date="2026-11-30")   # thứ Hai
    monday, sunday, busy = post(client, "/v1/demand", base, {**base, "date": "2026-11-29"},
                                {**base, "baseDemand": 85})
    assert monday["ok"] and sunday["predictedCups"] > monday["predictedCups"]
    ratio = busy["predictedCups"] / monday["predictedCups"]
    assert ratio == pytest.approx(85 / 24, rel=0.05)          # nhu cầu gần tỉ lệ với nhu cầu nền
    assert busy["warnings"] == []


def test_demand_unknown_recipe_with_explicit_inputs(client):
    ok, bad = post(client, "/v1/demand",
                   dict(recipeCode="MOI-01", baseDemand=20, isHot=False, branchCode="B02", isWeekend=False),
                   dict(recipeCode="MOI-02", branchCode="B02", isWeekend=False))
    assert ok["ok"] and ok["predictedCups"] > 0
    assert not bad["ok"] and "MOI-02" in bad["error"]


def test_out_of_range_is_clamped_and_reported(client):
    result, = post(client, "/v1/demand", dict(recipeCode="PL01", branchCode="B01", isWeekend=False,
                                              baseDemand=500, dayIndex=999))
    assert result["ok"] and len(result["warnings"]) == 2


def test_spoilage_ignores_ice_and_water(client):
    tea = {"code": "ING-PL-OLONG-XUAN", "shelfLifeHours": 120}
    ice = {"code": "ING-ICE", "shelfLifeHours": 2}
    with_ice, without_ice, only_ice = post(
        client, "/v1/spoilage", dict(branchCode="B01", ingredients=[tea, ice]),
        dict(branchCode="B01", ingredients=[tea]), dict(branchCode="B01", ingredients=[ice]))
    assert with_ice["shelfLifeHoursUsed"] == 120
    assert with_ice["spoilagePct"] == without_ice["spoilagePct"]
    assert not only_ice["ok"]


def test_spoilage_is_monotonic(client):
    def pct(shelf, batches):
        return post(client, "/v1/spoilage", dict(minShelfLifeHours=shelf, batchPrepCount=batches,
                                                 certifiedStaffRatio=0.8))[0]["spoilagePct"]

    by_shelf = [pct(s, 3) for s in (2, 4, 6, 12, 24, 72, 168)]
    assert by_shelf == sorted(by_shelf, reverse=True) and by_shelf[0] > by_shelf[-1]
    by_batch = [pct(4, b) for b in range(1, 9)]
    assert by_batch == sorted(by_batch, reverse=True)


def test_cashflow_is_exact_accounting(client):
    result, = post(client, "/v1/cashflow", dict(branchCode="B01", revenueVnd=20_000_000, cogsVnd=6_000_000,
                                                wasteVnd=200_000, laborVnd=900_000))
    assert result["netCashflowVnd"] == 20_000_000 - 6_000_000 - 200_000 - 900_000 - 6_800_000


@pytest.mark.parametrize("body", [
    {"items": []}, {}, {"items": [{"recipeCode": "PL01", "branchcode": "B01"}]},
    {"items": [{"recipeCode": "PL01", "temperatureC": "nóng"}]},
    {"items": [{"recipeCode": "PL01"}] * 1001},
])
def test_bad_requests_are_rejected(client, body):
    assert client.post("/v1/demand", json=body, headers=AUTH).status_code == 422


def test_nan_and_huge_bodies_are_rejected(client):
    headers = {**AUTH, "Content-Type": "application/json"}
    nan = b'{"items":[{"minShelfLifeHours":NaN,"branchCode":"B01"}]}'
    assert client.post("/v1/spoilage", content=nan, headers=headers).status_code == 422
    assert client.post("/v1/demand", content=b" " * (1024 * 1024 + 1), headers=headers).status_code == 413


def test_corrupt_bundle_fails_self_test(tmp_path):
    from pathlib import Path
    data = json.loads((Path(__file__).parents[1] / "model" / "bundle.json").read_text())
    data["models"]["demand"]["bias"] += 0.1
    path = tmp_path / "bad.json"
    path.write_text(json.dumps(data))
    with pytest.raises(RuntimeError):
        ModelBundle(path)


def test_busy_server_answers_503_and_recovers(client, monkeypatch):
    import app.main as main
    monkeypatch.setattr(main, "MAX_ACTIVE_BATCHES", 0)
    monkeypatch.setattr(main, "QUEUE_TIMEOUT_SECONDS", 0.05)
    with TestClient(main.create_app()) as busy:
        reply = busy.post("/v1/demand", json={"items": [{"recipeCode": "PL01"}]}, headers=AUTH)
        assert reply.status_code == 503 and reply.headers["retry-after"] == "2"
        assert busy.get("/v1/models", headers=AUTH).status_code == 200
