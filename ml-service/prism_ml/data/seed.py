"""Export a demo subset for the backend to load on first start (data/generated/seed/*.csv).

The full population (20,000 members) is used for model training. The app only needs a few thousand
members to demonstrate the workflow, so the seed holds a random subset with:
  * all their policies, PED declarations and claims (2023 onwards, including any injected anomalies;
    injection labels are never exported);
  * three years of clinical history (enough for the 12-month feature window and monitoring gaps).
"""

from __future__ import annotations

import json

import numpy as np
import pandas as pd

from ..config import CLAIMS_DIR, DATA_CUT, GENERATED_DIR, RANDOM_SEED, SEED_DIR
from .ingest import load_processed

HISTORY_FROM = pd.Timestamp("2023-12-01")


def export_seed(n_members: int = 3000) -> dict:
    t = load_processed()
    policies = pd.read_csv(GENERATED_DIR / "policy" / "policies.csv")
    peds = pd.read_csv(GENERATED_DIR / "policy" / "ped_declarations.csv", dtype={"code": str})
    claims = pd.read_csv(CLAIMS_DIR / "claims_injected.csv", dtype={"diagnosis_code": str, "procedure_code": str})
    items = pd.read_csv(CLAIMS_DIR / "items_injected.csv")

    rng = np.random.default_rng(RANDOM_SEED + 5)
    members = t["members"]
    chosen = set(rng.choice(members["member_id"].to_numpy(), size=min(n_members, len(members)), replace=False))

    SEED_DIR.mkdir(parents=True, exist_ok=True)
    sel = lambda df: df[df["member_id"].isin(chosen)]  # noqa: E731
    out = {
        "providers": t["providers"],
        "members": sel(members),
        "policies": sel(policies),
        "ped_declarations": sel(peds),
        "claims": sel(claims),
        "encounters": sel(t["encounters"])[lambda d: d["start"] >= HISTORY_FROM],
        "conditions": sel(t["conditions"])[lambda d: d["chronic"] | (d["start"] >= HISTORY_FROM)],
        "observations": sel(t["observations"])[lambda d: d["date"] >= HISTORY_FROM],
        "medications": sel(t["medications"])[lambda d: d["stop"] >= HISTORY_FROM],
    }
    out["claim_items"] = items[items["claim_id"].isin(out["claims"]["claim_id"])]
    counts = {}
    for name, df in out.items():
        df.to_csv(SEED_DIR / f"{name}.csv", index=False)
        counts[name] = int(len(df))
    manifest = {"data_cut": DATA_CUT.isoformat(), "history_from": str(HISTORY_FROM.date()), "counts": counts}
    (SEED_DIR / "manifest.json").write_text(json.dumps(manifest, indent=2))
    print(f"  seed exported to {SEED_DIR}: {counts}")
    return manifest
