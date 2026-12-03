"""Synthetic policy layer: one individual indemnity policy per member.

Distributions are chosen by the team and stated here (and in the report):
  * product: Senior Shield if entry age >= 60 (70%), else Comprehensive 35% / Basic 65%;
  * sum insured: uniform over the product's options;
  * inception date: uniform between 2014-01-01 and 2025-06-30, never before the member turns 0;
  * 6% of policies lapse (coverage ends) at a random date after inception;
  * pre-existing disease (PED): a chronic condition with onset before inception is declared with
    probability 0.85; the remaining 15% are undisclosed, which feeds the moratorium / non-disclosure rule.
"""

from __future__ import annotations

from datetime import date, timedelta

import numpy as np
import pandas as pd

from ..config import RANDOM_SEED
from ..reference import products

INCEPTION_FROM = date(2014, 1, 1)
INCEPTION_TO = date(2025, 6, 30)


def age_on(birth: pd.Timestamp | date, on: date) -> int:
    b = birth.date() if isinstance(birth, pd.Timestamp) else birth
    return on.year - b.year - ((on.month, on.day) < (b.month, b.day))


def build_policies(members: pd.DataFrame, conditions: pd.DataFrame, seed: int = RANDOM_SEED
                   ) -> tuple[pd.DataFrame, pd.DataFrame]:
    rng = np.random.default_rng(seed + 1)
    prod = {p["productCode"]: p for p in products()["products"]}
    span = (INCEPTION_TO - INCEPTION_FROM).days

    rows = []
    for i, m in enumerate(members.itertuples(index=False)):
        birth = pd.Timestamp(m.birth_date).date()
        start = max(INCEPTION_FROM, birth + timedelta(days=90))
        if start >= INCEPTION_TO:
            start = INCEPTION_TO - timedelta(days=30)
        inception = start + timedelta(days=int(rng.integers(0, max((INCEPTION_TO - start).days, 1))))
        entry_age = age_on(birth, inception)
        if entry_age >= 60 and rng.random() < 0.7:
            code = "SENIOR"
        else:
            code = "COMP" if rng.random() < 0.35 else "BASIC"
        si = int(rng.choice(prod[code]["sumInsuredOptions"]))
        lapse = None
        if rng.random() < 0.06:
            lapse = inception + timedelta(days=int(rng.integers(200, 365 * 6)))
        rows.append({
            "policy_id": f"POL-{i + 1:06d}",
            "policy_number": f"PRISM/{code}/{inception.year}/{i + 1:06d}",
            "member_id": m.member_id,
            "product_code": code,
            "sum_insured": si,
            "inception_date": inception,
            "lapse_date": lapse,
            "entry_age": entry_age,
        })
    policies = pd.DataFrame(rows)

    chronic = conditions[conditions["chronic"]][["member_id", "code", "description", "start"]]
    j = chronic.merge(policies[["policy_id", "member_id", "inception_date"]], on="member_id")
    j = j[j["start"].dt.date < j["inception_date"]]
    declared = rng.random(len(j)) < 0.85
    peds = j[declared].rename(columns={"start": "onset_date"})
    peds = peds.assign(declared_on=peds["inception_date"])[
        ["policy_id", "member_id", "code", "description", "onset_date", "declared_on"]]
    print(f"  policies: {len(policies)}  PED declarations: {len(peds)}  undisclosed pre-inception conditions: "
          f"{int((~declared).sum())}")
    return policies, peds
