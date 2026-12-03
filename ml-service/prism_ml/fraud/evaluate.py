"""Blind evaluation of the fraud scorer (objective O4). Joins hidden labels only after scores are frozen.

Metrics on the evaluation period (admissions from 2025-07-01):
  * precision@k, k = analyst capacity (capacity_rate x claims in the period) -- headline metric;
  * weekly precision@k_w with k_w = capacity_rate x that week's volume (closer to a daily queue);
  * recall per scenario family and intensity among the top-k;
  * false-positive rate among the top-k;
for three scorers: rule-only baseline, Isolation-Forest-only, and the combined score that drives routing.
Also writes a provider analytics table (peer-normalised billing, procedure-mix divergence).
These are results on injected synthetic anomalies only, not on real fraud.
"""

from __future__ import annotations

import json

import numpy as np
import pandas as pd

from ..config import ARTIFACTS_DIR, GENERATED_DIR, HIDDEN_LABELS_DIR, RANDOM_SEED, RESULTS_DIR
from ..data.ingest import load_processed
from .train import load_claims


def _top_k(scores: pd.Series, k: int, rng: np.random.Generator) -> pd.Index:
    # random tie-break so that a scorer with many tied scores is not favoured by row order
    jitter = pd.Series(rng.random(len(scores)) * 1e-9, index=scores.index)
    return (scores + jitter).nlargest(k).index


def _eval(scores: pd.Series, labels: pd.DataFrame, k: int, rng) -> dict:
    top = _top_k(scores, k, rng)
    is_anom = scores.index.isin(labels["claim_id"])
    tp = int(pd.Index(top).isin(labels["claim_id"]).sum())
    negatives = int((~is_anom).sum())
    res = {"k": k, "true_positives": tp, "precision_at_k": round(tp / max(k, 1), 4),
           "recall_overall": round(tp / max(len(labels), 1), 4),
           "false_positive_rate": round((k - tp) / max(negatives, 1), 4), "recall_by_family": {},
           "recall_by_intensity": {}}
    for fam, g in labels.groupby("family"):
        res["recall_by_family"][fam] = round(float(g["claim_id"].isin(top).mean()), 4)
    for inten, g in labels.groupby("intensity"):
        res["recall_by_intensity"][inten] = round(float(g["claim_id"].isin(top).mean()), 4)
    return res


def _weekly(scores: pd.Series, dates: pd.Series, labels: pd.DataFrame, rate: float, rng) -> dict:
    weeks = pd.to_datetime(dates).dt.to_period("W")
    tp = flagged = 0
    for _, idx in weeks.groupby(weeks).groups.items():
        s = scores.loc[idx]
        k = max(int(round(rate * len(s))), 1)
        top = _top_k(s, k, rng)
        tp += int(pd.Index(top).isin(labels["claim_id"]).sum())
        flagged += k
    return {"weekly_capacity_rate": rate, "flagged": flagged, "precision": round(tp / max(flagged, 1), 4),
            "recall": round(tp / max(len(labels), 1), 4)}


def provider_analytics(claims: pd.DataFrame, providers: pd.DataFrame) -> pd.DataFrame:
    c = claims.merge(providers[["provider_id", "name", "specialty", "tier"]], on="provider_id")
    c["month"] = pd.to_datetime(c["admission_date"]).dt.to_period("M")
    monthly = c.groupby(["provider_id", "month"]).agg(n=("claim_id", "size"), mean_amt=("claimed_amount", "mean"))
    prov = monthly.groupby("provider_id").agg(max_month_claims=("n", "max"), avg_month_claims=("n", "mean"),
                                              mean_amount=("mean_amt", "mean"))
    prov = prov.join(providers.set_index("provider_id")[["name", "specialty", "tier"]])
    mix = c.pivot_table(index="provider_id", columns="package_code", values="claim_id", aggfunc="count", fill_value=0)
    mix = mix.div(mix.sum(axis=1), axis=0)
    jsd = {}
    for pid, row in mix.iterrows():
        spec, tier = prov.loc[pid, "specialty"], prov.loc[pid, "tier"]
        peers = prov.index[(prov["specialty"] == spec) & (prov["tier"] == tier) & (prov.index != pid)]
        if len(peers) == 0:
            jsd[pid] = np.nan
            continue
        q = mix.loc[mix.index.isin(peers)].mean()
        p_, q_ = row.to_numpy() + 1e-9, q.to_numpy() + 1e-9
        m = (p_ + q_) / 2
        jsd[pid] = float(0.5 * np.sum(p_ * np.log(p_ / m)) + 0.5 * np.sum(q_ * np.log(q_ / m)))
    prov["procedure_mix_jsd"] = pd.Series(jsd)
    for col in ["max_month_claims", "mean_amount", "procedure_mix_jsd"]:
        grp = prov.groupby(["specialty", "tier"])[col]
        prov[f"{col}_z"] = ((prov[col] - grp.transform("mean")) / grp.transform("std").replace(0, np.nan)).round(3)
    return prov.sort_values("max_month_claims_z", ascending=False)


def evaluate() -> dict:
    rng = np.random.default_rng(RANDOM_SEED)
    scores = pd.read_csv(GENERATED_DIR / "fraud_scores.csv", index_col=0)
    meta = json.loads((ARTIFACTS_DIR / "fraud" / "metadata.json").read_text())
    rate = meta["capacity_rate"]

    labels_all = pd.read_csv(HIDDEN_LABELS_DIR / "fraud_labels.csv")  # <- the only place labels are read
    test = scores[scores["period"] == "test"]
    labels = labels_all[labels_all["claim_id"].isin(test.index)]
    k = max(int(round(rate * len(test))), 1)

    res = {"evaluation_period_claims": int(len(test)), "injected_in_period": int(len(labels)),
           "injected_by_family": labels["family"].value_counts().to_dict(),
           "capacity_rate": rate, "k": k, "model_version": meta["model_version"],
           "routing_threshold": meta["threshold"], "scorers": {}}
    for name, col in [("rule_only_baseline", "rule_score"), ("isolation_forest_only", "anomaly_pct"),
                      ("combined", "combined")]:
        r = _eval(test[col], labels, k, rng)
        r["weekly"] = _weekly(test[col], test["admission_date"], labels, rate, rng)
        res["scorers"][name] = r
    at_thr = test["combined"] >= meta["threshold"]
    tp = int(test.index[at_thr].isin(labels["claim_id"]).sum())
    res["at_routing_threshold"] = {"flagged": int(at_thr.sum()), "share_flagged": round(float(at_thr.mean()), 4),
                                   "precision": round(tp / max(int(at_thr.sum()), 1), 4),
                                   "recall": round(tp / max(len(labels), 1), 4)}

    claims, _ = load_claims()
    prov = provider_analytics(claims, load_processed()["providers"])
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    prov.head(25).to_csv(RESULTS_DIR / "provider_analytics_top25.csv")
    (RESULTS_DIR / "fraud_results.json").write_text(json.dumps(res, indent=2))
    (RESULTS_DIR / "fraud_results.md").write_text(render_markdown(res))
    c = res["scorers"]["combined"]
    b = res["scorers"]["rule_only_baseline"]
    print(f"  precision@{k}: combined={c['precision_at_k']} rule-only={b['precision_at_k']} "
          f"IF-only={res['scorers']['isolation_forest_only']['precision_at_k']}")
    return res


def render_markdown(r: dict) -> str:
    fams = sorted(r["injected_by_family"])
    lines = ["# Fraud scoring results (blind injection)", "",
             f"Model {r['model_version']}. Evaluation period: {r['evaluation_period_claims']} claims, "
             f"{r['injected_in_period']} injected anomalies ({r['injected_by_family']}).",
             f"Analyst capacity = {r['capacity_rate']:.0%} of volume -> k = {r['k']}.", "",
             "| Scorer | Precision@k | Recall (all) | FPR | Weekly-queue precision | "
             + " | ".join(f"Recall {f}" for f in fams) + " |",
             "|---|---|---|---|---|" + "---|" * len(fams)]
    for name, s in r["scorers"].items():
        lines.append(f"| {name} | {s['precision_at_k']} | {s['recall_overall']} | {s['false_positive_rate']} | "
                     f"{s['weekly']['precision']} | "
                     + " | ".join(str(s["recall_by_family"].get(f, "-")) for f in fams) + " |")
    lines += ["", "Recall by intensity (combined): " + json.dumps(r["scorers"]["combined"]["recall_by_intensity"]),
              "", f"At the routing threshold {r['routing_threshold']}: {r['at_routing_threshold']}.", "",
              "These numbers describe detection of injected synthetic anomalies, not of real fraud."]
    return "\n".join(lines) + "\n"


if __name__ == "__main__":
    evaluate()
