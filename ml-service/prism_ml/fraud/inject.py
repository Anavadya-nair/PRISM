"""Blind anomaly injection (owned by a teammate who is NOT the fraud modeller).

Writes:
  data/generated/claims/claims_injected.csv, items_injected.csv   <- what the modeller and the app see
  data/generated/hidden_labels/fraud_labels.csv                    <- only evaluate.py reads this

Five scenario families, each at low / medium / high intensity:
  DUPLICATE       resubmission of an existing claim (exact, same-amount-shifted-date, or near-duplicate)
  UPCODING        existing claim rebilled under a costlier package, amounts inflated 0-60%
  PHANTOM         claim for an admission that never happened (reimbursement, late submission)
  PROVIDER_SPIKE  a provider submits a burst of extra claims in one month
  UNBUNDLING      one procedure split into several professional-fee / OT lines
After injection every claim is renumbered in submission order so claim IDs reveal nothing.
"""

from __future__ import annotations

import argparse
from datetime import timedelta

import numpy as np
import pandas as pd

from ..config import CLAIMS_DIR, DATA_CUT, HIDDEN_LABELS_DIR, RANDOM_SEED
from ..data.claims import ROOM_CHOICES, itemise, package_benchmark
from ..reference import package_rates, products

INTENSITIES = ["low", "medium", "high"]
UPCODE_MAP = {
    "PKG-MED-FEVER": "PKG-MED-DENGUE",
    "PKG-MED-GEN": "PKG-MED-PNEU",
    "PKG-CARD-MI-MED": "PKG-CARD-PCI",
    "PKG-MED-DENGUE": "PKG-MED-DKA",
    "PKG-GSUR-APPX": "PKG-GSUR-CHOLE",
    "PKG-MED-ASTHMA": "PKG-MED-COPD",
    "PKG-MED-PNEU": "PKG-NEPH-AKI",
}
SCALE = {"low": 1.0, "medium": 1.25, "high": 1.6}


class Injector:
    def __init__(self, claims, items, members, providers, policies, seed):
        self.rng = np.random.default_rng(seed)
        self.claims = claims.copy()
        self.items = items.copy()
        self.members = members.set_index("member_id")
        self.providers = providers
        self.policies = policies
        self.labels: list[dict] = []
        self.new_claims: list[dict] = []
        self.new_items: list[dict] = []
        self._tmp = 0
        self.pk = package_rates()

    def _tmp_id(self) -> str:
        self._tmp += 1
        return f"TMP-{self._tmp:06d}"

    def _label(self, claim_id, family, intensity):
        self.labels.append({"claim_id": claim_id, "family": family, "intensity": intensity})

    def _items_of(self, claim_id) -> list[dict]:
        return self.items[self.items["claim_id"] == claim_id].drop(columns=["claim_id"]).to_dict("records")

    def _add(self, claim: dict, lines: list[dict]):
        claim["claimed_amount"] = round(sum(l["amount"] for l in lines), 2)
        self.new_claims.append(claim)
        for n, l in enumerate(lines, start=1):
            self.new_items.append({"claim_id": claim["claim_id"], **{**l, "line_no": n}})

    def _replace(self, claim_id, lines: list[dict], **changes):
        idx = self.claims.index[self.claims["claim_id"] == claim_id][0]
        for k, v in changes.items():
            self.claims.at[idx, k] = v
        self.claims.at[idx, "claimed_amount"] = round(sum(l["amount"] for l in lines), 2)
        self.items = self.items[self.items["claim_id"] != claim_id]
        rows = [{"claim_id": claim_id, **{**l, "line_no": n}} for n, l in enumerate(lines, start=1)]
        self.items = pd.concat([self.items, pd.DataFrame(rows)], ignore_index=True)

    def _pick(self, mask=None, exclude=()):
        pool = self.claims if mask is None else self.claims[mask]
        pool = pool[~pool["claim_id"].isin(exclude) & ~pool["claim_id"].isin([l["claim_id"] for l in self.labels])]
        return pool.iloc[int(self.rng.integers(0, len(pool)))]

    # ---- families ----
    def duplicate(self, n):
        for _ in range(n):
            base = self._pick()
            inten = str(self.rng.choice(INTENSITIES))
            c = base.to_dict()
            c["claim_id"] = self._tmp_id()
            c["encounter_id"] = ""
            lines = self._items_of(base["claim_id"])
            adm = pd.Timestamp(base["admission_date"]).date()
            if inten == "low":
                f = float(self.rng.uniform(0.93, 1.07))
                lines = [{**l, "unit_price": round(l["unit_price"] * f, 0)} for l in lines]
                for l in lines:
                    l["amount"] = round(l["quantity"] * l["unit_price"], 2)
                shift = int(self.rng.integers(2, 6))
            else:
                shift = 1 if inten == "medium" else 0
            new_adm = adm + timedelta(days=shift)
            c["admission_date"] = new_adm
            c["discharge_date"] = pd.Timestamp(base["discharge_date"]).date() + timedelta(days=shift)
            c["submitted_at"] = pd.Timestamp(base["submitted_at"]).date() + timedelta(days=int(self.rng.integers(5, 41)))
            c["days_since_inception"] = int(base["days_since_inception"]) + shift
            self._add(c, lines)
            self._label(c["claim_id"], "DUPLICATE", inten)

    def upcoding(self, n):
        for _ in range(n):
            base = self._pick(self.claims["package_code"].isin(list(UPCODE_MAP)))
            inten = str(self.rng.choice(INTENSITIES))
            new_pkg = UPCODE_MAP[base["package_code"]]
            tier = int(self.members.loc[base["member_id"], "tier"])
            los = max(int(base["los_days"]), int(self.pk.loc[new_pkg, "typical_los"]))
            room = base["room_category"] if base["room_category"] in ROOM_CHOICES else "GENERAL"
            lines = itemise(new_pkg, los, tier, room, self.rng)
            for l in lines:
                if l["category"] not in ("ROOM_RENT", "ICU", "NURSING", "IMPLANTS"):
                    l["unit_price"] = round(l["unit_price"] * SCALE[inten], 0)
                    l["amount"] = round(l["quantity"] * l["unit_price"], 2)
            self._replace(base["claim_id"], lines, package_code=new_pkg,
                          procedure_code=self.pk.loc[new_pkg, "procedure_code"], los_days=los,
                          package_benchmark=package_benchmark(new_pkg, tier))
            self._label(base["claim_id"], "UPCODING", inten)

    def phantom(self, n):
        claimed_members = set(self.claims["member_id"])
        pol = self.policies[~self.policies["member_id"].isin(claimed_members)]
        pkgs = ["PKG-MED-FEVER", "PKG-MED-DENGUE", "PKG-MED-PNEU", "PKG-GSUR-APPX", "PKG-MED-GEN", "PKG-GSUR-CHOLE"]
        req = products()["requiredDocuments"]["REIMBURSEMENT"]
        for _ in range(n):
            p = pol.iloc[int(self.rng.integers(0, len(pol)))]
            inten = str(self.rng.choice(INTENSITIES))
            m = self.members.loc[p["member_id"]]
            provs = self.providers[self.providers["city"] == m["city"]]
            prov = provs.iloc[int(self.rng.integers(0, len(provs)))]
            pkg = str(self.rng.choice(pkgs))
            allowed = str(self.pk.loc[pkg, "allowed_diagnoses"])
            dx = "PRISM-A-FEVER" if allowed == "*" else allowed.split(";")[0]
            inception = pd.Timestamp(p["inception_date"]).date()
            lo = max(inception + timedelta(days=60), pd.Timestamp("2023-01-01").date())
            hi = DATA_CUT - timedelta(days=70)
            if lo >= hi:
                continue
            adm = lo + timedelta(days=int(self.rng.integers(0, (hi - lo).days)))
            los = int(self.pk.loc[pkg, "typical_los"])
            tier = int(m["tier"])
            lines = itemise(pkg, los, tier, str(self.rng.choice(ROOM_CHOICES)), self.rng)
            for l in lines:
                if l["category"] in ("DIAGNOSTICS", "PHARMACY"):
                    l["unit_price"] = round(l["unit_price"] * SCALE[inten] * (1.5 if inten == "high" else 1.0), 0)
                    l["amount"] = round(l["quantity"] * l["unit_price"], 2)
            c = {
                "claim_id": self._tmp_id(), "claim_number": "", "member_id": p["member_id"],
                "policy_id": p["policy_id"], "provider_id": prov["provider_id"], "encounter_id": "",
                "claim_type": "REIMBURSEMENT", "admission_date": adm, "discharge_date": adm + timedelta(days=los),
                "submitted_at": adm + timedelta(days=los + int(self.rng.integers(20, 61))),
                "days_since_inception": (adm - inception).days, "diagnosis_code": dx,
                "diagnosis_description": "", "package_code": pkg, "procedure_code": self.pk.loc[pkg, "procedure_code"],
                "is_accident": False, "room_category": lines[0]["description"].replace("Room rent - ", "").upper().replace(" ", "_")
                if lines[0]["category"] == "ROOM_RENT" else "DAYCARE",
                "los_days": los, "claimed_amount": 0.0, "package_benchmark": package_benchmark(pkg, tier),
                "documents_submitted": ";".join(req), "prior_conditions": "",
            }
            self._add(c, lines)
            self._label(c["claim_id"], "PHANTOM", inten)

    def provider_spike(self, n_providers):
        counts = self.claims["provider_id"].value_counts()
        cands = counts[counts >= 15].index.tolist()
        chosen = list(self.rng.choice(cands, size=min(n_providers, len(cands)), replace=False))
        for prov_id in chosen:
            inten = str(self.rng.choice(INTENSITIES))
            n = {"low": 10, "medium": 18, "high": 30}[inten]
            prov = self.providers.set_index("provider_id").loc[prov_id]
            hist = self.claims[self.claims["provider_id"] == prov_id]
            month_start = pd.Timestamp("2023-03-01") + pd.DateOffset(months=int(self.rng.integers(0, 42)))
            local_members = self.members[self.members["city"] == prov["city"]].index
            pol = self.policies[self.policies["member_id"].isin(local_members)
                                & (pd.to_datetime(self.policies["inception_date"]) < month_start - pd.Timedelta(days=60))]
            for _ in range(n):
                p = pol.iloc[int(self.rng.integers(0, len(pol)))]
                base = hist.iloc[int(self.rng.integers(0, len(hist)))]
                pkg = base["package_code"]
                adm = (month_start + pd.Timedelta(days=int(self.rng.integers(0, 27)))).date()
                los = int(self.pk.loc[pkg, "typical_los"]) if self.pk.loc[pkg, "kind"] != "DayCare" else 0
                tier = int(prov["tier"])
                lines = itemise(pkg, max(los, 1) if los else 0, tier, "SEMI_PRIVATE", self.rng)
                f = float(self.rng.uniform(1.0, 1.15))
                for l in lines:
                    l["unit_price"] = round(l["unit_price"] * f, 0)
                    l["amount"] = round(l["quantity"] * l["unit_price"], 2)
                inception = pd.Timestamp(p["inception_date"]).date()
                c = {**base.to_dict(), "claim_id": self._tmp_id(), "member_id": p["member_id"],
                     "policy_id": p["policy_id"], "encounter_id": "", "admission_date": adm,
                     "discharge_date": adm + timedelta(days=los), "submitted_at": adm + timedelta(days=los),
                     "days_since_inception": (adm - inception).days, "claim_type": "CASHLESS",
                     "documents_submitted": ";".join(products()["requiredDocuments"]["CASHLESS"]),
                     "prior_conditions": "", "los_days": los, "package_benchmark": package_benchmark(pkg, tier),
                     "room_category": "SEMI_PRIVATE" if los else "DAYCARE"}
                self._add(c, lines)
                self._label(c["claim_id"], "PROVIDER_SPIKE", inten)

    def unbundling(self, n):
        surgical = self.claims["package_code"].map(self.pk["kind"]).isin(["Surgical", "DayCare"])
        for _ in range(n):
            base = self._pick(surgical)
            inten = str(self.rng.choice(INTENSITIES))
            f = {"low": 0.20, "medium": 0.35, "high": 0.50}[inten]
            lines = self._items_of(base["claim_id"])
            extra = []
            for l in lines:
                if l["category"] == "PROFESSIONAL_FEES":
                    for desc in ["Assistant surgeon fee", "Anaesthetist fee"]:
                        amt = round(l["amount"] * f, 0)
                        extra.append({"category": "PROFESSIONAL_FEES", "description": desc, "quantity": 1,
                                      "unit_price": amt, "amount": amt})
                if l["category"] == "OT_CHARGES":
                    amt = round(l["amount"] * f, 0)
                    extra.append({"category": "OT_CHARGES", "description": "OT charges - additional procedure",
                                  "quantity": 1, "unit_price": amt, "amount": amt})
            self._replace(base["claim_id"], lines + extra)
            self._label(base["claim_id"], "UNBUNDLING", inten)

    def finish(self) -> tuple[pd.DataFrame, pd.DataFrame, pd.DataFrame]:
        claims = pd.concat([self.claims, pd.DataFrame(self.new_claims)], ignore_index=True)
        items = pd.concat([self.items, pd.DataFrame(self.new_items)], ignore_index=True)
        claims["_s"] = pd.to_datetime(claims["submitted_at"])
        claims["_r"] = self.rng.random(len(claims))
        claims = claims.sort_values(["_s", "_r"]).reset_index(drop=True)
        mapping = {old: f"CLM-{i + 1:07d}" for i, old in enumerate(claims["claim_id"])}
        claims["claim_id"] = claims["claim_id"].map(mapping)
        claims["claim_number"] = [f"CLM-{pd.Timestamp(a).year}-{i + 1:06d}"
                                  for i, a in enumerate(claims["admission_date"])]
        claims = claims.drop(columns=["_s", "_r"])
        items["claim_id"] = items["claim_id"].map(mapping)
        items = items.sort_values(["claim_id", "line_no"]).reset_index(drop=True)
        labels = pd.DataFrame(self.labels)
        labels["claim_id"] = labels["claim_id"].map(mapping)
        return claims, items, labels


def inject(claims, items, members, providers, policies, seed: int = RANDOM_SEED + 99, rate: float = 0.008):
    inj = Injector(claims, items, members, providers, policies, seed)
    n = max(int(round(rate * len(claims))), 5)
    inj.upcoding(n)
    inj.unbundling(n)
    inj.duplicate(n)
    inj.phantom(n)
    inj.provider_spike(3)
    claims_i, items_i, labels = inj.finish()
    CLAIMS_DIR.mkdir(parents=True, exist_ok=True)
    HIDDEN_LABELS_DIR.mkdir(parents=True, exist_ok=True)
    claims_i.to_csv(CLAIMS_DIR / "claims_injected.csv", index=False)
    items_i.to_csv(CLAIMS_DIR / "items_injected.csv", index=False)
    labels.to_csv(HIDDEN_LABELS_DIR / "fraud_labels.csv", index=False)
    print(f"  injected {len(labels)} anomalies into {len(claims_i)} claims: "
          f"{labels['family'].value_counts().to_dict()}")
    return claims_i, items_i


if __name__ == "__main__":
    from ..data.ingest import load_processed
    ap = argparse.ArgumentParser()
    ap.add_argument("--seed", type=int, default=RANDOM_SEED + 99)
    args = ap.parse_args()
    t = load_processed()
    c = pd.read_csv(CLAIMS_DIR / "claims_clean.csv")
    i = pd.read_csv(CLAIMS_DIR / "items_clean.csv")
    pol = pd.read_csv(CLAIMS_DIR.parent / "policy" / "policies.csv")
    inject(c, i, t["members"], t["providers"], pol, seed=args.seed)
