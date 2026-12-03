"""Build the golden claim set (objective O3): >= 150 cases covering every adjudication rule.

Two kinds of cases:
  * HAND cases (10): expected values worked out by hand on paper, written literally below, with the
    working shown in `working`. The oracle is tested against them (tests/test_oracle.py).
  * GENERATED cases (~160): scenario templates that target each rule and its boundaries; expected values
    come from the independent oracle. The C# engine must match all of them exactly.
Output: backend/tests/Prism.Tests/Golden/golden_claims.json
"""

from __future__ import annotations

import json
from datetime import date, timedelta

import numpy as np

from ..config import REPO_ROOT
from ..data.claims import itemise
from .oracle import adjudicate

OUT = REPO_ROOT / "backend" / "tests" / "Prism.Tests" / "Golden" / "golden_claims.json"


def _it(cat, qty, unit, desc=None):
    return {"category": cat, "description": desc or cat.replace("_", " ").title(), "quantity": qty,
            "unitPrice": unit, "amount": round(qty * unit, 2)}


PNEU_ITEMS = [_it("ROOM_RENT", 4, 5000), _it("NURSING", 4, 400), _it("PROFESSIONAL_FEES", 1, 4200),
              _it("PHARMACY", 1, 6300), _it("CONSUMABLES", 1, 1400), _it("DIAGNOSTICS", 1, 4200),
              _it("OTHER", 1, 7000)]

HAND_CASES = [
    {"caseId": "H-01", "category": "room-rent-proportionate",
     "description": "Basic 3L, private room Rs 5000/day above 1% cap (Rs 3000): proportionate deduction",
     "policy": {"productCode": "BASIC", "sumInsured": 300000, "inceptionDate": "2020-01-10", "lapseDate": None, "entryAge": 40},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-03-15", "dischargeDate": "2025-03-19", "packageCode": "PKG-MED-PNEU",
               "diagnosisCode": "233604007", "isAccident": False, "items": PNEU_ITEMS, "priorConditions": []},
     "working": "claimed 44,700. Consumables 1,400 -> 0. Cap 3,000 < 5,000: ratio 0.6. Room 3,000x4=12,000; "
                "nursing 1,600x0.6=960; fees 4,200x0.6=2,520; other 7,000x0.6=4,200; pharmacy 6,300 and diagnostics "
                "4,200 exempt. Admissible 30,180. Co-pay 0. Payable 30,180.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "30180.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "BASIC-v2024.1"}},
    {"caseId": "H-02", "category": "clean-approve",
     "description": "Comprehensive 5L, same bill: no room cap, consumables covered -> paid in full",
     "policy": {"productCode": "COMP", "sumInsured": 500000, "inceptionDate": "2020-01-10", "lapseDate": None, "entryAge": 40},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-03-15", "dischargeDate": "2025-03-19", "packageCode": "PKG-MED-PNEU",
               "diagnosisCode": "233604007", "isAccident": False, "items": PNEU_ITEMS, "priorConditions": []},
     "working": "No cap, consumables covered, co-pay 0: payable = claimed = 44,700.",
     "expected": {"decision": "APPROVED", "payableAmount": "44700.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "COMP-v2024.1"}},
    {"caseId": "H-03", "category": "copay",
     "description": "Senior Shield 5L, cataract day care, 20% co-pay",
     "policy": {"productCode": "SENIOR", "sumInsured": 500000, "inceptionDate": "2019-06-01", "lapseDate": None, "entryAge": 65},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-08-10", "dischargeDate": "2025-08-10", "packageCode": "PKG-OPHT-CAT",
               "diagnosisCode": "PRISM-A-CAT", "isAccident": False, "priorConditions": [],
               "items": [_it("PROFESSIONAL_FEES", 1, 9000), _it("OT_CHARGES", 1, 3600), _it("PHARMACY", 1, 5400),
                         _it("CONSUMABLES", 1, 1200), _it("IMPLANTS", 1, 8000), _it("DIAGNOSTICS", 1, 3600),
                         _it("OTHER", 1, 1800)]},
     "working": "claimed 32,600. 74 months > 24 specific waiting. Consumables -> 0: 31,400. Sub-limit 50,000 not hit. "
                "Co-pay 20% = 6,280. Payable 25,120.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "25120.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "SENIOR-v2024.1"}},
    {"caseId": "H-04", "category": "sublimit",
     "description": "Basic 3L, knee replacement capped by Rs 1,50,000 sub-limit",
     "policy": {"productCode": "BASIC", "sumInsured": 300000, "inceptionDate": "2018-01-01", "lapseDate": None, "entryAge": 58},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-01-20", "dischargeDate": "2025-01-25", "packageCode": "PKG-ORTH-TKR",
               "diagnosisCode": "239873007", "isAccident": False, "priorConditions": [],
               "items": [_it("ROOM_RENT", 4, 3000), _it("NURSING", 5, 400), _it("PROFESSIONAL_FEES", 1, 54000),
                         _it("OT_CHARGES", 1, 21600), _it("PHARMACY", 1, 32400), _it("CONSUMABLES", 1, 7200),
                         _it("IMPLANTS", 1, 60000), _it("DIAGNOSTICS", 1, 21600), _it("OTHER", 1, 10800)]},
     "working": "claimed 2,21,600. Room 3,000 = cap, no deduction. Consumables -> 0: 2,14,400. "
                "Sub-limit 1,50,000. Entry age 58 -> co-pay 0. Payable 1,50,000.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "150000.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "BASIC-v2024.1"}},
    {"caseId": "H-05", "category": "initial-waiting",
     "description": "Illness admission 19 days after inception: 30-day initial waiting period",
     "policy": {"productCode": "BASIC", "sumInsured": 300000, "inceptionDate": "2025-05-01", "lapseDate": None, "entryAge": 30},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-05-20", "dischargeDate": "2025-05-24", "packageCode": "PKG-MED-PNEU",
               "diagnosisCode": "233604007", "isAccident": False, "items": PNEU_ITEMS, "priorConditions": []},
     "working": "20 May < 1 May + 30 days, not an accident -> denied under clause 4.1.",
     "expected": {"decision": "DENIED", "payableAmount": "0.00", "ruleConflict": False,
                  "denialClause": "4.1", "ruleVersion": "BASIC-v2024.1"}},
    {"caseId": "H-06", "category": "initial-waiting-accident",
     "description": "Accidental fracture 19 days after inception: accident exemption",
     "policy": {"productCode": "COMP", "sumInsured": 500000, "inceptionDate": "2025-05-01", "lapseDate": None, "entryAge": 30},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-05-20", "dischargeDate": "2025-05-24", "packageCode": "PKG-ORTH-ORIF",
               "diagnosisCode": "PRISM-A-FRACT", "isAccident": True, "priorConditions": [],
               "items": [_it("ROOM_RENT", 3, 1500), _it("NURSING", 4, 400), _it("PROFESSIONAL_FEES", 1, 21000),
                         _it("OT_CHARGES", 1, 8400), _it("PHARMACY", 1, 12600), _it("CONSUMABLES", 1, 2800),
                         _it("IMPLANTS", 1, 15000), _it("DIAGNOSTICS", 1, 8400), _it("OTHER", 1, 4200)]},
     "working": "Accident: initial waiting does not apply. Comprehensive: no cap, consumables covered. 78,500.",
     "expected": {"decision": "APPROVED", "payableAmount": "78500.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "COMP-v2024.1"}},
    {"caseId": "H-07", "category": "ped-waiting-version",
     "description": "Declared hypertension, stroke at 37 months, before 2024 reform (PED waiting 48m)",
     "policy": {"productCode": "BASIC", "sumInsured": 300000, "inceptionDate": "2021-01-15", "lapseDate": None, "entryAge": 50},
     "pedDeclarations": [{"code": "38341003", "onsetDate": "2018-03-01"}], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2024-03-10", "dischargeDate": "2024-03-17", "packageCode": "PKG-NEUR-STROKE",
               "diagnosisCode": "230690007", "isAccident": False, "priorConditions": [{"code": "38341003", "onsetDate": "2018-03-01"}],
               "items": [_it("ROOM_RENT", 5, 1500), _it("ICU", 2, 9000), _it("NURSING", 7, 400)]},
     "working": "Version on 10 Mar 2024 = BASIC-v2023.1 (PED 48m). Months 15 Jan 2021 -> 10 Mar 2024 = 37 < 48 -> 4.3.",
     "expected": {"decision": "DENIED", "payableAmount": "0.00", "ruleConflict": False,
                  "denialClause": "4.3", "ruleVersion": "BASIC-v2023.1"}},
    {"caseId": "H-08", "category": "ped-waiting-version",
     "description": "Same member, stroke at 38 months after the reform (PED waiting 36m) -> covered, ICU capped",
     "policy": {"productCode": "BASIC", "sumInsured": 300000, "inceptionDate": "2021-01-15", "lapseDate": None, "entryAge": 50},
     "pedDeclarations": [{"code": "38341003", "onsetDate": "2018-03-01"}], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2024-04-10", "dischargeDate": "2024-04-17", "packageCode": "PKG-NEUR-STROKE",
               "diagnosisCode": "230690007", "isAccident": False, "priorConditions": [{"code": "38341003", "onsetDate": "2018-03-01"}],
               "items": [_it("ROOM_RENT", 7, 1500), _it("ICU", 2, 9000), _it("NURSING", 7, 400),
                         _it("PROFESSIONAL_FEES", 1, 9600), _it("PHARMACY", 1, 14400), _it("CONSUMABLES", 1, 3200),
                         _it("DIAGNOSTICS", 1, 9600), _it("OTHER", 1, 16000)]},
     "working": "Version BASIC-v2024.1 (PED 36m); months = 38 -> passes. claimed 84,100. Room 1,500 <= 3,000. "
                "ICU cap 2% = 6,000 < 9,000 -> ICU 12,000. Consumables -> 0. Admissible 74,900.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "74900.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "BASIC-v2024.1"}},
    {"caseId": "H-09", "category": "sum-insured-balance",
     "description": "Comprehensive 5L with Rs 4,80,000 already paid this policy year",
     "policy": {"productCode": "COMP", "sumInsured": 500000, "inceptionDate": "2020-01-10", "lapseDate": None, "entryAge": 40},
     "pedDeclarations": [], "paidInPolicyYear": 480000,
     "claim": {"admissionDate": "2025-03-15", "dischargeDate": "2025-03-19", "packageCode": "PKG-MED-PNEU",
               "diagnosisCode": "233604007", "isAccident": False, "items": PNEU_ITEMS, "priorConditions": []},
     "working": "Admissible 44,700 but balance 5,00,000 - 4,80,000 = 20,000. Payable 20,000.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "20000.00", "ruleConflict": False,
                  "denialClause": None, "ruleVersion": "COMP-v2024.1"}},
    {"caseId": "H-10", "category": "non-disclosure-conflict",
     "description": "Undisclosed coronary heart disease (onset before inception), MI at 43 months: rule conflict",
     "policy": {"productCode": "BASIC", "sumInsured": 500000, "inceptionDate": "2022-02-01", "lapseDate": None, "entryAge": 52},
     "pedDeclarations": [], "paidInPolicyYear": 0,
     "claim": {"admissionDate": "2025-09-05", "dischargeDate": "2025-09-10", "packageCode": "PKG-CARD-MI-MED",
               "diagnosisCode": "22298006", "isAccident": False, "priorConditions": [{"code": "53741008", "onsetDate": "2019-05-01"}],
               "items": [_it("ROOM_RENT", 3, 2500), _it("ICU", 2, 9000), _it("NURSING", 5, 400),
                         _it("PROFESSIONAL_FEES", 1, 7200), _it("PHARMACY", 1, 10800), _it("CONSUMABLES", 1, 2400),
                         _it("DIAGNOSTICS", 1, 7200), _it("OTHER", 1, 12000)]},
     "working": "CAD onset 2019 < inception 2022, not declared, 43 months < moratorium 60 -> conflict flag; "
                "amount still computed: claimed 67,100, consumables -> 0, room 2,500 <= 5,000, ICU 9,000 <= 10,000. 64,700.",
     "expected": {"decision": "PARTIALLY_APPROVED", "payableAmount": "64700.00", "ruleConflict": True,
                  "denialClause": None, "ruleVersion": "BASIC-v2024.1"}},
]


class _Builder:
    def __init__(self, seed=7):
        self.rng = np.random.default_rng(seed)
        self.cases: list[dict] = []

    def add(self, category, description, product, si, inception, admission, package, dx, entry_age=40,
            room="GENERAL", los=None, tier=2, lapse=None, accident=False, peds=(), prior=(), paid=0, items=None):
        from ..reference import package_rates
        pk = package_rates().loc[package]
        los = los if los is not None else (int(pk["typical_los"]) if pk["kind"] != "DayCare" else 0)
        if items is None:
            raw = itemise(package, los, tier, room, self.rng)
            items = [{"category": r["category"], "description": r["description"], "quantity": r["quantity"],
                      "unitPrice": r["unit_price"], "amount": r["amount"]} for r in raw]
        adm = date.fromisoformat(admission)
        case = {
            "caseId": f"G-{len(self.cases) + 1:03d}", "category": category, "description": description,
            "policy": {"productCode": product, "sumInsured": si, "inceptionDate": inception, "lapseDate": lapse,
                       "entryAge": entry_age},
            "pedDeclarations": [{"code": c, "onsetDate": o} for c, o in peds], "paidInPolicyYear": paid,
            "claim": {"admissionDate": admission, "dischargeDate": (adm + timedelta(days=los)).isoformat(),
                      "packageCode": package, "diagnosisCode": dx, "isAccident": accident, "items": items,
                      "priorConditions": [{"code": c, "onsetDate": o} for c, o in prior]},
        }
        r = adjudicate(case)
        case["expected"] = {k: r[k] for k in ["decision", "payableAmount", "ruleConflict", "denialClause", "ruleVersion"]}
        case["expected"]["firedRules"] = r["firedRules"]
        self.cases.append(case)


def build() -> list[dict]:
    b = _Builder()
    rooms = ["GENERAL", "SEMI_PRIVATE", "PRIVATE", "DELUXE"]
    med = [("PKG-MED-PNEU", "233604007"), ("PKG-MED-FEVER", "PRISM-A-FEVER"), ("PKG-MED-DENGUE", "PRISM-A-DENGUE"),
           ("PKG-GSUR-APPX", "74400008"), ("PKG-MED-GEN", "PRISM-A-FEVER")]

    for i in range(15):  # clean approvals on Comprehensive
        pkg, dx = med[i % len(med)]
        b.add("clean-approve", "Comprehensive, no cap, consumables covered", "COMP", [500000, 1000000, 2500000][i % 3],
              "2019-04-01", f"2025-{(i % 12) + 1:02d}-1{i % 9}", pkg, dx, room=rooms[i % 4], tier=(i % 3) + 1)
    for i in range(15):  # basic, room within cap -> only consumables deducted
        pkg, dx = med[i % len(med)]
        b.add("non-payables", "Basic, room within cap, consumables non-payable", "BASIC", 500000, "2018-07-15",
              f"2024-{(i % 9) + 4:02d}-0{(i % 9) + 1}", pkg, dx, room="GENERAL", tier=(i % 3) + 1)
    for i in range(20):  # room above cap -> proportionate deduction
        pkg, dx = med[i % len(med)]
        b.add("room-rent-proportionate", "Room rent above cap: proportionate deduction",
              ["BASIC", "SENIOR"][i % 2], [300000, 500000][i % 2], "2017-02-10", f"2025-{(i % 12) + 1:02d}-2{i % 8}",
              pkg, dx, entry_age=[45, 64][i % 2], room=["PRIVATE", "DELUXE", "SEMI_PRIVATE", "PRIVATE"][i % 4],
              tier=[1, 2, 1, 3][i % 4])
    for i in range(10):  # ICU cap
        pkg, dx = [("PKG-CARD-MI-MED", "22298006"), ("PKG-NEUR-STROKE", "230690007"), ("PKG-MED-DKA", "PRISM-A-DKA"),
                   ("PKG-CARD-HF", "84114007"), ("PKG-NEPH-AKI", "PRISM-A-AKI")][i % 5]
        b.add("icu-cap", "ICU charges above ICU cap", "BASIC", 300000, "2016-05-05", f"2025-{(i % 12) + 1:02d}-15",
              pkg, dx, room=["GENERAL", "SEMI_PRIVATE"][i % 2], tier=[1, 2][i % 2])
    for i in range(12):  # sub-limits
        pkg, dx = [("PKG-OPHT-CAT", "PRISM-A-CAT"), ("PKG-ORTH-TKR", "239873007")][i % 2]
        prod = ["BASIC", "SENIOR"][(i // 2) % 2]
        b.add("sublimit", "Procedure sub-limit", prod, [300000, 500000, 1000000][i % 3], "2016-01-20",
              f"2025-{(i % 12) + 1:02d}-0{(i % 8) + 1}", pkg, dx, entry_age=[66, 70][i % 2] if prod == "SENIOR" else 55,
              room="GENERAL", tier=[1, 1, 2][i % 3])
    for i in range(12):  # co-pay
        pkg, dx = med[i % len(med)]
        prod, age = [("SENIOR", 63), ("BASIC", 61), ("BASIC", 60), ("SENIOR", 70)][i % 4]
        b.add("copay", f"{prod} entry age {age}: co-pay rule", prod, 500000, "2019-09-09",
              f"2025-{(i % 12) + 1:02d}-11", pkg, dx, entry_age=age, room="GENERAL")
    for i in range(10):  # SI balance partially exhausted
        pkg, dx = med[i % len(med)]
        b.add("sum-insured-balance", "Sum insured partly used this policy year", "COMP", 500000, "2019-01-01",
              f"2025-{(i % 12) + 1:02d}-05", pkg, dx, paid=[470000, 480000, 490000, 495000, 499000][i % 5])
    for i in range(5):  # SI fully exhausted
        pkg, dx = med[i % len(med)]
        b.add("sum-insured-exhausted", "Sum insured fully used -> denied (8.1)", "BASIC", 300000, "2019-01-01",
              f"2025-0{i + 2}-05", pkg, dx, paid=[300000, 300000, 310000, 300000, 300000][i])
    for i in range(5):  # before inception
        pkg, dx = med[i % len(med)]
        b.add("ineligible", "Admission before policy inception", "BASIC", 300000, "2025-06-01",
              f"2025-0{i + 1}-10", pkg, dx)
    for i in range(5):  # after lapse
        pkg, dx = med[i % len(med)]
        b.add("ineligible", "Admission after policy lapse", "COMP", 500000, "2019-03-01",
              f"2025-0{i + 3}-10", pkg, dx, lapse="2025-02-28")
    for i in range(6):  # initial waiting deny
        pkg, dx = med[i % len(med)]
        b.add("initial-waiting", "Illness within 30 days of inception", ["BASIC", "COMP", "SENIOR"][i % 3], 500000,
              "2025-03-01", f"2025-03-{[2, 10, 20, 25, 30, 31][i]:02d}", pkg, dx, entry_age=[40, 40, 65][i % 3])
    b.add("initial-waiting", "Boundary: day 30 after inception is outside the waiting period", "BASIC", 500000,
          "2025-03-01", "2025-03-31", "PKG-MED-FEVER", "PRISM-A-FEVER")
    for i in range(4):  # accident within waiting -> covered
        b.add("initial-waiting-accident", "Accident within 30 days: exempt", ["BASIC", "COMP"][i % 2], 500000,
              "2025-03-01", f"2025-03-{5 + 5 * i:02d}", "PKG-ORTH-ORIF", "PRISM-A-FRACT", accident=True)
    for i in range(8):  # specific waiting deny
        pkg, dx = [("PKG-OPHT-CAT", "PRISM-A-CAT"), ("PKG-GSUR-HERNIA", "PRISM-A-HERNIA"),
                   ("PKG-GSUR-CHOLE", "PRISM-A-GALL"), ("PKG-ORTH-TKR", "239873007")][i % 4]
        b.add("specific-waiting", "Listed procedure within 24 months", ["BASIC", "COMP"][i % 2], 500000, "2024-01-15",
              f"2025-{(i % 12) + 1:02d}-20", pkg, dx, entry_age=58)
    for i in range(4):  # specific waiting boundary pass
        pkg, dx = [("PKG-OPHT-CAT", "PRISM-A-CAT"), ("PKG-GSUR-HERNIA", "PRISM-A-HERNIA")][i % 2]
        b.add("specific-waiting", "Listed procedure after 24 months", "COMP", 500000, "2023-01-15",
              ["2025-01-15", "2025-01-16", "2025-06-01", "2025-02-14"][i], pkg, dx, entry_age=58)
    ped_cases = [("PKG-CARD-MI-MED", "22298006", "53741008"), ("PKG-NEUR-STROKE", "230690007", "38341003"),
                 ("PKG-MED-DKA", "PRISM-A-DKA", "44054006"), ("PKG-MED-COPD", "PRISM-A-COPDX", "13645005")]
    for i in range(8):  # declared PED within waiting -> deny
        pkg, dx, ped = ped_cases[i % 4]
        b.add("ped-waiting", "Declared related PED within waiting", ["BASIC", "SENIOR"][i % 2], 500000, "2023-06-01",
              f"2025-{(i % 12) + 1:02d}-10", pkg, dx, entry_age=[50, 66][i % 2], peds=[(ped, "2020-01-01")],
              prior=[(ped, "2020-01-01")])
    for i in range(4):  # version boundary: v2023 (48m) denies, v2024 (36m) allows
        pkg, dx, ped = ped_cases[i % 4]
        b.add("ped-waiting-version", "Declared PED at 38-40 months, before 2024 reform -> 48m waiting applies",
              "BASIC", 300000, "2020-11-01", f"2024-0{1 + i % 3}-15", pkg, dx, peds=[(ped, "2019-01-01")])
        b.add("ped-waiting-version", "Declared PED at 41-43 months, after 2024 reform -> 36m waiting satisfied",
              "BASIC", 300000, "2020-11-01", f"2024-0{4 + i % 3}-15", pkg, dx, peds=[(ped, "2019-01-01")])
    for i in range(6):  # undisclosed within moratorium -> conflict
        pkg, dx, ped = ped_cases[i % 4]
        b.add("non-disclosure-conflict", "Undisclosed related condition before inception, inside moratorium",
              ["BASIC", "COMP"][i % 2], 500000, "2022-05-01", f"2025-{(i % 12) + 1:02d}-12", pkg, dx,
              prior=[(ped, "2019-03-03")])
    for i in range(6):  # undisclosed after moratorium -> protected
        pkg, dx, ped = ped_cases[i % 4]
        b.add("moratorium", "Undisclosed related condition but continuous cover beyond moratorium",
              ["BASIC", "COMP", "SENIOR"][i % 3], 500000, "2018-01-01", f"2025-{(i % 12) + 1:02d}-12", pkg, dx,
              entry_age=[50, 50, 66][i % 3], prior=[(ped, "2015-03-03")])
    for i in range(6):  # exclusions
        pkg, dx, prod = [("PKG-COSM-RHINO", "PRISM-A-COSM", "COMP"), ("PKG-COSM-RHINO", "PRISM-A-COSM", "BASIC"),
                         ("PKG-OBG-DEL", "PRISM-A-DELIV", "BASIC")][i % 3]
        b.add("exclusion", "Permanent exclusion", prod, 500000, "2019-01-01", f"2025-{(i % 12) + 1:02d}-03", pkg, dx)
    for i in range(4):  # maternity covered with sub-limit on COMP
        b.add("sublimit", "Comprehensive maternity sub-limit", "COMP", [500000, 1000000][i % 2], "2019-01-01",
              f"2025-{(i % 12) + 1:02d}-07", "PKG-OBG-DEL", "PRISM-A-DELIV", room=["PRIVATE", "DELUXE"][i % 2],
              tier=1, los=[2, 3, 4, 5][i])
    for i in range(6):  # combined: room cap + sublimit + copay + SI on Senior
        b.add("combined", "Senior: proportionate deduction, sub-limit, co-pay and balance together", "SENIOR",
              300000, "2016-03-03", f"2025-{(i % 12) + 1:02d}-18", ["PKG-OPHT-CAT", "PKG-ORTH-TKR", "PKG-MED-PNEU"][i % 3],
              ["PRISM-A-CAT", "239873007", "233604007"][i % 3], entry_age=68, room=["PRIVATE", "DELUXE"][i % 2],
              tier=1, paid=[0, 200000, 280000][i % 3])
    return b.cases


def write() -> list[dict]:
    hand = []
    for c in HAND_CASES:
        r = adjudicate(c)
        c = {**c, "handComputed": True}
        c["expected"] = {**c["expected"], "firedRules": r["firedRules"]}
        hand.append(c)
    cases = hand + build()
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps({"note": "Golden claim set. HAND cases computed by hand (see 'working'); others by "
                                       "the independent Python oracle (prism_ml.adjudication.oracle).",
                               "count": len(cases), "cases": cases}, indent=1))
    fired = {r for c in cases for r in c["expected"]["firedRules"]}
    decisions = {c["expected"]["decision"] for c in cases}
    print(f"  golden set: {len(cases)} cases -> {OUT}")
    print(f"  rules exercised: {sorted(fired)}; decisions: {sorted(decisions)}")
    return cases


if __name__ == "__main__":
    write()
