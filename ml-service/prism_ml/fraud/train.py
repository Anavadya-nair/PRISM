"""Fit the fraud model on the (unlabelled) claims stream. The modeller never reads hidden labels.

Time split: claims admitted before 2025-07-01 fit the model, peer baselines and the routing threshold;
claims from 2025-07-01 are scored as the evaluation period.
Routing threshold = the combined-score quantile that flags `capacity_rate` of training-period claims,
i.e. the threshold is set from analyst capacity, not picked by eye.
"""

from __future__ import annotations

import hashlib
import json
from datetime import datetime, timezone

import joblib
import numpy as np
import pandas as pd
from sklearn.ensemble import IsolationForest

from ..config import ARTIFACTS_DIR, CLAIMS_DIR, GENERATED_DIR, RANDOM_SEED
from ..data.ingest import load_processed
from .features import MODEL_FEATURES, assemble, claim_level, combine, history_context, peer_stats, rule_hits, rule_score
from .model import FraudModel

SPLIT_DATE = pd.Timestamp("2025-07-01")
CAPACITY_RATE = 0.05  # analysts can review 5% of claim volume


def load_claims() -> tuple[pd.DataFrame, pd.DataFrame]:
    claims = pd.read_csv(CLAIMS_DIR / "claims_injected.csv", dtype={"diagnosis_code": str, "procedure_code": str})
    items = pd.read_csv(CLAIMS_DIR / "items_injected.csv")
    claims["procedure_code"] = claims["procedure_code"].fillna("")
    return claims, items


def train(capacity_rate: float = CAPACITY_RATE) -> dict:
    print("Training fraud model (Isolation Forest + rules)")
    tables = load_processed()
    claims, items = load_claims()
    feats = claim_level(claims, items)
    ctx = history_context(claims, tables["providers"])
    adm = pd.to_datetime(claims.set_index("claim_id")["admission_date"])
    train_ids = adm.index[adm < SPLIT_DATE]

    peers = peer_stats(ctx.loc[train_ids])
    X = assemble(feats, ctx, peers)
    Xtr = X.loc[train_ids]
    forest = IsolationForest(n_estimators=300, max_samples=min(512, len(Xtr)), contamination="auto",
                             random_state=RANDOM_SEED, n_jobs=-1)
    forest.fit(Xtr[MODEL_FEATURES].astype(float))
    train_raw = -forest.score_samples(Xtr[MODEL_FEATURES].astype(float))
    pct_tr = np.searchsorted(np.sort(train_raw), train_raw, side="right") / len(train_raw)
    comb_tr = combine(pct_tr, rule_score(rule_hits(Xtr)))
    threshold = float(np.quantile(comb_tr, 1 - capacity_rate))

    version = f"fraud-iforest-{datetime.now(timezone.utc):%Y%m%d}-" + hashlib.sha1(
        f"{len(Xtr)}-{threshold:.6f}".encode()).hexdigest()[:6]
    model = FraudModel(forest, train_raw, peers, threshold, capacity_rate, version)
    scores = model.score_frame(feats, ctx)
    scores["period"] = np.where(scores.index.isin(train_ids), "train", "test")
    scores["admission_date"] = adm.reindex(scores.index).dt.date
    scores.to_csv(GENERATED_DIR / "fraud_scores.csv")

    out = ARTIFACTS_DIR / "fraud"
    out.mkdir(parents=True, exist_ok=True)
    joblib.dump(model, out / "model.joblib")
    meta = {"model_version": version, "features": MODEL_FEATURES, "threshold": round(threshold, 4),
            "capacity_rate": capacity_rate, "train_claims": int(len(Xtr)), "split_date": str(SPLIT_DATE.date()),
            "trained_at": datetime.now(timezone.utc).isoformat()}
    (out / "metadata.json").write_text(json.dumps(meta, indent=2))
    print(f"  saved {version}; routing threshold={threshold:.4f} (flags {capacity_rate:.0%} of training claims)")
    return meta


if __name__ == "__main__":
    train()
