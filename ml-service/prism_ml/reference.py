"""Clinical and pricing reference data shared by the generator, the re-pricer and the claims layer.

Codes with system "SNOMED" are SNOMED CT concept IDs; "PRISM" codes are internal.
Observation codes are LOINC. Prices are illustrative rupee amounts (see data/reference/README.md).
"""

from __future__ import annotations

import json
from dataclasses import dataclass
from functools import lru_cache

import pandas as pd

from .config import REFERENCE_DIR


@dataclass(frozen=True)
class Chronic:
    key: str
    code: str
    system: str
    description: str
    weight: float  # contribution to latent severity
    med_code: str
    med_description: str
    med_monthly_inr: float


CHRONIC: dict[str, Chronic] = {
    c.key: c
    for c in [
        Chronic("T2D", "44054006", "SNOMED", "Diabetes mellitus type 2", 0.9, "MED-METF", "Metformin 500 mg", 350),
        Chronic("HTN", "38341003", "SNOMED", "Hypertension", 0.6, "MED-AMLO", "Amlodipine 5 mg", 250),
        Chronic("HLD", "55822004", "SNOMED", "Hyperlipidemia", 0.3, "MED-ATOR", "Atorvastatin 10 mg", 300),
        Chronic("CAD", "53741008", "SNOMED", "Coronary heart disease", 1.3, "MED-CLOP", "Clopidogrel 75 mg", 450),
        Chronic("CKD", "433144002", "SNOMED", "Chronic kidney disease stage 3", 1.3, "MED-TELM", "Telmisartan 40 mg", 400),
        Chronic("COPD", "13645005", "SNOMED", "Chronic obstructive lung disease", 1.1, "MED-TIOT", "Tiotropium inhaler", 900),
        Chronic("ASTHMA", "195967001", "SNOMED", "Asthma", 0.5, "MED-BUDE", "Budesonide-formoterol inhaler", 700),
        Chronic("OBESITY", "162864005", "SNOMED", "Body mass index 30+ - obesity", 0.4, "", "", 0),
        Chronic("OA_KNEE", "239873007", "SNOMED", "Osteoarthritis of knee", 0.3, "MED-PARA", "Paracetamol 650 mg", 120),
        Chronic("HF", "84114007", "SNOMED", "Heart failure", 1.6, "MED-FURO", "Furosemide 40 mg", 300),
        Chronic("CANCER", "363346000", "SNOMED", "Malignant neoplastic disease", 1.8, "MED-ONCO", "Oral oncology regimen", 6000),
    ]
}

# Acute admission reasons -> package code.
@dataclass(frozen=True)
class Acute:
    key: str
    code: str
    system: str
    description: str
    package: str


ACUTE: dict[str, Acute] = {
    a.key: a
    for a in [
        Acute("MI", "22298006", "SNOMED", "Myocardial infarction", "PKG-CARD-PCI"),
        Acute("MI_MED", "22298006", "SNOMED", "Myocardial infarction", "PKG-CARD-MI-MED"),
        Acute("HF_EXAC", "84114007", "SNOMED", "Heart failure", "PKG-CARD-HF"),
        Acute("STROKE", "230690007", "SNOMED", "Cerebrovascular accident", "PKG-NEUR-STROKE"),
        Acute("PNEUMONIA", "233604007", "SNOMED", "Pneumonia", "PKG-MED-PNEU"),
        Acute("COPD_EXAC", "PRISM-A-COPDX", "PRISM", "Acute exacerbation of COPD", "PKG-MED-COPD"),
        Acute("ASTHMA_EXAC", "PRISM-A-ASTHX", "PRISM", "Acute severe asthma", "PKG-MED-ASTHMA"),
        Acute("DKA", "PRISM-A-DKA", "PRISM", "Uncontrolled diabetes with ketoacidosis", "PKG-MED-DKA"),
        Acute("AKI", "PRISM-A-AKI", "PRISM", "Acute kidney injury", "PKG-NEPH-AKI"),
        Acute("DENGUE", "PRISM-A-DENGUE", "PRISM", "Dengue fever", "PKG-MED-DENGUE"),
        Acute("FEVER", "PRISM-A-FEVER", "PRISM", "Acute febrile illness", "PKG-MED-FEVER"),
        Acute("APPENDICITIS", "74400008", "SNOMED", "Appendicitis", "PKG-GSUR-APPX"),
        Acute("HERNIA", "PRISM-A-HERNIA", "PRISM", "Inguinal hernia", "PKG-GSUR-HERNIA"),
        Acute("GALLSTONES", "PRISM-A-GALL", "PRISM", "Cholelithiasis", "PKG-GSUR-CHOLE"),
        Acute("CATARACT", "PRISM-A-CAT", "PRISM", "Senile cataract", "PKG-OPHT-CAT"),
        Acute("TKR", "239873007", "SNOMED", "Osteoarthritis of knee", "PKG-ORTH-TKR"),
        Acute("FRACTURE", "PRISM-A-FRACT", "PRISM", "Fracture of lower limb (accidental)", "PKG-ORTH-ORIF"),
        Acute("DELIVERY", "PRISM-A-DELIV", "PRISM", "Delivery", "PKG-OBG-DEL"),
        Acute("CHEMO", "363346000", "SNOMED", "Malignant neoplastic disease", "PKG-ONC-CHEMO"),
    ]
}

@lru_cache(maxsize=1)
def products() -> dict:
    """Policy products, rule versions, required documents and the PED-related map (shared with the backend)."""
    with open(REFERENCE_DIR / "policy_products.json", encoding="utf-8") as f:
        return json.load(f)


def ped_related(diagnosis_code: str) -> list[str]:
    """Chronic conditions a claim diagnosis is 'related to' for pre-existing-disease checks."""
    return products()["pedRelated"].get(diagnosis_code, [])

LOINC = {
    "HBA1C": ("4548-4", "Hemoglobin A1c/Hemoglobin.total in Blood", "%"),
    "SBP": ("8480-6", "Systolic blood pressure", "mm[Hg]"),
    "DBP": ("8462-4", "Diastolic blood pressure", "mm[Hg]"),
    "EGFR": ("33914-3", "Glomerular filtration rate/1.73 sq M.predicted", "mL/min/{1.73_m2}"),
    "BMI": ("39156-5", "Body mass index (BMI) [Ratio]", "kg/m2"),
}

LAB_COST_INR = {"4548-4": 450, "33914-3": 400, "39156-5": 0, "8480-6": 0, "8462-4": 0}

# Outpatient encounter prices in rupees (tier-2 base).
ENCOUNTER_BASE_INR = {
    "wellness": 1500,
    "ambulatory": 600,
    "outpatient": 900,
    "urgentcare": 2000,
    "emergency": 6000,
}

TIER_MULTIPLIER = {1: 1.30, 2: 1.00, 3: 0.80}

CITIES = {
    1: ["Mumbai", "Delhi", "Bengaluru", "Chennai", "Hyderabad", "Kolkata", "Pune", "Ahmedabad"],
    2: ["Kochi", "Jaipur", "Lucknow", "Indore", "Coimbatore", "Nagpur", "Bhopal", "Visakhapatnam"],
    3: ["Thrissur", "Mysuru", "Udaipur", "Guntur", "Hubballi", "Kollam", "Salem", "Ajmer"],
}

STATE_OF = {
    "Mumbai": "Maharashtra", "Delhi": "Delhi", "Bengaluru": "Karnataka", "Chennai": "Tamil Nadu",
    "Hyderabad": "Telangana", "Kolkata": "West Bengal", "Pune": "Maharashtra", "Ahmedabad": "Gujarat",
    "Kochi": "Kerala", "Jaipur": "Rajasthan", "Lucknow": "Uttar Pradesh", "Indore": "Madhya Pradesh",
    "Coimbatore": "Tamil Nadu", "Nagpur": "Maharashtra", "Bhopal": "Madhya Pradesh",
    "Visakhapatnam": "Andhra Pradesh", "Thrissur": "Kerala", "Mysuru": "Karnataka", "Udaipur": "Rajasthan",
    "Guntur": "Andhra Pradesh", "Hubballi": "Karnataka", "Kollam": "Kerala", "Salem": "Tamil Nadu",
    "Ajmer": "Rajasthan",
}

FIRST_NAMES_F = ["Aanya", "Diya", "Meera", "Lakshmi", "Priya", "Anjali", "Kavya", "Sneha", "Fatima", "Neha",
                 "Pooja", "Riya", "Shreya", "Divya", "Asha", "Gita", "Sana", "Nandini", "Ishita", "Revathi"]
FIRST_NAMES_M = ["Arjun", "Rahul", "Vikram", "Rohan", "Aditya", "Karthik", "Imran", "Suresh", "Manoj", "Varun",
                 "Nikhil", "Sanjay", "Rajesh", "Arun", "Deepak", "Faisal", "Harish", "Kiran", "Vivek", "Joseph"]
LAST_NAMES = ["Sharma", "Iyer", "Nair", "Reddy", "Patel", "Gupta", "Menon", "Khan", "Das", "Singh",
              "Rao", "Pillai", "Mehta", "Joshi", "Kulkarni", "Banerjee", "Thomas", "Verma", "Chopra", "Bose"]

HOSPITAL_PREFIX = ["Sunrise", "Lotus", "Apex", "Sanjeevani", "CarePoint", "Shanti", "Medipark", "Lifeline",
                   "Arogya", "Unity", "Greenfield", "Riverside", "Prakash", "Dhanvantari", "Seva"]
HOSPITAL_SUFFIX = ["Multispeciality Hospital", "Hospital", "Medical Centre", "Heart Institute",
                   "Eye Hospital", "Ortho & Trauma Centre", "Nursing Home"]


@lru_cache(maxsize=1)
def package_rates() -> pd.DataFrame:
    df = pd.read_csv(REFERENCE_DIR / "package_rates.csv", dtype={"procedure_code": str, "allowed_diagnoses": str})
    df["procedure_code"] = df["procedure_code"].fillna("")
    return df.set_index("package_code")


@lru_cache(maxsize=1)
def room_rates() -> dict[str, float]:
    df = pd.read_csv(REFERENCE_DIR / "room_rates.csv")
    return dict(zip(df["room_category"], df["rate_per_day_inr"].astype(float)))


def package_allows(package_code: str, diagnosis_code: str) -> bool:
    """True if the diagnosis is clinically consistent with the package."""
    allowed = str(package_rates().loc[package_code, "allowed_diagnoses"])
    return allowed == "*" or diagnosis_code in allowed.split(";")
