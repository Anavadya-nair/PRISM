"""Synthetic claims layer: every inpatient / day-care encounter from CLAIMS_START becomes an itemised claim.

Itemisation (package rate P scaled by city tier; room rates scaled by tier; all amounts in rupees):
    ROOM_RENT          ward days x room rate (room category chosen per claim)
    ICU                ICU days  x ICU rate
    NURSING            LOS x 400
    PROFESSIONAL_FEES  30% of P (surgical / day care) or 12% (medical)
    OT_CHARGES         12% of P (surgical / day care only)
    PHARMACY           18% of P
    CONSUMABLES        4% of P  (non-payable unless the product covers consumables)
    IMPLANTS           package implant cost (not tier-scaled)
    DIAGNOSTICS        12% of P
    OTHER              20% of P (medical) or 6% (surgical / day care)
Each percentage line is jittered by +/-10%. `package_benchmark` is the expected bill at the package rate
in a general ward, used by the fraud rule "billed amount far above package rate".
"""

from __future__ import annotations

from datetime import timedelta

import numpy as np
import pandas as pd

from ..config import CLAIMS_START, DATA_CUT, RANDOM_SEED
from ..reference import TIER_MULTIPLIER, package_rates, products, room_rates

ROOM_CHOICES = ["GENERAL", "SEMI_PRIVATE", "PRIVATE", "DELUXE"]


def package_benchmark(package_code: str, tier: int) -> float:
    pk = package_rates().loc[package_code]
    mult = TIER_MULTIPLIER[tier]
    los = int(pk["typical_los"]) if pk["kind"] != "DayCare" else 0
    return round(float(pk["base_rate_inr"]) * mult + los * (room_rates()["GENERAL"] * mult + 400)
                 + float(pk["implant_inr"]), 2)


def itemise(package_code: str, los: int, tier: int, room: str, rng: np.random.Generator) -> list[dict]:
    pk = package_rates().loc[package_code]
    mult = TIER_MULTIPLIER[tier]
    p = float(pk["base_rate_inr"]) * mult
    rates = room_rates()
    kind = pk["kind"]
    surgical = kind in ("Surgical", "DayCare")

    def j(x: float) -> float:
        return round(x * float(rng.uniform(0.9, 1.1)), 0)

    items: list[dict] = []
    if kind != "DayCare":
        icu = min(int(pk["icu_days"]), max(los - 1, 0))
        ward = max(los - icu, 1)
        items.append({"category": "ROOM_RENT", "description": f"Room rent - {room.replace('_', ' ').title()}",
                      "quantity": ward, "unit_price": round(rates[room] * mult, 0)})
        if icu:
            items.append({"category": "ICU", "description": "ICU charges", "quantity": icu,
                          "unit_price": round(rates["ICU"] * mult, 0)})
        items.append({"category": "NURSING", "description": "Nursing charges", "quantity": los,
                      "unit_price": round(400 * mult, 0)})
    items.append({"category": "PROFESSIONAL_FEES", "description": "Surgeon / physician fees", "quantity": 1,
                  "unit_price": j(p * (0.30 if surgical else 0.12))})
    if surgical:
        items.append({"category": "OT_CHARGES", "description": "Operation theatre charges", "quantity": 1,
                      "unit_price": j(p * 0.12)})
    items.append({"category": "PHARMACY", "description": "Medicines", "quantity": 1, "unit_price": j(p * 0.18)})
    items.append({"category": "CONSUMABLES", "description": "Consumables and non-medical items", "quantity": 1,
                  "unit_price": j(p * 0.04)})
    if float(pk["implant_inr"]) > 0:
        items.append({"category": "IMPLANTS", "description": "Implants", "quantity": 1,
                      "unit_price": float(pk["implant_inr"])})
    items.append({"category": "DIAGNOSTICS", "description": "Investigations", "quantity": 1,
                  "unit_price": j(p * 0.12)})
    items.append({"category": "OTHER", "description": "Hospital services", "quantity": 1,
                  "unit_price": j(p * (0.06 if surgical else 0.20))})
    for it in items:
        it["amount"] = round(it["quantity"] * it["unit_price"], 2)
    return items


def build_claims(tables: dict[str, pd.DataFrame], policies: pd.DataFrame, seed: int = RANDOM_SEED
                 ) -> tuple[pd.DataFrame, pd.DataFrame]:
    rng = np.random.default_rng(seed + 2)
    req_docs = products()["requiredDocuments"]
    pk = package_rates()
    enc = tables["encounters"]
    members = tables["members"].set_index("member_id")
    providers = tables["providers"].set_index("provider_id")
    pol = policies.set_index("member_id")
    chronic = tables["conditions"][tables["conditions"]["chronic"]]
    chronic_by_member = {m: g for m, g in chronic.groupby("member_id")}

    ip = enc[(enc["encounter_class"] == "inpatient") & (enc["start"] >= pd.Timestamp(CLAIMS_START))
             & (enc["stop"] <= pd.Timestamp(DATA_CUT))].sort_values("start")

    claims, items = [], []
    seq = 0
    for e in ip.itertuples(index=False):
        if e.member_id not in pol.index:
            continue
        p = pol.loc[e.member_id]
        adm = e.start.date()
        inception = pd.Timestamp(p["inception_date"]).date()
        lapse = p["lapse_date"]
        lapse = None if pd.isna(lapse) else pd.Timestamp(lapse).date()
        covered = inception <= adm and (lapse is None or adm < lapse)
        if not covered and rng.random() > 0.25:
            continue  # most people do not claim when they know they are not covered
        seq += 1
        claim_id = f"CLM-{seq:07d}"
        tier = int(members.loc[e.member_id, "tier"])
        prov = providers.loc[e.provider_id] if e.provider_id in providers.index else None
        network = bool(prov["network"]) if prov is not None else False
        si = float(p["sum_insured"])
        shift = 0.10 * (tier == 1) + (0.10 if si >= 1_000_000 else 0)
        probs = np.array([0.35 - shift, 0.35, 0.22 + shift / 2, 0.08 + shift / 2])
        room = str(rng.choice(ROOM_CHOICES, p=probs / probs.sum()))
        los = int(e.los_days)
        lines = itemise(e.package_code, los, tier, room, rng)
        claimed = round(sum(l["amount"] for l in lines), 2)
        ctype = "CASHLESS" if network and rng.random() < 0.75 else "REIMBURSEMENT"
        discharge = e.stop.date()
        submitted = discharge if ctype == "CASHLESS" else discharge + timedelta(days=int(rng.integers(2, 26)))
        docs = list(req_docs[ctype])
        if rng.random() < 0.06:
            docs.remove(docs[int(rng.integers(0, len(docs)))])
        hist = chronic_by_member.get(e.member_id)
        prior = "" if hist is None else ";".join(
            f"{r.code}:{r.start.date().isoformat()}" for r in hist.itertuples() if r.start.date() <= adm)
        claims.append({
            "claim_id": claim_id,
            "claim_number": f"CLM-{adm.year}-{seq:06d}",
            "member_id": e.member_id,
            "policy_id": p["policy_id"],
            "provider_id": e.provider_id,
            "encounter_id": e.encounter_id,
            "claim_type": ctype,
            "admission_date": adm,
            "discharge_date": discharge,
            "submitted_at": submitted,
            "days_since_inception": (adm - inception).days,
            "diagnosis_code": e.reason_code,
            "diagnosis_description": e.reason_description,
            "package_code": e.package_code,
            "procedure_code": e.procedure_code,
            "is_accident": bool(pk.loc[e.package_code, "is_accident"]),
            "room_category": room if pk.loc[e.package_code, "kind"] != "DayCare" else "DAYCARE",
            "los_days": los,
            "claimed_amount": claimed,
            "package_benchmark": package_benchmark(e.package_code, tier),
            "documents_submitted": ";".join(docs),
            "prior_conditions": prior,
        })
        for n, l in enumerate(lines, start=1):
            items.append({"claim_id": claim_id, "line_no": n, **l})
    claims_df = pd.DataFrame(claims)
    items_df = pd.DataFrame(items)
    print(f"  claims: {len(claims_df)}  claim items: {len(items_df)}")
    return claims_df, items_df
