"""Đo tải:  MODEL_API_KEY=... python tools/bench.py http://127.0.0.1:8000   (cần httpx)"""
import asyncio, os, statistics, sys, time
import httpx

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8000"
SECONDS = float(os.environ.get("BENCH_SECONDS", "10"))
DEMAND = {"recipeCode": "PL01", "branchCode": "B01", "isWeekend": False}
SPOIL = {"branchCode": "B01", "ingredients": [{"code": "ING-PL-OLONG-XUAN", "shelfLifeHours": 120},
         {"code": "ING-PL-HHSD", "shelfLifeHours": 72}, {"code": "ING-ICE", "shelfLifeHours": 2}]}
CASES = [("demand, 1 dòng", "/v1/demand", DEMAND, 1, 16), ("spoilage, 1 dòng", "/v1/spoilage", SPOIL, 1, 16),
         ("spoilage, 100 dòng", "/v1/spoilage", SPOIL, 100, 8), ("spoilage, 1000 dòng", "/v1/spoilage", SPOIL, 1000, 2),
         ("spoilage, 1000 dòng, 16 luồng", "/v1/spoilage", SPOIL, 1000, 16)]


async def run(client, path, item, rows, concurrency):
    body, times, errors = {"items": [item] * rows}, [], 0
    end = time.perf_counter() + SECONDS

    async def worker():
        nonlocal errors
        while time.perf_counter() < end:
            start = time.perf_counter()
            try:
                reply = await client.post(path, json=body)
                ok = reply.status_code == 200 and all(r["ok"] for r in reply.json()["results"])
            except httpx.HTTPError:
                ok = False
            if ok:
                times.append((time.perf_counter() - start) * 1000)
            else:
                errors += 1

    started = time.perf_counter()
    await asyncio.gather(*(worker() for _ in range(concurrency)))
    return times, errors, time.perf_counter() - started


async def main():
    headers = {"X-API-Key": os.environ["MODEL_API_KEY"]}
    async with httpx.AsyncClient(base_url=URL, headers=headers, timeout=60) as client:
        for name, path, item, rows, concurrency in CASES:
            times, errors, elapsed = await run(client, path, item, rows, concurrency)
            q = statistics.quantiles(times, n=100)
            print(f"{name:32s} luồng={concurrency:<3d} {len(times)/elapsed:8.1f} req/s {len(times)*rows/elapsed:9.0f} dòng/s"
                  f"  p50={q[49]:7.1f}ms p95={q[94]:7.1f}ms p99={q[98]:7.1f}ms lỗi={errors}")


asyncio.run(main())
