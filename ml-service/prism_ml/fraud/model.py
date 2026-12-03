"""Fraud scorer: Isolation Forest + rule indicators, persisted as one artifact."""

from __future__ import annotations

import numpy as np
import pandas as pd
import shap
from sklearn.ensemble import IsolationForest

from .features import (FEATURE_LABELS, MODEL_FEATURES, RULE_BY_ID, RULES, anomaly_strength, assemble, combine,
                       rule_hits, rule_score)


class FraudModel:
    def __init__(self, forest: IsolationForest, train_scores: np.ndarray, peers: dict, threshold: float,
                 capacity_rate: float, version: str):
        self.forest = forest
        self.train_scores = np.sort(train_scores)
        self.peers = peers
        self.threshold = threshold
        self.capacity_rate = capacity_rate
        self.version = version
        self._explainer = None

    def anomaly_pct(self, X: pd.DataFrame) -> np.ndarray:
        raw = -self.forest.score_samples(X[MODEL_FEATURES].astype(float))
        return np.searchsorted(self.train_scores, raw, side="right") / len(self.train_scores)

    def score_frame(self, claim_feats: pd.DataFrame, context: pd.DataFrame) -> pd.DataFrame:
        X = assemble(claim_feats, context, self.peers)
        hits = rule_hits(X)
        pct = self.anomaly_pct(X)
        rs = rule_score(hits)
        out = pd.DataFrame(index=X.index)
        out["anomaly_pct"] = np.round(pct, 4)
        out["anomaly_strength"] = np.round(anomaly_strength(pct), 4)
        out["rule_score"] = np.round(rs, 4)
        out["combined"] = np.round(combine(pct, rs), 4)
        out["rules"] = [";".join(r for r in hits.columns if row[r]) for _, row in hits.iterrows()]
        out["hard_rule"] = hits[[r.rule_id for r in RULES if r.hard]].any(axis=1)
        return out.join(X[MODEL_FEATURES])

    def explain(self, X: pd.DataFrame, top_k: int = 3) -> list[list[dict]]:
        if self._explainer is None:
            self._explainer = shap.TreeExplainer(self.forest)
        Xf = X[MODEL_FEATURES].astype(float)
        vals = np.asarray(self._explainer.shap_values(Xf))
        out = []
        for row_vals, (_, row) in zip(vals, Xf.iterrows()):
            # Isolation Forest SHAP explains path length: negative values push towards "anomalous".
            order = np.argsort(row_vals)[:top_k]
            out.append([{"feature": MODEL_FEATURES[i], "label": FEATURE_LABELS[MODEL_FEATURES[i]],
                         "value": round(float(row.iloc[i]), 4), "contribution": round(float(-row_vals[i]), 4)}
                        for i in order if row_vals[i] < 0])
        return out

    @staticmethod
    def describe_rules(rule_ids: str) -> list[dict]:
        return [{"rule_id": r, "description": RULE_BY_ID[r].description, "weight": RULE_BY_ID[r].weight,
                 "hard": RULE_BY_ID[r].hard} for r in rule_ids.split(";") if r]

    def __getstate__(self):
        s = self.__dict__.copy()
        s["_explainer"] = None
        return s
