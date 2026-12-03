"""Hard wall: no member-health / risk field may ever enter the fraud-scoring (routing) contract."""

import pathlib
import re

from pydantic import BaseModel

from prism_ml.api.schemas import FraudScoreRequest

FORBIDDEN = re.compile(r"risk|health|band|probab|condition|diagnos.*history|hba1c|chronic", re.I)


def _fields(model: type[BaseModel], prefix=""):
    for name, f in model.model_fields.items():
        yield prefix + name
        ann = f.annotation
        for t in getattr(ann, "__args__", (ann,)):
            if isinstance(t, type) and issubclass(t, BaseModel):
                yield from _fields(t, prefix + name + ".")


def test_fraud_request_has_no_member_risk_fields():
    names = list(_fields(FraudScoreRequest))
    assert "claim.diagnosis_code" in names  # the claim's own diagnosis is a claim fact, allowed
    bad = [n for n in names if FORBIDDEN.search(n.split(".")[-1]) and n != "claim.diagnosis_code"]
    assert not bad, f"member-risk-like fields in fraud contract: {bad}"


def test_fraud_modules_never_touch_risk_model_or_hidden_labels():
    root = pathlib.Path(__file__).resolve().parents[1] / "prism_ml" / "fraud"
    for f in ["features.py", "train.py", "model.py"]:
        src = (root / f).read_text()
        assert "hidden_labels" not in src.lower() and "HIDDEN_LABELS" not in src, f"{f} reads hidden labels"
        assert "risk" not in re.sub(r"#.*", "", src).lower().replace("no member health-risk", ""), \
            f"{f} references the risk model"
