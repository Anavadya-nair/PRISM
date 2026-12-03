"""The oracle must reproduce every hand-computed golden case, and the golden set must cover every rule."""

import json

import pytest

from prism_ml.adjudication.golden import HAND_CASES, OUT
from prism_ml.adjudication.oracle import adjudicate, months_between
from datetime import date


@pytest.mark.parametrize("case", HAND_CASES, ids=[c["caseId"] for c in HAND_CASES])
def test_hand_cases(case):
    r = adjudicate(case)
    for k in ["decision", "payableAmount", "ruleConflict", "denialClause", "ruleVersion"]:
        assert str(r[k]) == str(case["expected"][k]), f"{case['caseId']} {k}: {r[k]} != {case['expected'][k]}"


def test_months_between():
    assert months_between(date(2021, 1, 15), date(2024, 3, 10)) == 37
    assert months_between(date(2023, 1, 15), date(2025, 1, 15)) == 24
    assert months_between(date(2023, 1, 15), date(2025, 1, 14)) == 23


def test_golden_file_covers_every_rule():
    if not OUT.exists():
        pytest.skip("golden set not generated")
    data = json.loads(OUT.read_text())
    assert data["count"] >= 150
    fired = {r for c in data["cases"] for r in c["expected"]["firedRules"]}
    for rule in ["R01", "R02", "R03", "R04", "R05-CONFLICT", "R05-MORATORIUM", "R06", "R07", "R08-ROOM",
                 "R08-ICU", "R09", "R10", "R11"]:
        assert rule in fired, f"golden set never exercises {rule}"
    # every stored expectation must still agree with the oracle
    for c in data["cases"]:
        r = adjudicate(c)
        assert r["payableAmount"] == c["expected"]["payableAmount"], c["caseId"]
        assert r["decision"] == c["expected"]["decision"], c["caseId"]
