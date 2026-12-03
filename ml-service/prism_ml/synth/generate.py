"""Synthea-format synthetic population generator.

Why this exists: Synthea (https://github.com/synthetichealth/synthea) needs Java 11+, and it models US
payers and USD costs. This generator writes the *same CSV files and columns* Synthea writes
(patients, organizations, conditions, encounters, observations, medications, procedures), so every
downstream step reads Synthea format. To use real Synthea instead, run Synthea with CSV export and set
PRISM_SYNTHEA_DIR to its output/csv folder; `prism_ml.data.ingest` reads either.

The generator encodes a few deliberate, documented dynamics so that the risk model has signal to learn:
  * chronic conditions accumulate with age (logistic prevalence curves, frailty-adjusted);
  * a latent frailty term drifts as a random walk, so last year predicts next year but imperfectly;
  * adherence drives monitoring frequency AND disease control, so overdue monitoring correlates with
    later admissions (the care-gap hypothesis), without being a deterministic cause;
  * admission rates rise exponentially with a latent severity score; elective and accidental
    admissions add severity-independent noise.
Costs here are placeholder USD-like numbers, exactly as Synthea would give; re-pricing to rupees is done in
`prism_ml.data.ingest` from the Indian package-rate table.
"""

from __future__ import annotations

import argparse
import math
import random
import time
import uuid
from datetime import date, datetime, timedelta
from pathlib import Path

import numpy as np
import pandas as pd

from ..config import DATA_CUT, HISTORY_START, RANDOM_SEED, SYNTHEA_DIR
from ..reference import (ACUTE, CHRONIC, CITIES, FIRST_NAMES_F, FIRST_NAMES_M, HOSPITAL_PREFIX,
                         HOSPITAL_SUFFIX, LAST_NAMES, LOINC, STATE_OF, package_rates)

USD_PER_INR = 1 / 83.0

# (cap, midpoint age, scale) for logistic prevalence curves.
PREVALENCE = {
    "T2D": (0.30, 55, 8), "HTN": (0.45, 55, 9), "HLD": (0.30, 52, 9), "CAD": (0.12, 63, 7),
    "CKD": (0.08, 65, 7), "COPD": (0.08, 62, 8), "ASTHMA": (0.05, 20, 30), "OBESITY": (0.20, 35, 10),
    "OA_KNEE": (0.25, 62, 7), "HF": (0.05, 70, 6), "CANCER": (0.03, 62, 8),
}

SPECIALTY_OF_SUFFIX = {
    "Multispeciality Hospital": "Multispeciality", "Hospital": "General", "Medical Centre": "General",
    "Heart Institute": "Cardiology", "Eye Hospital": "Ophthalmology", "Ortho & Trauma Centre": "Orthopaedics",
    "Nursing Home": "General",
}

PACKAGE_SPECIALTY_PREF = {
    "Cardiology": ["Cardiology", "Multispeciality"],
    "Ophthalmology": ["Ophthalmology", "Multispeciality"],
    "Orthopaedics": ["Orthopaedics", "Multispeciality"],
}


def _sigmoid(x: float) -> float:
    return 1.0 / (1.0 + math.exp(-x))


def _prev(key: str, age: float) -> float:
    cap, mid, scale = PREVALENCE[key]
    return cap * _sigmoid((age - mid) / scale)


class _Ids:
    def __init__(self, seed: int):
        self._r = random.Random(seed)

    def new(self) -> str:
        return str(uuid.UUID(int=self._r.getrandbits(128), version=4))


def _rand_date(rng: np.random.Generator, start: date, end: date) -> date:
    span = (end - start).days
    return start + timedelta(days=int(rng.integers(0, max(span, 1))))


def _iso(d: date, hour: int = 9) -> str:
    return datetime(d.year, d.month, d.day, hour, 0, 0).strftime("%Y-%m-%dT%H:%M:%SZ")


def make_organizations(rng: np.random.Generator, ids: _Ids) -> pd.DataFrame:
    rows = []
    used = set()
    for tier, cities in CITIES.items():
        for city in cities:
            n = int(rng.integers(5, 9)) if tier == 1 else int(rng.integers(3, 6))
            suffixes = ["Multispeciality Hospital", "Hospital"] + list(
                rng.choice(HOSPITAL_SUFFIX, size=max(n - 2, 1), replace=True))
            for suffix in suffixes[:n]:
                for _ in range(20):
                    name = f"{rng.choice(HOSPITAL_PREFIX)} {suffix}, {city}"
                    if name not in used:
                        break
                used.add(name)
                rows.append({
                    "Id": ids.new(), "NAME": name, "ADDRESS": "", "CITY": city, "STATE": STATE_OF[city],
                    "ZIP": "", "LAT": "", "LON": "", "PHONE": "", "REVENUE": 0, "UTILIZATION": 0,
                    # Extra (non-Synthea) columns. Ingest falls back to defaults when they are absent.
                    "TIER": tier, "SPECIALTY": SPECIALTY_OF_SUFFIX[suffix],
                    "NETWORK": bool(rng.random() < 0.8),
                })
    return pd.DataFrame(rows)


class Generator:
    def __init__(self, n_patients: int, seed: int):
        self.n = n_patients
        self.rng = np.random.default_rng(seed)
        self.ids = _Ids(seed)
        self.pk = package_rates()
        self.orgs = make_organizations(self.rng, self.ids)
        self.orgs_by_city = {c: g for c, g in self.orgs.groupby("CITY")}
        self.patients: list[dict] = []
        self.conditions: list[tuple] = []
        self.encounters: list[tuple] = []
        self.observations: list[tuple] = []
        self.medications: list[tuple] = []
        self.procedures: list[tuple] = []

    # ---------- helpers ----------
    def _org_for(self, city: str, package: str | None = None) -> str:
        g = self.orgs_by_city[city]
        if package is not None:
            spec = self.pk.loc[package, "specialty"]
            prefs = PACKAGE_SPECIALTY_PREF.get(spec)
            if prefs:
                sub = g[g["SPECIALTY"].isin(prefs)]
                if len(sub):
                    g = sub
            else:
                sub = g[g["SPECIALTY"].isin(["Multispeciality", "General"])]
                if len(sub):
                    g = sub
        return str(g["Id"].iloc[int(self.rng.integers(0, len(g)))])

    def _obs(self, d: date, pid: str, enc: str, key: str, value: float):
        code, desc, units = LOINC[key]
        self.observations.append((_iso(d, 10), pid, enc, "vital-signs" if key in ("SBP", "DBP", "BMI") else "laboratory",
                                  code, desc, round(float(value), 1), units, "numeric"))

    def _encounter(self, pid: str, org: str, start: date, stop: date, cls: str, code: str, desc: str,
                   reason_code: str = "", reason_desc: str = "", cost_usd: float = 0.0) -> str:
        eid = self.ids.new()
        self.encounters.append((eid, _iso(start, 9), _iso(stop, 17), pid, org, "", "", cls, code, desc,
                                round(cost_usd, 2), round(cost_usd, 2), 0.0, reason_code, reason_desc))
        return eid

    # ---------- patient ----------
    def simulate_patient(self, idx: int):
        rng = self.rng
        pid = self.ids.new()
        band = rng.choice(5, p=[0.15, 0.30, 0.25, 0.20, 0.10])
        lo, hi = [(1, 17), (18, 35), (36, 50), (51, 65), (66, 85)][band]
        age0 = float(rng.uniform(lo, hi + 1))
        birth = HISTORY_START - timedelta(days=int(age0 * 365.25))
        female = bool(rng.random() < 0.5)
        tier = int(rng.choice([1, 2, 3], p=[0.40, 0.35, 0.25]))
        city = str(rng.choice(CITIES[tier]))
        frailty = float(rng.normal(0, 1))
        adherence = float(rng.beta(4, 2))
        mult = math.exp(0.35 * frailty)

        first = str(rng.choice(FIRST_NAMES_F if female else FIRST_NAMES_M))
        last = str(rng.choice(LAST_NAMES))
        self.patients.append({
            "Id": pid, "BIRTHDATE": birth.isoformat(), "DEATHDATE": "", "SSN": "", "DRIVERS": "",
            "PASSPORT": "", "PREFIX": "", "FIRST": first, "LAST": last, "SUFFIX": "", "MAIDEN": "",
            "MARITAL": "", "RACE": "", "ETHNICITY": "", "GENDER": "F" if female else "M",
            "BIRTHPLACE": city, "ADDRESS": "", "CITY": city, "STATE": STATE_OF[city], "COUNTY": "",
            "ZIP": "", "LAT": "", "LON": "", "HEALTHCARE_EXPENSES": 0, "HEALTHCARE_COVERAGE": 0,
        })

        def comorb_mult(key: str, active: dict) -> float:
            m = mult
            if key == "CAD":
                m *= 1 + 1.0 * ("HTN" in active) + 0.8 * ("T2D" in active) + 0.5 * ("HLD" in active)
            if key == "CKD":
                m *= 1 + 1.2 * ("T2D" in active) + 0.6 * ("HTN" in active)
            if key == "HF":
                m *= 1 + 2.0 * ("CAD" in active) + 0.5 * ("HTN" in active)
            if key == "OA_KNEE" and female:
                m *= 1.4
            if key == "T2D":
                m *= 1 + 0.8 * ("OBESITY" in active)
            return m

        active: dict[str, date] = {}
        for key in PREVALENCE:
            if age0 < 18 and key not in ("ASTHMA", "OBESITY"):
                continue
            p = min(_prev(key, age0) * comorb_mult(key, active), 0.95)
            if rng.random() < p:
                years_back = float(rng.uniform(0.5, max(1.0, min(15.0, age0 - 17))))
                active[key] = HISTORY_START - timedelta(days=int(years_back * 365.25))

        for key, onset in active.items():
            c = CHRONIC[key]
            self.conditions.append((onset.isoformat(), "", pid, "", c.code, c.description))

        fy = frailty
        a_y = adherence
        for year in range(HISTORY_START.year, DATA_CUT.year + 1):
            ys = date(year, 1, 1)
            ye = min(date(year, 12, 31), DATA_CUT)
            frac = ((ye - ys).days + 1) / 365.0
            age = age0 + (year - HISTORY_START.year)
            fy = fy + float(rng.normal(0, 0.25)) + 0.02 * max(age - 50, 0) / 10
            a_y = float(np.clip(a_y + rng.normal(0, 0.08), 0.02, 0.99))

            # incident chronic conditions
            for key in PREVALENCE:
                if key in active or (age < 18 and key not in ("ASTHMA", "OBESITY")):
                    continue
                p_now, p_next = _prev(key, age), _prev(key, age + 1)
                inc = max(p_next - p_now, 0.0) / max(1 - p_now, 0.05) * comorb_mult(key, active) + 0.0005
                if rng.random() < inc * frac:
                    onset = _rand_date(rng, ys, ye)
                    active[key] = onset
                    c = CHRONIC[key]
                    self.conditions.append((onset.isoformat(), "", pid, "", c.code, c.description))

            cur = {k: v for k, v in active.items() if v <= ye}
            hb = 6.3 + 2.8 * (1 - a_y) + 0.4 * max(fy, 0) + float(rng.normal(0, 0.4))
            sbp_mean = (128 + 25 * (1 - a_y) if "HTN" in cur else 112 + 0.35 * max(age - 30, 0)) + float(rng.normal(0, 6))
            sev = sum(CHRONIC[k].weight for k in cur) + 0.035 * max(age - 45, 0) + 0.45 * fy
            if "T2D" in cur and hb > 7.5:
                sev += 0.5 * (hb - 7.5)
            if "HTN" in cur and sbp_mean > 140:
                sev += 0.03 * (sbp_mean - 140)

            n_med = sum(1 for k in cur if CHRONIC[k].med_code)

            # --- outpatient / wellness / emergency ---
            n_amb = int(rng.poisson((0.6 + 1.6 * n_med * (0.4 + 0.6 * a_y)) * frac))
            n_hba1c = int(rng.binomial(3, a_y)) if "T2D" in cur else 0
            n_amb = max(n_amb, n_hba1c)
            amb_dates = sorted(_rand_date(rng, ys, ye) for _ in range(n_amb))
            for j, d in enumerate(amb_dates):
                reason = ""
                if cur:
                    k = list(cur)[int(rng.integers(0, len(cur)))]
                    reason = CHRONIC[k].code
                eid = self._encounter(pid, self._org_for(city), d, d, "ambulatory", "185345009",
                                      "Encounter for symptom", reason, "", 600 * USD_PER_INR)
                if rng.random() < 0.9:
                    sbp = sbp_mean + rng.normal(0, 8)
                    self._obs(d, pid, eid, "SBP", sbp)
                    self._obs(d, pid, eid, "DBP", sbp * 0.62 + rng.normal(0, 4))
                if j < n_hba1c:
                    self._obs(d, pid, eid, "HBA1C", max(4.8, hb + rng.normal(0, 0.3)))
            if ("T2D" in cur or "CKD" in cur) and rng.random() < a_y:
                d = _rand_date(rng, ys, ye)
                eid = self._encounter(pid, self._org_for(city), d, d, "outpatient", "702927004",
                                      "Laboratory test encounter", "", "", 900 * USD_PER_INR)
                egfr = 95 - 0.6 * max(age - 40, 0) - (35 if "CKD" in cur else 0) + rng.normal(0, 8)
                self._obs(d, pid, eid, "EGFR", max(8, egfr))

            if rng.random() < min((0.15 + 0.45 * a_y + 0.2 * (age > 45)) * frac, 0.98):
                d = _rand_date(rng, ys, ye)
                eid = self._encounter(pid, self._org_for(city), d, d, "wellness", "162673000",
                                      "General examination of patient", "", "", 1500 * USD_PER_INR)
                bmi = (31 if "OBESITY" in cur else 24) + rng.normal(0, 2.5)
                self._obs(d, pid, eid, "BMI", bmi)
                sbp = sbp_mean + rng.normal(0, 8)
                self._obs(d, pid, eid, "SBP", sbp)
                self._obs(d, pid, eid, "DBP", sbp * 0.62 + rng.normal(0, 4))

            for _ in range(int(rng.poisson((0.04 + 0.06 * math.exp(0.45 * min(sev, 4))) * frac))):
                d = _rand_date(rng, ys, ye)
                self._encounter(pid, self._org_for(city), d, d, "emergency", "50849002",
                                "Emergency room admission", "", "", 6000 * USD_PER_INR)
            for _ in range(int(rng.poisson(0.1 * frac))):
                d = _rand_date(rng, ys, ye)
                self._encounter(pid, self._org_for(city), d, d, "urgentcare", "702927004",
                                "Urgent care clinic", "", "", 2000 * USD_PER_INR)

            # --- inpatient admissions ---
            admits: list[str] = []
            lam = (0.012 + 0.02 * math.exp(0.6 * min(sev, 4.5))) * frac
            weights = {
                "MI": 3 * ("CAD" in cur) + ("HTN" in cur) + ("T2D" in cur),
                "HF_EXAC": 4 * ("HF" in cur),
                "STROKE": 2 * ("HTN" in cur) + ("T2D" in cur),
                "COPD_EXAC": 4 * ("COPD" in cur),
                "ASTHMA_EXAC": 3 * ("ASTHMA" in cur),
                "DKA": ("T2D" in cur) * (1 + 2 * (hb > 9)),
                "AKI": 3 * ("CKD" in cur),
                "PNEUMONIA": 1 + ("COPD" in cur) + (age > 65),
                "FEVER": 1,
            }
            keys = [k for k, w in weights.items() if w > 0]
            w = np.array([weights[k] for k in keys], dtype=float)
            for _ in range(int(rng.poisson(lam))):
                admits.append(str(rng.choice(keys, p=w / w.sum())))
            elective = {
                "CATARACT": 0.015 if age > 55 else 0.0,
                "TKR": 0.03 if "OA_KNEE" in cur and age > 50 else 0.0,
                "HERNIA": 0.004 if not female and age > 25 else 0.0,
                "GALLSTONES": 0.004 if female and age > 25 else 0.0,
                "APPENDICITIS": 0.003 if age < 40 else 0.001,
                "FRACTURE": 0.004 + (0.010 if age > 70 else 0.0),
                "DELIVERY": 0.06 if female and 22 <= age <= 36 else 0.0,
                "DENGUE": 0.006,
            }
            for k, p in elective.items():
                if p > 0 and rng.random() < p * frac:
                    admits.append(k)
            if "CANCER" in cur and (ye - cur["CANCER"]).days < 730:
                admits += ["CHEMO"] * int(rng.poisson(4 * frac))

            for k in admits:
                if k == "MI" and rng.random() < 0.4:
                    k = "MI_MED"
                acute = ACUTE[k]
                pkg = acute.package
                los = int(self.pk.loc[pkg, "typical_los"])
                if self.pk.loc[pkg, "kind"] != "DayCare":
                    los = max(1, los + int(rng.integers(-1, 3)) + int(rng.poisson(0.8 if sev > 2 else 0.2)))
                start = _rand_date(rng, ys, ye - timedelta(days=min(los, 20)))
                stop = start + timedelta(days=los if self.pk.loc[pkg, "kind"] != "DayCare" else 0)
                base_usd = float(self.pk.loc[pkg, "base_rate_inr"]) * USD_PER_INR
                eid = self._encounter(pid, self._org_for(city, pkg), start, stop, "inpatient", "32485007",
                                      "Hospital admission", acute.code, acute.description, base_usd)
                self.conditions.append((start.isoformat(), stop.isoformat(), pid, eid, acute.code, acute.description))
                proc = self.pk.loc[pkg, "procedure_code"]
                if proc:
                    self.procedures.append((_iso(start, 11), _iso(start, 13), pid, eid, "PRISM", proc,
                                            self.pk.loc[pkg, "description"], round(base_usd * 0.4, 2),
                                            acute.code, acute.description))
                sbp = sbp_mean + rng.normal(5, 10)
                self._obs(start, pid, eid, "SBP", sbp)
                self._obs(start, pid, eid, "DBP", sbp * 0.62 + rng.normal(0, 4))
                if "T2D" in cur:
                    self._obs(start, pid, eid, "HBA1C", max(4.8, hb + rng.normal(0.3, 0.4)))

            # --- medications: one annual dispensing summary row per chronic medication ---
            for key, onset in cur.items():
                c = CHRONIC[key]
                if not c.med_code:
                    continue
                start = max(onset, ys)
                months = max(((ye - start).days + 1) / 30.4, 0)
                disp = int(round(months * (0.5 + 0.5 * a_y)))
                if disp <= 0:
                    continue
                self.medications.append((start.isoformat(), ye.isoformat(), pid, "", "", c.med_code,
                                         c.med_description, round(c.med_monthly_inr * USD_PER_INR, 2), 0.0,
                                         disp, round(disp * c.med_monthly_inr * USD_PER_INR, 2), c.code,
                                         c.description))

    def run(self) -> None:
        t = time.time()
        for i in range(self.n):
            self.simulate_patient(i)
            if (i + 1) % 5000 == 0:
                print(f"  generated {i + 1}/{self.n} patients ({time.time() - t:.0f}s)")

    def write(self, out_dir: Path) -> None:
        out_dir.mkdir(parents=True, exist_ok=True)
        pd.DataFrame(self.patients).to_csv(out_dir / "patients.csv", index=False)
        self.orgs.to_csv(out_dir / "organizations.csv", index=False)
        pd.DataFrame(self.conditions, columns=["START", "STOP", "PATIENT", "ENCOUNTER", "CODE", "DESCRIPTION"]
                     ).to_csv(out_dir / "conditions.csv", index=False)
        pd.DataFrame(self.encounters, columns=[
            "Id", "START", "STOP", "PATIENT", "ORGANIZATION", "PROVIDER", "PAYER", "ENCOUNTERCLASS", "CODE",
            "DESCRIPTION", "BASE_ENCOUNTER_COST", "TOTAL_CLAIM_COST", "PAYER_COVERAGE", "REASONCODE",
            "REASONDESCRIPTION"]).to_csv(out_dir / "encounters.csv", index=False)
        pd.DataFrame(self.observations, columns=[
            "DATE", "PATIENT", "ENCOUNTER", "CATEGORY", "CODE", "DESCRIPTION", "VALUE", "UNITS", "TYPE"]
        ).to_csv(out_dir / "observations.csv", index=False)
        pd.DataFrame(self.medications, columns=[
            "START", "STOP", "PATIENT", "PAYER", "ENCOUNTER", "CODE", "DESCRIPTION", "BASE_COST",
            "PAYER_COVERAGE", "DISPENSES", "TOTALCOST", "REASONCODE", "REASONDESCRIPTION"]
        ).to_csv(out_dir / "medications.csv", index=False)
        pd.DataFrame(self.procedures, columns=[
            "START", "STOP", "PATIENT", "ENCOUNTER", "SYSTEM", "CODE", "DESCRIPTION", "BASE_COST",
            "REASONCODE", "REASONDESCRIPTION"]).to_csv(out_dir / "procedures.csv", index=False)


def generate(n_patients: int = 20000, seed: int = RANDOM_SEED, out_dir: Path = SYNTHEA_DIR) -> Path:
    print(f"Generating {n_patients} Synthea-format patients into {out_dir}")
    g = Generator(n_patients, seed)
    g.run()
    g.write(out_dir)
    print(f"  encounters={len(g.encounters)} observations={len(g.observations)} conditions={len(g.conditions)}")
    return out_dir


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--n", type=int, default=20000)
    ap.add_argument("--seed", type=int, default=RANDOM_SEED)
    ap.add_argument("--out", type=Path, default=SYNTHEA_DIR)
    args = ap.parse_args()
    generate(args.n, args.seed, args.out)
