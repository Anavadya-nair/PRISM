"""Risk-model features and labels.

Leakage rules enforced here:
  * features use only events dated in [index - 365 days, index);
  * chronic-condition flags use onset dates strictly before the index date;
  * labels use only events dated in [index, index + 365 days).
The same `build_features` function is used for training and by the live scoring API.
"""

from __future__ import annotations

from datetime import date, timedelta

import numpy as np
import pandas as pd

from ..reference import CHRONIC, LOINC

WINDOW = 365
ENC_CLASSES = ["ambulatory", "wellness", "outpatient", "emergency", "urgentcare", "inpatient"]
CHRONIC_FLAGS = {f"has_{k.lower()}": c.code for k, c in CHRONIC.items()}

FEATURES: list[str] = (
    ["age", "sex_male", "n_chronic"]
    + list(CHRONIC_FLAGS)
    + [f"enc_{c}" for c in ENC_CLASSES]
    + ["inpatient_days", "cost_12m", "med_count", "hba1c_latest", "sbp_latest", "egfr_latest",
       "months_since_hba1c", "months_since_bp", "n_hba1c_tests_12m"]
)

FEATURE_LABELS = {
    "age": "Age", "sex_male": "Sex (male)", "n_chronic": "Number of chronic conditions",
    "enc_ambulatory": "Outpatient visits (12m)", "enc_wellness": "Wellness check-ups (12m)",
    "enc_outpatient": "Lab / outpatient encounters (12m)", "enc_emergency": "Emergency visits (12m)",
    "enc_urgentcare": "Urgent-care visits (12m)", "enc_inpatient": "Hospital admissions (12m)",
    "inpatient_days": "Days in hospital (12m)", "cost_12m": "Healthcare cost, past 12 months (INR)",
    "med_count": "Distinct chronic medications", "hba1c_latest": "Latest HbA1c (%)",
    "sbp_latest": "Latest systolic BP (mmHg)", "egfr_latest": "Latest eGFR",
    "months_since_hba1c": "Months since last HbA1c test", "months_since_bp": "Months since last BP reading",
    "n_hba1c_tests_12m": "HbA1c tests in past 12 months",
}
FEATURE_LABELS.update({f: f"Has {CHRONIC[f[4:].upper()].description}" for f in CHRONIC_FLAGS})


def _window_cost(encounters: pd.DataFrame, medications: pd.DataFrame, lo: pd.Timestamp, hi: pd.Timestamp
                 ) -> pd.Series:
    e = encounters[(encounters["start"] >= lo) & (encounters["start"] < hi)]
    enc_cost = e.groupby("member_id")["cost_inr"].sum()
    m = medications[(medications["start"] < hi) & (medications["stop"] >= lo)]
    if len(m):
        row_days = ((m["stop"] - m["start"]).dt.days + 1).clip(lower=1)
        ov_start = m["start"].where(m["start"] > lo, lo)
        ov_stop = m["stop"].where(m["stop"] < hi - pd.Timedelta(days=1), hi - pd.Timedelta(days=1))
        ov = ((ov_stop - ov_start).dt.days + 1).clip(lower=0)
        med_cost = (m["cost_inr"] * ov / row_days).groupby(m["member_id"]).sum()
    else:
        med_cost = pd.Series(dtype=float)
    return enc_cost.add(med_cost, fill_value=0.0)


def build_features(members: pd.DataFrame, encounters: pd.DataFrame, conditions: pd.DataFrame,
                   observations: pd.DataFrame, medications: pd.DataFrame, index_date: date) -> pd.DataFrame:
    """One row per member, columns = FEATURES, index = member_id."""
    idx = pd.Timestamp(index_date)
    lo = idx - pd.Timedelta(days=WINDOW)
    mem = members.set_index("member_id")
    out = pd.DataFrame(index=mem.index)
    birth = pd.to_datetime(mem["birth_date"])
    out["age"] = ((idx - birth).dt.days / 365.25).round(1)
    out["sex_male"] = (mem["gender"] == "M").astype(int)

    chronic = conditions[(conditions["chronic"]) & (conditions["start"] < idx)]
    for flag, code in CHRONIC_FLAGS.items():
        out[flag] = out.index.isin(chronic.loc[chronic["code"] == code, "member_id"]).astype(int)
    out["n_chronic"] = out[list(CHRONIC_FLAGS)].sum(axis=1)

    e = encounters[(encounters["start"] >= lo) & (encounters["start"] < idx)]
    counts = e.groupby(["member_id", "encounter_class"]).size().unstack(fill_value=0)
    for c in ENC_CLASSES:
        out[f"enc_{c}"] = counts[c].reindex(out.index).fillna(0).astype(int) if c in counts else 0
    ip = e[e["encounter_class"] == "inpatient"]
    out["inpatient_days"] = ip.groupby("member_id")["los_days"].sum().reindex(out.index).fillna(0)
    out["cost_12m"] = _window_cost(encounters, medications, lo, idx).reindex(out.index).fillna(0).round(2)

    m = medications[(medications["start"] < idx) & (medications["stop"] >= lo)]
    out["med_count"] = m.groupby("member_id")["code"].nunique().reindex(out.index).fillna(0).astype(int)

    o = observations[(observations["date"] < idx)]
    o_win = o[o["date"] >= lo]
    for name, key in [("hba1c_latest", "HBA1C"), ("sbp_latest", "SBP"), ("egfr_latest", "EGFR")]:
        code = LOINC[key][0]
        sub = o_win[o_win["code"] == code].sort_values("date")
        out[name] = sub.groupby("member_id")["value"].last().reindex(out.index)
    for name, key in [("months_since_hba1c", "HBA1C"), ("months_since_bp", "SBP")]:
        code = LOINC[key][0]
        last = o[o["code"] == code].groupby("member_id")["date"].max().reindex(out.index)
        months = ((idx - last).dt.days / 30.44).round(1)
        out[name] = months.fillna(60.0).clip(upper=60.0)  # "never / >5 years" capped at 60
    out["n_hba1c_tests_12m"] = o_win[o_win["code"] == LOINC["HBA1C"][0]].groupby("member_id").size() \
        .reindex(out.index).fillna(0).astype(int)
    # Only diabetics are expected to have HbA1c monitoring.
    out.loc[out["has_t2d"] == 0, "months_since_hba1c"] = 0.0

    out = out[out["age"] >= 0]
    return out[FEATURES].astype(float)


def build_labels(members: pd.DataFrame, encounters: pd.DataFrame, medications: pd.DataFrame,
                 index_date: date, quantile: float) -> pd.DataFrame:
    idx = pd.Timestamp(index_date)
    hi = idx + pd.Timedelta(days=WINDOW)
    cost = _window_cost(encounters, medications, idx, hi).reindex(members["member_id"]).fillna(0.0)
    e = encounters[(encounters["start"] >= idx) & (encounters["start"] < hi)]
    admitted = members["member_id"].isin(e.loc[e["encounter_class"] == "inpatient", "member_id"])
    thr = float(np.quantile(cost.to_numpy(), quantile))
    return pd.DataFrame({
        "future_cost": cost.to_numpy(),
        "label_top_cost": (cost.to_numpy() > thr).astype(int),
        "label_any_admission": admitted.to_numpy().astype(int),
    }, index=members["member_id"].to_numpy())


def build_dataset(tables: dict[str, pd.DataFrame], index_date: date, quantile: float) -> pd.DataFrame:
    mem = tables["members"]
    mem = mem[pd.to_datetime(mem["birth_date"]) < pd.Timestamp(index_date)]
    X = build_features(mem, tables["encounters"], tables["conditions"], tables["observations"],
                       tables["medications"], index_date)
    y = build_labels(mem, tables["encounters"], tables["medications"], index_date, quantile)
    ds = X.join(y, how="inner")
    ds["index_date"] = pd.Timestamp(index_date)
    ds["gender"] = mem.set_index("member_id")["gender"].reindex(ds.index)
    return ds


def history_to_frames(member: dict, history: dict) -> dict[str, pd.DataFrame]:
    """Convert one member's history (API payload) into the DataFrames `build_features` expects."""
    mid = member["member_id"]
    members = pd.DataFrame([{"member_id": mid, "birth_date": pd.Timestamp(member["birth_date"]),
                             "gender": member["gender"]}])

    def frame(rows: list[dict], cols: list[str], dates: list[str]) -> pd.DataFrame:
        df = pd.DataFrame(rows, columns=cols) if rows else pd.DataFrame(columns=cols)
        df["member_id"] = mid
        for c in dates:
            df[c] = pd.to_datetime(df[c])
        return df

    enc = frame(history.get("encounters", []), ["encounter_class", "start", "stop", "cost_inr"], ["start", "stop"])
    enc["los_days"] = (enc["stop"] - enc["start"]).dt.days.clip(lower=0) if len(enc) else 0
    enc["cost_inr"] = enc["cost_inr"].astype(float)
    cond = frame(history.get("conditions", []), ["code", "start", "chronic"], ["start"])
    cond["chronic"] = cond["chronic"].astype(bool)
    obs = frame(history.get("observations", []), ["code", "date", "value"], ["date"])
    obs["value"] = obs["value"].astype(float)
    meds = frame(history.get("medications", []), ["code", "start", "stop", "cost_inr"], ["start", "stop"])
    meds["cost_inr"] = meds["cost_inr"].astype(float)
    return {"members": members, "encounters": enc, "conditions": cond, "observations": obs, "medications": meds}


def age_band(age: float) -> str:
    if age < 18:
        return "0-17"
    if age < 40:
        return "18-39"
    if age < 60:
        return "40-59"
    return "60+"


def window_start(index_date: date) -> date:
    return index_date - timedelta(days=WINDOW)
