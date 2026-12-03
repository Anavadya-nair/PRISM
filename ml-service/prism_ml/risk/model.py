"""Calibrated risk model wrapper and SHAP explanations."""

from __future__ import annotations

import numpy as np
import pandas as pd
import shap
from sklearn.isotonic import IsotonicRegression
from xgboost import XGBClassifier

from ..config import BAND_HIGH, BAND_MEDIUM
from .features import FEATURE_LABELS


def band_of(p: float) -> str:
    if p >= BAND_HIGH:
        return "High"
    if p >= BAND_MEDIUM:
        return "Medium"
    return "Low"


PROB_FLOOR, PROB_CEIL = 0.001, 0.99


class CalibratedRiskModel:
    """Raw estimator + isotonic calibrator fitted on a later, held-out index date."""

    def __init__(self, estimator, features: list[str], name: str):
        self.estimator = estimator
        self.features = features
        self.name = name
        self.calibrator: IsotonicRegression | None = None
        self.background: pd.DataFrame | None = None
        self._explainer = None

    def predict_raw(self, X: pd.DataFrame) -> np.ndarray:
        return self.estimator.predict_proba(X[self.features])[:, 1]

    def fit_calibration(self, X: pd.DataFrame, y: np.ndarray) -> None:
        # Bounded away from 0 and 1: isotonic regression gives exactly 1.0 to its top block when every calibration
        # member in that block was high-cost, and a finite calibration year cannot justify certainty.
        self.calibrator = IsotonicRegression(out_of_bounds="clip", y_min=PROB_FLOOR, y_max=PROB_CEIL)
        self.calibrator.fit(self.predict_raw(X), y)

    def predict_proba(self, X: pd.DataFrame) -> np.ndarray:
        raw = self.predict_raw(X)
        return self.calibrator.predict(raw) if self.calibrator is not None else raw

    # ---- explanations ----
    def _get_explainer(self):
        if self._explainer is None:
            if isinstance(self.estimator, XGBClassifier):
                self._explainer = ("tree", shap.TreeExplainer(self.estimator))
            else:
                bg = self.background if self.background is not None else None
                f = lambda arr: self.predict_raw(pd.DataFrame(arr, columns=self.features))  # noqa: E731
                self._explainer = ("permutation", shap.PermutationExplainer(f, bg.to_numpy()))
        return self._explainer

    def explain(self, X: pd.DataFrame, top_k: int = 5) -> list[list[dict]]:
        kind, ex = self._get_explainer()
        Xf = X[self.features]
        if kind == "tree":
            values = np.asarray(ex.shap_values(Xf))
        else:
            values = ex(Xf.to_numpy(), max_evals=2 * len(self.features) + 1).values
        out = []
        for row_vals, (_, row) in zip(values, Xf.iterrows()):
            order = np.argsort(-np.abs(row_vals))[:top_k]
            out.append([{
                "feature": self.features[i],
                "label": FEATURE_LABELS.get(self.features[i], self.features[i]),
                "value": None if pd.isna(row.iloc[i]) else float(row.iloc[i]),
                "shap": round(float(row_vals[i]), 4),
                "direction": "increases risk" if row_vals[i] > 0 else "decreases risk",
            } for i in order])
        return out

    @property
    def explanation_space(self) -> str:
        return "log-odds of the raw model" if isinstance(self.estimator, XGBClassifier) else "raw model probability"

    def __getstate__(self):
        state = self.__dict__.copy()
        state["_explainer"] = None
        return state
