"""End-to-end API tests against the trained artefacts (skipped if the pipeline has not been run)."""

import pytest
from fastapi.testclient import TestClient

from prism_ml.api.main import app
from prism_ml.config import ARTIFACTS_DIR

pytestmark = pytest.mark.skipif(not (ARTIFACTS_DIR / "risk" / "model.joblib").exists()
                                or not (ARTIFACTS_DIR / "fraud" / "model.joblib").exists(),
                                reason="run `python -m prism_ml.pipeline all` first")


@pytest.fixture(scope="module")
def client():
    with TestClient(app) as c:
        yield c


RISK_REQ = {
    "member": {"member_id": "m-test", "birth_date": "1958-02-11", "gender": "M"},
    "index_date": "2026-11-30",
    "history": {
        "encounters": [{"encounter_class": "inpatient", "start": "2026-03-01", "stop": "2026-03-06", "cost_inr": 95000},
                       {"encounter_class": "emergency", "start": "2026-02-20", "stop": "2026-02-20", "cost_inr": 6000}],
        "conditions": [{"code": "44054006", "start": "2012-01-01", "chronic": True},
                       {"code": "53741008", "start": "2019-01-01", "chronic": True}],
        "observations": [{"code": "4548-4", "date": "2025-09-01", "value": 9.4}],
        "medications": [{"code": "MED-METF", "start": "2026-01-01", "stop": "2026-11-30", "cost_inr": 3500}],
    },
}

FRAUD_REQ = {
    "claim": {"claim_id": "c-test", "claim_type": "CASHLESS", "admission_date": "2026-10-01",
              "discharge_date": "2026-10-05", "submitted_at": "2026-10-05", "package_code": "PKG-MED-PNEU",
              "diagnosis_code": "233604007", "los_days": 4, "claimed_amount": 44700, "package_benchmark": 43000,
              "days_since_inception": 900,
              "items": [{"category": "ROOM_RENT", "amount": 20000}, {"category": "PHARMACY", "amount": 6300},
                        {"category": "PROFESSIONAL_FEES", "amount": 4200}, {"category": "DIAGNOSTICS", "amount": 4200},
                        {"category": "OTHER", "amount": 10000}]},
    "context": {"exact_dup_count": 0, "near_dup_count": 0, "member_claims_90d": 0,
                "provider": {"provider_id": "p1", "specialty": "Multispeciality", "tier": 2, "claims_30d": 3,
                             "mean_amount_30d": 50000, "high_value_share_30d": 0.1}},
}


def test_health(client):
    h = client.get("/health").json()
    assert h["risk_model"] and h["fraud_model"]


def test_risk_score(client):
    r = client.post("/v1/risk/score", json=RISK_REQ)
    assert r.status_code == 200, r.text
    body = r.json()
    assert 0 <= body["probability"] <= 1
    assert body["band"] in {"Low", "Medium", "High"}
    assert len(body["top_factors"]) == 5
    assert len(body["feature_snapshot_hash"]) == 64


def test_fraud_score_clean_vs_duplicate(client):
    clean = client.post("/v1/fraud/score", json=FRAUD_REQ).json()
    dup_req = {**FRAUD_REQ, "context": {**FRAUD_REQ["context"], "exact_dup_count": 1}}
    dup = client.post("/v1/fraud/score", json=dup_req).json()
    assert dup["hard_rule_triggered"] and not clean["hard_rule_triggered"]
    assert dup["combined_score"] > clean["combined_score"]
    assert any(r["rule_id"] == "F-DUP-EXACT" for r in dup["triggered_rules"])


def test_fraud_rejects_extra_fields(client):
    bad = {**FRAUD_REQ, "context": {**FRAUD_REQ["context"], "member_risk_band": "High"}}
    assert client.post("/v1/fraud/score", json=bad).status_code == 422
