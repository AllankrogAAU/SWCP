import os
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any

from fastapi import FastAPI, Request
from pydantic import BaseModel, ConfigDict, Field

from router import DebertaSubmissionRouter

ROUTER_MODE = os.getenv("DEBERTA_ROUTER_MODE", "model")
MODEL_PATH = Path(os.getenv("DEBERTA_MODEL_PATH", "/models/checkpoint-1215"))


@asynccontextmanager
async def lifespan(app: FastAPI):
    if ROUTER_MODE == "model":
        app.state.router = DebertaSubmissionRouter.from_pretrained(MODEL_PATH)
    elif ROUTER_MODE == "stub":
        app.state.router = None
    else:
        raise RuntimeError(f"Unsupported DEBERTA_ROUTER_MODE {ROUTER_MODE!r}.")
    yield


app = FastAPI(lifespan=lifespan)


class RouteRequest(BaseModel):
    model_config = ConfigDict(extra="forbid", populate_by_name=True)

    category: str
    source_code: str = Field(alias="sourceCode")


class RouteResponse(BaseModel):
    route: str


@app.get("/healthz")
def healthz() -> dict[str, str]:
    return {"status": "healthy"}


@app.post("/route", response_model=RouteResponse)
def route(request: RouteRequest, http_request: Request) -> RouteResponse:
    if ROUTER_MODE == "stub":
        return RouteResponse(route="azure")

    model_router: Any = http_request.app.state.router
    return RouteResponse(
        route=model_router.route(request.category, request.source_code)
    )
