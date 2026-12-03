"""Versioned REST contract (v1). The OpenAPI document is served at /openapi.json.

HARD WALL: `FraudScoreRequest` (and everything it contains) has no member-health or risk field.
tests/test_contract.py fails the build if one is ever added.
"""

from __future__ import annotations

from datetime import date
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid")


# ---------------- risk ----------------
class MemberInfo(_Strict):
    member_id: str
    birth_date: date
    gender: Literal["M", "F"]


class EncounterIn(_Strict):
    encounter_class: str
    start: date
    stop: date
    cost_inr: float = Field(ge=0)


class ConditionIn(_Strict):
    code: str
    start: date
    chronic: bool


class ObservationIn(_Strict):
    code: str
    date: date
    value: float


class MedicationIn(_Strict):
    code: str
    start: date
    stop: date
    cost_inr: float = Field(ge=0)


class History(_Strict):
    encounters: list[EncounterIn] = []
    conditions: list[ConditionIn] = []
    observations: list[ObservationIn] = []
    medications: list[MedicationIn] = []


class RiskScoreRequest(_Strict):
    member: MemberInfo
    index_date: date
    history: History


class RiskFactor(BaseModel):
    feature: str
    label: str
    value: float | None
    shap: float
    direction: str


class RiskScoreResponse(BaseModel):
    member_id: str
    model_version: str
    index_date: date
    probability: float
    raw_score: float
    band: Literal["Low", "Medium", "High"]
    top_factors: list[RiskFactor]
    explanation_space: str
    feature_snapshot_hash: str
    features: dict[str, float | None]


class RiskBatchRequest(_Strict):
    items: list[RiskScoreRequest] = Field(max_length=500)


class RiskBatchResponse(BaseModel):
    results: list[RiskScoreResponse]


# ---------------- fraud ----------------
class ClaimItemIn(_Strict):
    category: Literal["ROOM_RENT", "ICU", "NURSING", "PROFESSIONAL_FEES", "OT_CHARGES", "PHARMACY",
                      "CONSUMABLES", "IMPLANTS", "DIAGNOSTICS", "OTHER"]
    amount: float = Field(ge=0)


class ClaimIn(_Strict):
    claim_id: str
    claim_type: Literal["CASHLESS", "REIMBURSEMENT"]
    admission_date: date
    discharge_date: date
    submitted_at: date
    package_code: str
    diagnosis_code: str
    los_days: int = Field(ge=0)
    claimed_amount: float = Field(gt=0)
    package_benchmark: float = Field(gt=0)
    days_since_inception: int
    items: list[ClaimItemIn] = Field(min_length=1)


class ProviderContext(_Strict):
    provider_id: str
    specialty: str
    tier: int = Field(ge=1, le=3)
    claims_30d: int = Field(ge=1, description="provider claims submitted in the trailing 30 days incl. this one")
    mean_amount_30d: float = Field(ge=0)
    high_value_share_30d: float = Field(ge=0, le=1)


class ClaimContext(_Strict):
    exact_dup_count: int = Field(ge=0)
    near_dup_count: int = Field(ge=0)
    member_claims_90d: int = Field(ge=0)
    provider: ProviderContext


class FraudScoreRequest(_Strict):
    claim: ClaimIn
    context: ClaimContext


class TriggeredRule(BaseModel):
    rule_id: str
    description: str
    weight: float
    hard: bool


class FraudFactor(BaseModel):
    feature: str
    label: str
    value: float
    contribution: float


class FraudScoreResponse(BaseModel):
    claim_id: str
    model_version: str
    anomaly_percentile: float
    anomaly_strength: float
    rule_score: float
    combined_score: float
    recommended_threshold: float
    hard_rule_triggered: bool
    triggered_rules: list[TriggeredRule]
    top_features: list[FraudFactor]


class Health(BaseModel):
    status: str
    risk_model: str | None
    fraud_model: str | None
