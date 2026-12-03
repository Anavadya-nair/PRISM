"""Stateless scoring service. Loads versioned artefacts at start-up; stores nothing.

Run:  uvicorn prism_ml.api.main:app --port 8000
"""

from __future__ import annotations

import hashlib
import json
import logging
from contextlib import asynccontextmanager

import joblib
import pandas as pd
from fastapi import FastAPI, HTTPException

from ..config import ARTIFACTS_DIR
from ..risk.features import FEATURES, build_features, history_to_frames
from ..risk.model import band_of
from .schemas import (FraudScoreRequest, FraudScoreResponse, Health, RiskBatchRequest, RiskBatchResponse,
                      RiskScoreRequest, RiskScoreResponse)

log = logging.getLogger("prism_ml.api")
_state: dict = {"risk": None, "risk_meta": None, "fraud": None, "fraud_meta": None}


def load_models() -> None:
    for kind in ("risk", "fraud"):
        path = ARTIFACTS_DIR / kind / "model.joblib"
        if path.exists():
            _state[kind] = joblib.load(path)
            _state[f"{kind}_meta"] = json.loads((ARTIFACTS_DIR / kind / "metadata.json").read_text())
            log.info("loaded %s model %s", kind, _state[f"{kind}_meta"]["model_version"])
        else:
            log.warning("no %s model at %s; endpoint will return 503", kind, path)


@asynccontextmanager
async def lifespan(_: FastAPI):
    load_models()
    yield


app = FastAPI(title="PRISM scoring service", version="1.0.0", lifespan=lifespan,
              description="Risk prediction and fraud scoring. Stateless; the .NET backend owns all decisions.")


@app.get("/health", response_model=Health)
def health() -> Health:
    return Health(status="ok",
                  risk_model=_state["risk_meta"]["model_version"] if _state["risk_meta"] else None,
                  fraud_model=_state["fraud_meta"]["model_version"] if _state["fraud_meta"] else None)


@app.get("/v1/models")
def models() -> dict:
    return {"risk": _state["risk_meta"], "fraud": _state["fraud_meta"]}


def _score_risk(reqs: list[RiskScoreRequest]) -> list[RiskScoreResponse]:
    model = _state["risk"]
    if model is None:
        raise HTTPException(503, "risk model not loaded")
    rows = []
    for r in reqs:
        frames = history_to_frames(r.member.model_dump(), r.history.model_dump())
        X = build_features(frames["members"], frames["encounters"], frames["conditions"], frames["observations"],
                           frames["medications"], r.index_date)
        if X.empty:
            raise HTTPException(422, f"member {r.member.member_id} not born by index date")
        rows.append(X)
    X = pd.concat(rows)
    probs = model.predict_proba(X)
    raws = model.predict_raw(X)
    factors = model.explain(X)
    out = []
    for r, (_, x), p, raw, f in zip(reqs, X.iterrows(), probs, raws, factors):
        feats = {k: (None if pd.isna(v) else round(float(v), 4)) for k, v in x[FEATURES].items()}
        snap = hashlib.sha256(json.dumps(feats, sort_keys=True).encode()).hexdigest()
        out.append(RiskScoreResponse(
            member_id=r.member.member_id, model_version=_state["risk_meta"]["model_version"], index_date=r.index_date,
            probability=round(float(p), 4), raw_score=round(float(raw), 4), band=band_of(float(p)), top_factors=f,
            explanation_space=model.explanation_space, feature_snapshot_hash=snap, features=feats))
    return out


@app.post("/v1/risk/score", response_model=RiskScoreResponse)
def risk_score(req: RiskScoreRequest) -> RiskScoreResponse:
    return _score_risk([req])[0]


@app.post("/v1/risk/score-batch", response_model=RiskBatchResponse)
def risk_score_batch(req: RiskBatchRequest) -> RiskBatchResponse:
    return RiskBatchResponse(results=_score_risk(req.items) if req.items else [])


@app.post("/v1/fraud/score", response_model=FraudScoreResponse)
def fraud_score(req: FraudScoreRequest) -> FraudScoreResponse:
    model = _state["fraud"]
    if model is None:
        raise HTTPException(503, "fraud model not loaded")
    from ..fraud.features import claim_level  # local import keeps start-up light

    c, ctx = req.claim, req.context
    claims = pd.DataFrame([{
        "claim_id": c.claim_id, "claimed_amount": c.claimed_amount, "package_benchmark": c.package_benchmark,
        "package_code": c.package_code, "los_days": c.los_days, "submitted_at": pd.Timestamp(c.submitted_at),
        "discharge_date": pd.Timestamp(c.discharge_date), "days_since_inception": c.days_since_inception,
        "diagnosis_code": c.diagnosis_code}])
    items = pd.DataFrame([{"claim_id": c.claim_id, "category": i.category, "amount": i.amount} for i in c.items])
    context = pd.DataFrame([{
        "exact_dup": ctx.exact_dup_count, "near_dup": ctx.near_dup_count, "member_claims_90d": ctx.member_claims_90d,
        "prov_claims_30d": ctx.provider.claims_30d, "prov_mean_amount_30d": ctx.provider.mean_amount_30d,
        "prov_high_value_share_30d": ctx.provider.high_value_share_30d, "specialty": ctx.provider.specialty,
        "tier": ctx.provider.tier}], index=pd.Index([c.claim_id], name="claim_id"))
    try:
        feats = claim_level(claims, items)
    except KeyError as e:
        raise HTTPException(422, f"unknown code: {e}") from e
    scored = model.score_frame(feats, context)
    row = scored.iloc[0]
    top = model.explain(scored)[0]
    return FraudScoreResponse(
        claim_id=c.claim_id, model_version=model.version, anomaly_percentile=float(row["anomaly_pct"]),
        anomaly_strength=float(row["anomaly_strength"]), rule_score=float(row["rule_score"]),
        combined_score=float(row["combined"]), recommended_threshold=round(float(model.threshold), 4),
        hard_rule_triggered=bool(row["hard_rule"]), triggered_rules=model.describe_rules(row["rules"]),
        top_features=top)
