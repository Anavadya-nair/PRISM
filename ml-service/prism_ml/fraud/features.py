"""Claim- and provider-level fraud features, rule indicators and the combined score.

Every feature is computable at scoring time from data the backend has *before* deciding the claim:
claim fields, the claim's items, earlier claims (duplicates, member frequency), and the provider's
trailing-30-day billing compared with its peer group (same specialty and city tier).
No member health-risk field exists anywhere in this module: the hard wall is structural.
"""

from __future__ import annotations

from dataclasses import dataclass

import numpy as np
import pandas as pd

from ..reference import package_allows, package_rates

HIGH_VALUE_PACKAGE_INR = 100_000

MODEL_FEATURES = [
    "amount_ratio", "log_amount", "items_count", "los_ratio", "days_to_submit", "days_since_inception",
    "pharmacy_share", "diagnostics_share", "professional_lines", "ot_lines", "exact_dup", "near_dup",
    "member_claims_90d", "prov_volume_z", "prov_mean_amount_z", "prov_high_value_z",
]

FEATURE_LABELS = {
    "amount_ratio": "Billed amount / package benchmark", "log_amount": "Billed amount (log)",
    "items_count": "Number of bill lines", "los_ratio": "Length of stay / typical",
    "days_to_submit": "Days from discharge to submission", "days_since_inception": "Days since policy inception",
    "pharmacy_share": "Pharmacy share of bill", "diagnostics_share": "Diagnostics share of bill",
    "professional_lines": "Professional-fee lines", "ot_lines": "OT-charge lines",
    "exact_dup": "Exact duplicates of earlier claims", "near_dup": "Near-duplicates of earlier claims",
    "member_claims_90d": "Member's claims in previous 90 days",
    "prov_volume_z": "Provider 30-day claim volume vs peers (z)",
    "prov_mean_amount_z": "Provider 30-day mean amount vs peers (z)",
    "prov_high_value_z": "Provider high-value share vs peers (z)",
}


@dataclass(frozen=True)
class Rule:
    rule_id: str
    description: str
    weight: float
    hard: bool = False


RULES = [
    Rule("F-DUP-EXACT", "Exact duplicate of an earlier claim (same member, provider, package, amount, within 1 day)",
         0.95, hard=True),
    Rule("F-DUP-NEAR", "Near-duplicate (same member and package within 7 days, amount within 10%)", 0.60),
    Rule("F-AMT-PKG", "Billed amount more than 1.5x the package benchmark", 0.60),
    Rule("F-DX-MISMATCH", "Procedure/package inconsistent with the diagnosis", 0.50),
    Rule("F-UNBUNDLE", "Multiple professional-fee or OT lines for one admission (possible unbundling)", 0.60),
    Rule("F-PROV-SPIKE", "Provider 30-day claim volume more than 3 SD above its peer group", 0.40),
]
RULE_BY_ID = {r.rule_id: r for r in RULES}


def claim_level(claims: pd.DataFrame, items: pd.DataFrame) -> pd.DataFrame:
    """Features from the claim and its own items only."""
    pk = package_rates()
    df = pd.DataFrame(index=claims["claim_id"])
    c = claims.set_index("claim_id")
    df["amount_ratio"] = (c["claimed_amount"] / c["package_benchmark"].clip(lower=1)).round(4)
    df["log_amount"] = np.log1p(c["claimed_amount"])
    typ = c["package_code"].map(pk["typical_los"]).fillna(3).clip(lower=1)
    df["los_ratio"] = (c["los_days"].clip(lower=0) / typ).round(3)
    df["days_to_submit"] = (pd.to_datetime(c["submitted_at"]) - pd.to_datetime(c["discharge_date"])).dt.days
    df["days_since_inception"] = c["days_since_inception"].astype(float)
    g = items.groupby("claim_id")
    tot = g["amount"].sum().reindex(df.index).clip(lower=1)
    by_cat = items.pivot_table(index="claim_id", columns="category", values="amount", aggfunc="sum").reindex(df.index)
    cnt = items.pivot_table(index="claim_id", columns="category", values="amount", aggfunc="count").reindex(df.index)
    df["items_count"] = g.size().reindex(df.index).fillna(0)
    df["pharmacy_share"] = (by_cat.get("PHARMACY", 0) / tot).fillna(0)
    df["diagnostics_share"] = (by_cat.get("DIAGNOSTICS", 0) / tot).fillna(0)
    df["professional_lines"] = cnt.get("PROFESSIONAL_FEES", pd.Series(0, index=df.index)).fillna(0)
    df["ot_lines"] = cnt.get("OT_CHARGES", pd.Series(0, index=df.index)).fillna(0)
    df["diag_inconsistent"] = [not package_allows(p, d) for p, d in zip(c["package_code"], c["diagnosis_code"])]
    return df


def history_context(claims: pd.DataFrame, providers: pd.DataFrame) -> pd.DataFrame:
    """Batch equivalent of what the backend computes live from its database for each new claim.

    Only claims submitted strictly before the claim being scored are used (no look-ahead)."""
    pk = package_rates()
    c = claims.copy()
    c["adm"] = pd.to_datetime(c["admission_date"])
    c["sub"] = pd.to_datetime(c["submitted_at"])
    c["high_value"] = c["package_code"].map(pk["base_rate_inr"]).fillna(0) >= HIGH_VALUE_PACKAGE_INR
    c = c.sort_values(["sub", "claim_id"]).reset_index(drop=True)
    out = pd.DataFrame(index=c["claim_id"], columns=["exact_dup", "near_dup", "member_claims_90d"], dtype=float)

    for _, g in c.groupby("member_id"):
        g = g.sort_values(["sub", "claim_id"])
        rows = list(g.itertuples())
        for i, r in enumerate(rows):
            prev = rows[:i]
            exact = sum(1 for p in prev if p.provider_id == r.provider_id and p.package_code == r.package_code
                        and abs(p.claimed_amount - r.claimed_amount) < 0.5 and abs((p.adm - r.adm).days) <= 1)
            near = sum(1 for p in prev if p.package_code == r.package_code and abs((p.adm - r.adm).days) <= 7
                       and abs(p.claimed_amount - r.claimed_amount) <= 0.10 * max(r.claimed_amount, 1)) - exact
            m90 = sum(1 for p in prev if 0 <= (r.adm - p.adm).days <= 90)
            out.loc[r.claim_id] = [exact, max(near, 0), m90]

    prov = providers.set_index("provider_id")
    c["specialty"] = c["provider_id"].map(prov["specialty"]).fillna("General")
    c["tier"] = c["provider_id"].map(prov["tier"]).fillna(2).astype(int)
    vol, mean_amt, hv = [], [], []
    for _, g in c.groupby("provider_id"):
        s = g["sub"].to_numpy()
        a = g["claimed_amount"].to_numpy()
        h = g["high_value"].to_numpy()
        for i in range(len(g)):
            w = (s >= s[i] - np.timedelta64(30, "D")) & (s <= s[i])
            w[i:] = False
            w[i] = True  # include the claim itself, exclude later claims
            vol.append((g["claim_id"].iloc[i], int(w.sum()), float(a[w].mean()), float(h[w].mean())))
    pv = pd.DataFrame(vol, columns=["claim_id", "prov_claims_30d", "prov_mean_amount_30d", "prov_high_value_share_30d"]
                      ).set_index("claim_id")
    out = out.join(pv)
    out["specialty"] = c.set_index("claim_id")["specialty"]
    out["tier"] = c.set_index("claim_id")["tier"]
    return out


def peer_stats(context: pd.DataFrame) -> dict:
    """Mean / std of provider trailing-30-day stats per peer group (specialty|tier)."""
    stats = {}
    for (spec, tier), g in context.groupby(["specialty", "tier"]):
        key = f"{spec}|{int(tier)}"
        stats[key] = {}
        for col in ["prov_claims_30d", "prov_mean_amount_30d", "prov_high_value_share_30d"]:
            stats[key][col] = {"mean": float(g[col].mean()), "std": float(max(g[col].std(ddof=0), 1e-6))}
    allg = {col: {"mean": float(context[col].mean()), "std": float(max(context[col].std(ddof=0), 1e-6))}
            for col in ["prov_claims_30d", "prov_mean_amount_30d", "prov_high_value_share_30d"]}
    stats["*"] = allg
    return stats


def assemble(claim_feats: pd.DataFrame, context: pd.DataFrame, peers: dict) -> pd.DataFrame:
    X = claim_feats.join(context, how="left")
    for col, z in [("prov_claims_30d", "prov_volume_z"), ("prov_mean_amount_30d", "prov_mean_amount_z"),
                   ("prov_high_value_share_30d", "prov_high_value_z")]:
        vals = []
        for v, spec, tier in zip(X[col], X["specialty"], X["tier"]):
            st = peers.get(f"{spec}|{int(tier)}", peers["*"])[col]
            vals.append((v - st["mean"]) / st["std"])
        X[z] = np.round(vals, 4)
    return X


def rule_hits(X: pd.DataFrame) -> pd.DataFrame:
    hits = pd.DataFrame(index=X.index)
    hits["F-DUP-EXACT"] = X["exact_dup"] > 0
    hits["F-DUP-NEAR"] = X["near_dup"] > 0
    hits["F-AMT-PKG"] = X["amount_ratio"] > 1.5
    hits["F-DX-MISMATCH"] = X["diag_inconsistent"].astype(bool)
    hits["F-UNBUNDLE"] = (X["professional_lines"] > 1) | (X["ot_lines"] > 1)
    hits["F-PROV-SPIKE"] = X["prov_volume_z"] > 3
    return hits


def rule_score(hits: pd.DataFrame) -> np.ndarray:
    """Noisy-OR of triggered rule weights (rule-only baseline)."""
    keep = np.ones(len(hits))
    for r in RULES:
        keep *= np.where(hits[r.rule_id].to_numpy(), 1 - r.weight, 1.0)
    return 1 - keep


def anomaly_strength(anomaly_pct: np.ndarray) -> np.ndarray:
    """Map the anomaly percentile (0..1 vs the training distribution) to a strength that only the upper
    half of the distribution contributes to: 50th pct -> 0, 90th -> 0.64, 99th -> 0.96."""
    return np.clip((np.asarray(anomaly_pct) - 0.5) / 0.5, 0, 1) ** 2


def combine(anomaly_pct: np.ndarray, rscore: np.ndarray) -> np.ndarray:
    """Combined score = noisy-OR of anomaly strength and the rule score."""
    return 1 - (1 - anomaly_strength(anomaly_pct)) * (1 - np.asarray(rscore))
