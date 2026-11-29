"""BrewForge model API.  Chạy: uvicorn app.main:create_app --factory"""
import asyncio
import hmac
import logging
import os
from pathlib import Path

from fastapi import FastAPI
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from .inference import ItemError, ModelBundle
from .schemas import CashflowRequest, DemandRequest, SpoilageRequest

MAX_BODY_BYTES = 1024 * 1024
# mỗi worker chỉ phân tích và tính 4 batch cùng lúc; batch khác xếp hàng. Giữ RAM ổn định khi bị dồn request.
MAX_ACTIVE_BATCHES = 4
QUEUE_TIMEOUT_SECONDS = 10
MIN_KEY_LENGTH = 24
log = logging.getLogger("uvicorn.error")


class Guard:
    """Chặn request thiếu API key trước khi đọc body, và giới hạn cỡ body (kể cả chunked)."""

    def __init__(self, app, api_key: str):
        self.app = app
        self.key = api_key.encode()
        self.slots = asyncio.Semaphore(MAX_ACTIVE_BATCHES)

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http" or scope["path"] == "/health":
            return await self.app(scope, receive, send)
        headers = dict(scope["headers"])
        if not hmac.compare_digest(headers.get(b"x-api-key", b""), self.key):
            return await JSONResponse({"detail": "thiếu hoặc sai X-API-Key"}, 401)(scope, receive, send)

        # đọc hết body (tối đa MAX_BODY_BYTES) rồi phát lại cho ứng dụng
        chunks, size, more = [], 0, True
        while more:
            message = await receive()
            if message["type"] == "http.disconnect":
                return
            chunks.append(message.get("body", b""))
            size += len(chunks[-1])
            more = message.get("more_body", False)
            if size > MAX_BODY_BYTES:
                return await JSONResponse({"detail": "body quá lớn, hãy chia batch"}, 413)(scope, receive, send)
        pending = [{"type": "http.request", "body": b"".join(chunks), "more_body": False}]

        async def replay():
            return pending.pop() if pending else await receive()

        if scope["method"] != "POST":
            return await self.app(scope, replay, send)
        try:
            await asyncio.wait_for(self.slots.acquire(), QUEUE_TIMEOUT_SECONDS)
        except TimeoutError:
            return await JSONResponse({"detail": "server đang bận, thử lại sau"}, 503,
                                      headers={"Retry-After": "2"})(scope, receive, send)
        try:
            await self.app(scope, replay, send)
        finally:
            self.slots.release()


def create_app() -> FastAPI:
    api_key = os.environ.get("MODEL_API_KEY", "")
    if len(api_key) < MIN_KEY_LENGTH:
        raise RuntimeError(f"Đặt biến môi trường MODEL_API_KEY dài ít nhất {MIN_KEY_LENGTH} ký tự")
    default_path = Path(__file__).resolve().parents[1] / "model" / "bundle.json"
    bundle = ModelBundle(Path(os.environ.get("MODEL_PATH", default_path)))  # tự kiểm tra, sai là không khởi động
    docs = os.environ.get("ENABLE_DOCS") == "1"
    app = FastAPI(title="BrewForge model API", version=bundle.version, redoc_url=None,
                  docs_url="/docs" if docs else None, openapi_url="/openapi.json" if docs else None)
    app.add_middleware(Guard, api_key=api_key)
    # không gửi trả dữ liệu đầu vào trong lỗi (NaN không ghi được ra JSON, batch lớn thì phản hồi phình to)
    @app.exception_handler(RequestValidationError)
    async def invalid(_, error: RequestValidationError):
        detail = [{"loc": e["loc"], "msg": e["msg"]} for e in error.errors()[:20]]
        return JSONResponse({"detail": detail}, 422)

    log.info("model %s: %d món, %d chi nhánh", bundle.version, len(bundle.recipes), len(bundle.branches))

    def run(predict, items) -> dict:
        results = []
        for index, item in enumerate(items):
            try:
                results.append({"index": index, "ok": True, **predict(item)})
            except ItemError as error:
                results.append({"index": index, "ok": False, "error": str(error)})
        return {"modelVersion": bundle.version, "simulatedTrainingData": True, "results": results}

    @app.get("/health")
    def health():
        return {"status": "ok", "modelVersion": bundle.version}

    @app.get("/v1/models")
    def models():
        return {**bundle.info, "recipes": len(bundle.recipes), "branches": sorted(bundle.branches)}

    # def thường (không async): FastAPI chạy trong thread, không khóa vòng lặp sự kiện
    @app.post("/v1/demand")
    def demand(body: DemandRequest):
        return JSONResponse(run(bundle.demand, body.items))

    @app.post("/v1/spoilage")
    def spoilage(body: SpoilageRequest):
        return JSONResponse(run(bundle.spoilage, body.items))

    @app.post("/v1/cashflow")
    def cashflow(body: CashflowRequest):
        return JSONResponse(run(bundle.cashflow, body.items))

    return app
