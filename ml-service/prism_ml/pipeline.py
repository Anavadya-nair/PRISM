"""One-command reproducible pipeline.

    python -m prism_ml.pipeline all            # everything below, in order
    python -m prism_ml.pipeline generate --n 20000
    python -m prism_ml.pipeline ingest | layers | inject | risk | fraud | evaluate | golden | seed

Set PRISM_SYNTHEA_DIR to a real Synthea output/csv folder and skip `generate` to use real Synthea.
"""

from __future__ import annotations

import argparse
import time

import pandas as pd

from .config import CLAIMS_DIR, GENERATED_DIR, RANDOM_SEED


def step_generate(n: int):
    from .synth.generate import generate
    generate(n, RANDOM_SEED)


def step_ingest():
    from .data.ingest import ingest
    ingest()


def step_layers():
    from .data.claims import build_claims
    from .data.ingest import load_processed
    from .data.policies import build_policies
    print("Building policy and claims layers")
    t = load_processed()
    policies, peds = build_policies(t["members"], t["conditions"])
    (GENERATED_DIR / "policy").mkdir(parents=True, exist_ok=True)
    policies.to_csv(GENERATED_DIR / "policy" / "policies.csv", index=False)
    peds.to_csv(GENERATED_DIR / "policy" / "ped_declarations.csv", index=False)
    claims, items = build_claims(t, policies)
    CLAIMS_DIR.mkdir(parents=True, exist_ok=True)
    claims.to_csv(CLAIMS_DIR / "claims_clean.csv", index=False)
    items.to_csv(CLAIMS_DIR / "items_clean.csv", index=False)


def step_inject():
    from .data.ingest import load_processed
    from .fraud.inject import inject
    print("Blind anomaly injection (teammate-owned step)")
    t = load_processed()
    c = pd.read_csv(CLAIMS_DIR / "claims_clean.csv", dtype={"diagnosis_code": str, "procedure_code": str})
    c["procedure_code"] = c["procedure_code"].fillna("")
    i = pd.read_csv(CLAIMS_DIR / "items_clean.csv")
    pol = pd.read_csv(GENERATED_DIR / "policy" / "policies.csv")
    inject(c, i, t["members"], t["providers"], pol)


def step_risk():
    from .risk.train import train
    train()


def step_fraud():
    from .fraud.train import train
    train()


def step_evaluate():
    from .fraud.evaluate import evaluate
    print("Evaluating fraud scorer against hidden labels")
    evaluate()


def step_golden():
    from .adjudication.golden import write
    print("Writing golden claim set")
    write()


def step_seed():
    from .data.seed import export_seed
    print("Exporting backend seed")
    export_seed()


STEPS = {"generate": step_generate, "ingest": step_ingest, "layers": step_layers, "inject": step_inject,
         "risk": step_risk, "fraud": step_fraud, "evaluate": step_evaluate, "golden": step_golden,
         "seed": step_seed}


def main():
    ap = argparse.ArgumentParser(description="PRISM ML pipeline")
    ap.add_argument("step", choices=["all", *STEPS])
    ap.add_argument("--n", type=int, default=20000, help="patients to generate")
    args = ap.parse_args()
    order = list(STEPS) if args.step == "all" else [args.step]
    for s in order:
        t = time.time()
        print(f"\n=== {s} ===")
        STEPS[s](args.n) if s == "generate" else STEPS[s]()
        print(f"--- {s} done in {time.time() - t:.0f}s")


if __name__ == "__main__":
    main()
