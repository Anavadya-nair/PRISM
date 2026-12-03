"""Read Synthea-format CSVs and re-price every encounter into rupees.

Works on the output of `prism_ml.synth.generate` or on a real Synthea `output/csv` folder.
Synthea's USD costs and payer columns are ignored; only clinical facts are kept.

Re-pricing rules (all amounts from data/reference, multiplied by the city-tier factor):
  * inpatient / day-care: package base rate + (length of stay x general-ward room rate)
    + implant cost. The package is found from the encounter's procedure code, else its reason code,
    else the default "general medical admission" package.
  * other encounter classes: flat rate per class + the cost of lab tests done in that encounter.
  * medications: dispenses x monthly cost of that medication code.
"""

from __future__ import annotations

import hashlib
from pathlib import Path

import numpy as np
import pandas as pd

from ..config import PROCESSED_DIR, SYNTHEA_DIR
from ..reference import (CHRONIC, CITIES, ENCOUNTER_BASE_INR, LAB_COST_INR, TIER_MULTIPLIER, package_rates,
                         room_rates)

CHRONIC_CODES = {c.code for c in CHRONIC.values()}
MED_MONTHLY_INR = {c.med_code: c.med_monthly_inr for c in CHRONIC.values() if c.med_code}
TIER_OF_CITY = {city: t for t, cities in CITIES.items() for city in cities}


def _tier_for_city(city: str) -> int:
    if city in TIER_OF_CITY:
        return TIER_OF_CITY[city]
    # Real Synthea output has US cities: assign a stable pseudo-tier from a hash.
    return int(hashlib.md5(str(city).encode()).hexdigest(), 16) % 3 + 1


def _date(s: pd.Series) -> pd.Series:
    return pd.to_datetime(s.astype(str).str.slice(0, 10), errors="coerce")


def package_for(proc_code: str | None, reason_code: str | None) -> str:
    pk = package_rates()
    if proc_code:
        hit = pk.index[pk["procedure_code"] == proc_code]
        if len(hit):
            return str(hit[0])
    if reason_code:
        medical = pk[(pk["procedure_code"] == "")]
        for code, row in medical.iterrows():
            if reason_code in str(row["allowed_diagnoses"]).split(";"):
                return str(code)
        for code, row in pk.iterrows():
            if reason_code in str(row["allowed_diagnoses"]).split(";"):
                return str(code)
    return "PKG-MED-GEN"


def ingest(src: Path = SYNTHEA_DIR, out: Path = PROCESSED_DIR) -> dict[str, pd.DataFrame]:
    print(f"Ingesting Synthea-format CSVs from {src}")
    pk = package_rates()
    rooms = room_rates()

    pat = pd.read_csv(src / "patients.csv", dtype=str)
    members = pd.DataFrame({
        "member_id": pat["Id"],
        "first_name": pat.get("FIRST", ""),
        "last_name": pat.get("LAST", ""),
        "gender": pat["GENDER"],
        "birth_date": _date(pat["BIRTHDATE"]).dt.date,
        "city": pat["CITY"],
        "state": pat.get("STATE", ""),
    })
    members["tier"] = members["city"].map(_tier_for_city).astype(int)

    org = pd.read_csv(src / "organizations.csv", dtype=str)
    providers = pd.DataFrame({
        "provider_id": org["Id"], "name": org["NAME"], "city": org["CITY"], "state": org.get("STATE", ""),
    })
    providers["tier"] = (org["TIER"].astype(int) if "TIER" in org else providers["city"].map(_tier_for_city))
    providers["specialty"] = org["SPECIALTY"] if "SPECIALTY" in org else "General"
    providers["network"] = (org["NETWORK"].str.lower() == "true") if "NETWORK" in org else True

    enc = pd.read_csv(src / "encounters.csv", dtype=str)
    proc = pd.read_csv(src / "procedures.csv", dtype=str)
    obs = pd.read_csv(src / "observations.csv", dtype=str)
    cond = pd.read_csv(src / "conditions.csv", dtype=str)
    meds = pd.read_csv(src / "medications.csv", dtype=str)

    encounters = pd.DataFrame({
        "encounter_id": enc["Id"], "member_id": enc["PATIENT"], "provider_id": enc["ORGANIZATION"],
        "start": _date(enc["START"]), "stop": _date(enc["STOP"]),
        "encounter_class": enc["ENCOUNTERCLASS"].str.lower(),
        "reason_code": enc["REASONCODE"].fillna(""), "reason_description": enc["REASONDESCRIPTION"].fillna(""),
    })
    encounters = encounters.merge(members[["member_id", "tier"]], on="member_id", how="left")
    encounters["tier"] = encounters["tier"].fillna(2).astype(int)
    mult = encounters["tier"].map(TIER_MULTIPLIER)

    first_proc = proc.groupby("ENCOUNTER")["CODE"].first()
    encounters["procedure_code"] = encounters["encounter_id"].map(first_proc).fillna("")
    inpatient = encounters["encounter_class"] == "inpatient"
    encounters["package_code"] = ""
    encounters.loc[inpatient, "package_code"] = [
        package_for(p, r) for p, r in zip(encounters.loc[inpatient, "procedure_code"],
                                          encounters.loc[inpatient, "reason_code"])]
    encounters["los_days"] = (encounters["stop"] - encounters["start"]).dt.days.clip(lower=0)

    obs_df = pd.DataFrame({
        "member_id": obs["PATIENT"], "encounter_id": obs["ENCOUNTER"], "date": _date(obs["DATE"]),
        "code": obs["CODE"], "value": pd.to_numeric(obs["VALUE"], errors="coerce"),
    }).dropna(subset=["value"])
    lab_cost = obs_df["code"].map(LAB_COST_INR).fillna(0)
    lab_by_enc = lab_cost.groupby(obs_df["encounter_id"]).sum()

    # price
    cost = np.zeros(len(encounters))
    ip = inpatient.to_numpy()
    pkg_rows = pk.reindex(encounters.loc[inpatient, "package_code"])
    general_rate = rooms["GENERAL"]
    ip_days = encounters.loc[inpatient, "los_days"].clip(lower=1).to_numpy()
    cost[ip] = (pkg_rows["base_rate_inr"].to_numpy() + ip_days * general_rate) * mult[inpatient].to_numpy() \
        + pkg_rows["implant_inr"].to_numpy()
    op = ~ip
    cost[op] = encounters.loc[op, "encounter_class"].map(ENCOUNTER_BASE_INR).fillna(800).to_numpy() * mult[op].to_numpy()
    cost += encounters["encounter_id"].map(lab_by_enc).fillna(0).to_numpy()
    encounters["cost_inr"] = np.round(cost, 2)

    conditions = pd.DataFrame({
        "member_id": cond["PATIENT"], "encounter_id": cond["ENCOUNTER"].fillna(""), "code": cond["CODE"],
        "description": cond["DESCRIPTION"], "start": _date(cond["START"]), "stop": _date(cond["STOP"]),
    })
    conditions["chronic"] = conditions["code"].isin(CHRONIC_CODES) & conditions["stop"].isna()

    medications = pd.DataFrame({
        "member_id": meds["PATIENT"], "code": meds["CODE"], "description": meds["DESCRIPTION"],
        "start": _date(meds["START"]), "stop": _date(meds["STOP"]),
        "dispenses": pd.to_numeric(meds["DISPENSES"], errors="coerce").fillna(0).astype(int),
        "reason_code": meds["REASONCODE"].fillna(""),
    })
    monthly = medications["code"].map(MED_MONTHLY_INR)
    fallback = pd.to_numeric(meds["BASE_COST"], errors="coerce").fillna(0) * 83.0
    medications["cost_inr"] = np.round(medications["dispenses"] * monthly.fillna(fallback), 2)

    procedures = pd.DataFrame({
        "member_id": proc["PATIENT"], "encounter_id": proc["ENCOUNTER"], "date": _date(proc["START"]),
        "code": proc["CODE"], "description": proc["DESCRIPTION"],
    })

    tables = {"members": members, "providers": providers, "encounters": encounters.drop(columns=["tier"]),
              "conditions": conditions, "observations": obs_df, "medications": medications,
              "procedures": procedures}
    out.mkdir(parents=True, exist_ok=True)
    for name, df in tables.items():
        df.to_csv(out / f"{name}.csv", index=False)
        print(f"  {name}: {len(df)} rows")
    return tables


def load_processed(src: Path = PROCESSED_DIR) -> dict[str, pd.DataFrame]:
    parse = {"members": ["birth_date"], "encounters": ["start", "stop"], "conditions": ["start", "stop"],
             "observations": ["date"], "medications": ["start", "stop"], "procedures": ["date"]}
    out = {}
    for name in ["members", "providers", "encounters", "conditions", "observations", "medications", "procedures"]:
        df = pd.read_csv(src / f"{name}.csv", dtype={"code": str, "reason_code": str, "procedure_code": str,
                                                    "package_code": str, "encounter_id": str})
        for c in parse.get(name, []):
            df[c] = pd.to_datetime(df[c], errors="coerce")
        for c in ["reason_code", "procedure_code", "package_code", "encounter_id"]:
            if c in df:
                df[c] = df[c].fillna("")
        out[name] = df
    return out


if __name__ == "__main__":
    ingest()
