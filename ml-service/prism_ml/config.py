"""Central paths and constants. Override paths with environment variables."""

from __future__ import annotations

import os
from datetime import date
from pathlib import Path

ML_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = ML_ROOT.parent

DATA_DIR = Path(os.environ.get("PRISM_DATA_DIR", REPO_ROOT / "data"))
REFERENCE_DIR = DATA_DIR / "reference"
# Synthea-format CSV input. Point this at a real Synthea `output/csv` folder to use real Synthea.
SYNTHEA_DIR = Path(os.environ.get("PRISM_SYNTHEA_DIR", DATA_DIR / "synthea"))
GENERATED_DIR = DATA_DIR / "generated"
PROCESSED_DIR = GENERATED_DIR / "processed"
CLAIMS_DIR = GENERATED_DIR / "claims"
# Written ONLY by the injection script (owned by a different teammate). The modeller's code never reads it.
HIDDEN_LABELS_DIR = GENERATED_DIR / "hidden_labels"
SEED_DIR = GENERATED_DIR / "seed"

ARTIFACTS_DIR = Path(os.environ.get("PRISM_ARTIFACTS_DIR", ML_ROOT / "artifacts"))
RESULTS_DIR = REPO_ROOT / "evaluation" / "results"

# Simulation window. History runs to the "data cut" date; live scoring uses it as index date.
HISTORY_START = date(2018, 1, 1)
DATA_CUT = date(2026, 11, 30)
CLAIMS_START = date(2023, 1, 1)

# Risk model index dates (time split): train on earlier, test on later.
TRAIN_INDEX_DATES = [date(2021, 1, 1), date(2022, 1, 1), date(2023, 1, 1)]
CALIBRATION_INDEX_DATE = date(2024, 1, 1)
TEST_INDEX_DATE = date(2025, 1, 1)

TOP_COST_QUANTILE = 0.90  # label = 1 if next-12-month cost is in the top 10%

# Risk bands on calibrated probability (documented thresholds).
BAND_MEDIUM = 0.10
BAND_HIGH = 0.30

RANDOM_SEED = 2026
