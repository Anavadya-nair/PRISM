"""Train and evaluate the next-12-month high-utilisation model (objective O1).

Design:
  * target: next-12-month re-priced cost in the top 10% of the cohort at that index date;
    robustness target: any inpatient admission in the next 12 months;
  * split by patient (80/20 hash split) AND by time: train on index dates 2021-2023,
    calibrate on 2024 (train patients), test on 2025 (held-out patients only);
  * models: logistic regression baseline -> random forest -> XGBoost (small grid) -> stacking
    (LR + RF + XGB, LR meta-learner on out-of-fold predictions, folds grouped by patient);
  * imbalance handled with class weights; the test set is never resampled;
  * shipped model: stacking only if it beats tuned XGBoost by >= 0.01 PR-AUC, else XGBoost;
  * calibration: isotonic regression on the 2024 calibration set; bands from calibrated probability.
"""

from __future__ import annotations

import hashlib
import json
from datetime import datetime, timezone

import joblib
import numpy as np
import pandas as pd
from sklearn.ensemble import RandomForestClassifier, StackingClassifier
from sklearn.impute import SimpleImputer
from sklearn.linear_model import LogisticRegression
from sklearn.metrics import average_precision_score, brier_score_loss, roc_auc_score
from sklearn.model_selection import GroupKFold
from sklearn.pipeline import make_pipeline
from sklearn.preprocessing import StandardScaler
from xgboost import XGBClassifier

from ..config import (ARTIFACTS_DIR, BAND_HIGH, BAND_MEDIUM, CALIBRATION_INDEX_DATE, RANDOM_SEED, RESULTS_DIR,
                      TEST_INDEX_DATE, TOP_COST_QUANTILE, TRAIN_INDEX_DATES)
from ..data.ingest import load_processed
from .features import FEATURES, age_band, build_dataset
from .model import CalibratedRiskModel

STACK_MARGIN = 0.01


def _is_test_patient(member_id: str) -> bool:
    return int(hashlib.sha1(member_id.encode()).hexdigest(), 16) % 5 == 0


def make_lr():
    return make_pipeline(SimpleImputer(strategy="median", add_indicator=True), StandardScaler(),
                         LogisticRegression(max_iter=2000, class_weight="balanced", C=0.5))


def make_rf():
    return make_pipeline(SimpleImputer(strategy="median", add_indicator=True),
                         RandomForestClassifier(n_estimators=300, max_depth=10, min_samples_leaf=20,
                                                class_weight="balanced_subsample", n_jobs=-1,
                                                random_state=RANDOM_SEED))


def make_xgb(spw: float, depth=4, lr=0.05, n=400):
    return XGBClassifier(n_estimators=n, max_depth=depth, learning_rate=lr, subsample=0.8, colsample_bytree=0.8,
                         min_child_weight=5, reg_lambda=1.0, scale_pos_weight=spw, eval_metric="aucpr",
                         n_jobs=-1, random_state=RANDOM_SEED, tree_method="hist")


def calibration_table(y: np.ndarray, p: np.ndarray, bins: int = 10) -> list[dict]:
    df = pd.DataFrame({"y": y, "p": p})
    df["bin"] = pd.qcut(df["p"].rank(method="first"), bins, labels=False)
    g = df.groupby("bin").agg(mean_predicted=("p", "mean"), observed_rate=("y", "mean"), n=("y", "size"))
    return [{k: (round(float(v), 4) if k != "n" else int(v)) for k, v in r.items()} for r in g.to_dict("records")]


def threshold_metrics(y: np.ndarray, p: np.ndarray, thr: float) -> dict:
    pred = p >= thr
    tp = int((pred & (y == 1)).sum())
    return {"threshold": thr, "flagged": int(pred.sum()),
            "precision": round(tp / max(int(pred.sum()), 1), 4),
            "recall": round(tp / max(int((y == 1).sum()), 1), 4)}


def _metrics(y, raw, cal=None) -> dict:
    m = {"pr_auc": round(float(average_precision_score(y, raw)), 4),
         "roc_auc": round(float(roc_auc_score(y, raw)), 4)}
    if cal is not None:
        m["brier"] = round(float(brier_score_loss(y, cal)), 4)
    return m


def train(tables: dict[str, pd.DataFrame] | None = None) -> dict:
    tables = tables or load_processed()
    print("Building risk datasets (time split + patient split)")
    train_parts = [build_dataset(tables, d, TOP_COST_QUANTILE) for d in TRAIN_INDEX_DATES]
    tr = pd.concat(train_parts)
    cal = build_dataset(tables, CALIBRATION_INDEX_DATE, TOP_COST_QUANTILE)
    te = build_dataset(tables, TEST_INDEX_DATE, TOP_COST_QUANTILE)
    tr = tr[~tr.index.map(_is_test_patient)]
    cal = cal[~cal.index.map(_is_test_patient)]
    te = te[te.index.map(_is_test_patient)]
    print(f"  train rows={len(tr)} (pos {tr.label_top_cost.mean():.3f})  calib rows={len(cal)}  test rows={len(te)}")

    Xtr, ytr = tr[FEATURES], tr["label_top_cost"].to_numpy()
    Xcal, ycal = cal[FEATURES], cal["label_top_cost"].to_numpy()
    Xte, yte = te[FEATURES], te["label_top_cost"].to_numpy()
    groups = tr.index.to_numpy()
    spw = float((ytr == 0).sum() / max((ytr == 1).sum(), 1))
    folds = list(GroupKFold(n_splits=5).split(Xtr, ytr, groups))

    results: dict = {"target": f"next-12-month cost in top {int(round((1 - TOP_COST_QUANTILE) * 100))}%",
                     "train_index_dates": [str(d) for d in TRAIN_INDEX_DATES],
                     "calibration_index_date": str(CALIBRATION_INDEX_DATE),
                     "test_index_date": str(TEST_INDEX_DATE),
                     "rows": {"train": len(tr), "calibration": len(cal), "test": len(te)},
                     "test_prevalence": round(float(yte.mean()), 4), "models": {}}

    # Heuristic baseline: last year's cost rank.
    results["models"]["heuristic_last_year_cost"] = _metrics(yte, Xte["cost_12m"].to_numpy())

    print("  fitting logistic regression baseline")
    lr = make_lr().fit(Xtr, ytr)
    results["models"]["logistic_regression"] = _metrics(yte, lr.predict_proba(Xte)[:, 1])

    print("  fitting random forest")
    rf = make_rf().fit(Xtr, ytr)
    results["models"]["random_forest"] = _metrics(yte, rf.predict_proba(Xte)[:, 1])

    print("  tuning XGBoost (grouped 3-fold CV on training data)")
    grid = [dict(depth=3, lr=0.05, n=400), dict(depth=4, lr=0.05, n=400), dict(depth=5, lr=0.03, n=600)]
    cv3 = list(GroupKFold(n_splits=3).split(Xtr, ytr, groups))
    best, best_ap = None, -1.0
    tuning = []
    for g in grid:
        aps = []
        for a, b in cv3:
            m = make_xgb(spw, **g).fit(Xtr.iloc[a], ytr[a])
            aps.append(average_precision_score(ytr[b], m.predict_proba(Xtr.iloc[b])[:, 1]))
        tuning.append({**g, "cv_pr_auc": round(float(np.mean(aps)), 4)})
        if np.mean(aps) > best_ap:
            best, best_ap = g, float(np.mean(aps))
    results["xgb_tuning"] = tuning
    xgb = make_xgb(spw, **best).fit(Xtr, ytr)
    results["models"]["xgboost"] = {**_metrics(yte, xgb.predict_proba(Xte)[:, 1]), "params": best}

    print("  fitting stacking ensemble (LR + RF + XGB -> LR meta-learner, out-of-fold)")
    stack = StackingClassifier(
        estimators=[("lr", make_lr()), ("rf", make_rf()), ("xgb", make_xgb(spw, **best))],
        final_estimator=LogisticRegression(max_iter=2000), cv=folds, stack_method="predict_proba", n_jobs=1)
    stack.fit(Xtr, ytr)
    results["models"]["stacking"] = _metrics(yte, stack.predict_proba(Xte)[:, 1])

    margin = results["models"]["stacking"]["pr_auc"] - results["models"]["xgboost"]["pr_auc"]
    shipped_name = "stacking" if margin >= STACK_MARGIN else "xgboost"
    results["selection"] = {
        "rule": f"ship stacking only if PR-AUC(stacking) - PR-AUC(xgboost) >= {STACK_MARGIN}",
        "margin": round(margin, 4), "shipped": shipped_name}
    print(f"  stacking - xgboost PR-AUC margin = {margin:.4f} -> shipping {shipped_name}")

    model = CalibratedRiskModel(stack if shipped_name == "stacking" else xgb, FEATURES, shipped_name)
    model.fit_calibration(Xcal, ycal)
    model.background = Xtr.sample(100, random_state=RANDOM_SEED)
    p_raw = model.predict_raw(Xte)
    p = model.predict_proba(Xte)
    results["shipped"] = {
        **_metrics(yte, p_raw, p),
        "brier_uncalibrated": round(float(brier_score_loss(yte, p_raw)), 4),
        "at_high_band": threshold_metrics(yte, p, BAND_HIGH),
        "at_medium_band": threshold_metrics(yte, p, BAND_MEDIUM),
        "band_counts": pd.Series([("High" if x >= BAND_HIGH else "Medium" if x >= BAND_MEDIUM else "Low")
                                  for x in p]).value_counts().to_dict(),
        "calibration_curve": calibration_table(yte, p),
    }

    # Robustness target: any admission next 12 months (XGB vs LR).
    yadm_tr, yadm_te = tr["label_any_admission"].to_numpy(), te["label_any_admission"].to_numpy()
    spw2 = float((yadm_tr == 0).sum() / max((yadm_tr == 1).sum(), 1))
    lr2 = make_lr().fit(Xtr, yadm_tr)
    xgb2 = make_xgb(spw2, **best).fit(Xtr, yadm_tr)
    results["robustness_any_admission"] = {
        "prevalence": round(float(yadm_te.mean()), 4),
        "logistic_regression": _metrics(yadm_te, lr2.predict_proba(Xte)[:, 1]),
        "xgboost": _metrics(yadm_te, xgb2.predict_proba(Xte)[:, 1])}

    results["fairness"] = fairness_report(te, p)

    version = f"risk-{shipped_name}-{datetime.now(timezone.utc):%Y%m%d}-" + hashlib.sha1(
        json.dumps(results["shipped"]["pr_auc"]).encode() + str(len(tr)).encode()).hexdigest()[:6]
    results["model_version"] = version
    results["trained_at"] = datetime.now(timezone.utc).isoformat()

    out = ARTIFACTS_DIR / "risk"
    out.mkdir(parents=True, exist_ok=True)
    joblib.dump(model, out / "model.joblib")
    meta = {"model_version": version, "model_type": shipped_name, "features": FEATURES,
            "bands": {"medium": BAND_MEDIUM, "high": BAND_HIGH}, "explanation_space": model.explanation_space,
            "metrics": results["shipped"], "trained_at": results["trained_at"]}
    (out / "metadata.json").write_text(json.dumps(meta, indent=2))
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    (RESULTS_DIR / "risk_results.json").write_text(json.dumps(results, indent=2, default=str))
    (RESULTS_DIR / "risk_results.md").write_text(render_markdown(results))
    print(f"  saved {version}; test PR-AUC={results['shipped']['pr_auc']} ROC-AUC={results['shipped']['roc_auc']}")
    return results


def fairness_report(te: pd.DataFrame, p: np.ndarray) -> dict:
    df = pd.DataFrame({"y": te["label_top_cost"].to_numpy(), "p": p,
                       "age_band": [age_band(a) for a in te["age"]], "sex": te["gender"].to_numpy()})
    df["flag"] = df["p"] >= BAND_HIGH
    k = max(int(len(df) * 0.10), 1)
    top = df.nlargest(k, "p")
    report = {"note": "recall/precision at the High band; calibration = mean predicted vs observed rate; "
                      "outreach share = share of the top-10% outreach list vs share of actual high-cost members",
              "groups": {}}
    for col in ["age_band", "sex"]:
        rows = []
        for g, sub in df.groupby(col):
            pos = sub["y"] == 1
            rows.append({
                "group": g, "n": int(len(sub)), "prevalence": round(float(sub["y"].mean()), 4),
                "recall_high": round(float((sub["flag"] & pos).sum() / max(pos.sum(), 1)), 4),
                "precision_high": round(float((sub["flag"] & pos).sum() / max(sub["flag"].sum(), 1)), 4),
                "mean_predicted": round(float(sub["p"].mean()), 4),
                "observed_rate": round(float(sub["y"].mean()), 4),
                "share_of_outreach_list": round(float((top[col] == g).mean()), 4),
                "share_of_high_cost_members": round(float(pos.sum() / max((df["y"] == 1).sum(), 1)), 4),
            })
        report["groups"][col] = rows
    return report


def render_markdown(r: dict) -> str:
    lines = [f"# Risk model results ({r['model_version']})", "",
             f"Target: {r['target']}. Train index dates {', '.join(r['train_index_dates'])}; "
             f"calibration {r['calibration_index_date']}; test {r['test_index_date']} on held-out patients.",
             f"Rows: train {r['rows']['train']}, calibration {r['rows']['calibration']}, test {r['rows']['test']}. "
             f"Test prevalence {r['test_prevalence']}.", "",
             "## Model comparison (test set, discrimination on raw scores)", "",
             "| Model | PR-AUC | ROC-AUC |", "|---|---|---|"]
    for name, m in r["models"].items():
        lines.append(f"| {name} | {m['pr_auc']} | {m['roc_auc']} |")
    s = r["shipped"]
    lines += ["", f"Selection: {r['selection']['rule']}. Margin = {r['selection']['margin']}. "
                  f"**Shipped: {r['selection']['shipped']}.**", "",
              "## Shipped model (calibrated)", "",
              f"PR-AUC {s['pr_auc']}, ROC-AUC {s['roc_auc']}, Brier {s['brier']} "
              f"(uncalibrated {s['brier_uncalibrated']}).", "",
              f"High band (p >= {s['at_high_band']['threshold']}): flagged {s['at_high_band']['flagged']}, "
              f"precision {s['at_high_band']['precision']}, recall {s['at_high_band']['recall']}.",
              f"Medium+ (p >= {s['at_medium_band']['threshold']}): flagged {s['at_medium_band']['flagged']}, "
              f"precision {s['at_medium_band']['precision']}, recall {s['at_medium_band']['recall']}.", "",
              "### Calibration (deciles of predicted probability)", "",
              "| Mean predicted | Observed rate | n |", "|---|---|---|"]
    for b in s["calibration_curve"]:
        lines.append(f"| {b['mean_predicted']} | {b['observed_rate']} | {b['n']} |")
    rob = r["robustness_any_admission"]
    lines += ["", "## Robustness target: any admission in next 12 months", "",
              f"Prevalence {rob['prevalence']}. LR PR-AUC {rob['logistic_regression']['pr_auc']}, "
              f"XGBoost PR-AUC {rob['xgboost']['pr_auc']}.", "", "## Fairness (test set)", ""]
    for col, rows in r["fairness"]["groups"].items():
        lines += [f"### By {col}", "",
                  "| Group | n | Prevalence | Recall@High | Precision@High | Mean predicted | Observed | "
                  "Share of outreach list | Share of high-cost members |",
                  "|---|---|---|---|---|---|---|---|---|"]
        for g in rows:
            lines.append(f"| {g['group']} | {g['n']} | {g['prevalence']} | {g['recall_high']} | {g['precision_high']} | "
                         f"{g['mean_predicted']} | {g['observed_rate']} | {g['share_of_outreach_list']} | "
                         f"{g['share_of_high_cost_members']} |")
        lines.append("")
    lines.append("Results are on synthetic data and describe the model's behaviour on that data only.")
    return "\n".join(lines) + "\n"


if __name__ == "__main__":
    train()
