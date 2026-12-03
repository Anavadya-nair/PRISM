"""Reference adjudication ("oracle") used to produce the golden claim set.

Written independently of the C# engine (backend/src/Prism.Core/Adjudication) from the same written
specification, so the golden-set test is a differential test: two implementations must agree to the paisa.

Specification (order matters; the first failing gate denies and later gates are skipped):
  R01 2.1 Eligibility      policy active on admission date: inception <= admission < lapse (if any)
  R02 4.1 Initial waiting   admission within INITIAL_WAITING_DAYS of inception, unless accident -> deny
  R03 4.2 Specific waiting  package flagged for specific-disease waiting and months < SPECIFIC_WAITING_MONTHS -> deny
  R04 4.3 PED waiting       a declared PED related to the diagnosis and months < PED_WAITING_MONTHS -> deny
  R05 4.4 Non-disclosure    related condition with onset before inception, not declared:
                            months >= MORATORIUM_MONTHS -> moratorium protects the claim;
                            otherwise -> rule conflict (senior review), amounts still computed
  R06 5.1 Exclusions        package in EXCLUDED_PACKAGES -> deny
  R07 6.2 Non-payables      CONSUMABLES lines -> 0 unless CONSUMABLES_COVERED
  R08 3.2/3.3 Room rent     cap/day = SI x ROOM_RENT_CAP_PCT/100; if room unit price > cap:
                            ROOM_RENT line = cap x days; if PROPORTIONATE_DEDUCTION, each NURSING,
                            PROFESSIONAL_FEES, OT_CHARGES, OTHER line = round(amount x cap / room unit price).
                            ICU line = min(unit, SI x ICU_CAP_PCT/100) x days (no proportionate effect)
  R09 3.4 Sub-limit         admissible = min(admissible, SUBLIMIT:<package>)
  R10 7.1 Co-pay            pct = COPAY_PCT_ENTRY_AGE_61 if entry age >= 61 else COPAY_PCT;
                            copay = round(admissible x pct / 100)
  R11 8.1 Sum insured       payable = min(payable, max(SI - paid in this policy year, 0))
Months = completed calendar months between inception and admission. Every rounding is to 2 decimals,
half away from zero, applied per line and per step.
Decision: INELIGIBLE (R01) | DENIED (gate, or payable 0 -> clause 8.1) | APPROVED (payable == claimed)
| PARTIALLY_APPROVED.
"""

from __future__ import annotations

from datetime import date, timedelta
from decimal import ROUND_HALF_UP, Decimal

from ..reference import package_rates, ped_related, products

PROPORTIONAL = {"ROOM_RENT", "NURSING", "PROFESSIONAL_FEES", "OT_CHARGES", "OTHER"}


def r2(x: Decimal) -> Decimal:
    return x.quantize(Decimal("0.01"), rounding=ROUND_HALF_UP)


def months_between(start: date, end: date) -> int:
    m = (end.year - start.year) * 12 + (end.month - start.month)
    if end.day < start.day:
        m -= 1
    return m


def rule_version(product_code: str, on: date) -> dict:
    prod = next(p for p in products()["products"] if p["productCode"] == product_code)
    versions = sorted(prod["versions"], key=lambda v: v["effectiveFrom"])
    chosen = None
    for v in versions:
        if date.fromisoformat(v["effectiveFrom"]) <= on:
            chosen = v
    return chosen or versions[0]


def adjudicate(case: dict) -> dict:
    pol = case["policy"]
    clm = case["claim"]
    adm = date.fromisoformat(clm["admissionDate"])
    inception = date.fromisoformat(pol["inceptionDate"])
    lapse = date.fromisoformat(pol["lapseDate"]) if pol.get("lapseDate") else None
    si = Decimal(str(pol["sumInsured"]))
    ver = rule_version(pol["productCode"], adm)
    rules = {r["key"]: r for r in ver["rules"]}
    val = lambda k: rules[k]["value"]  # noqa: E731
    clause = lambda k: rules[k]["clause"]  # noqa: E731
    pk = package_rates().loc[clm["packageCode"]]
    claimed = r2(sum(Decimal(str(i["amount"])) for i in clm["items"]))
    fired: list[str] = []
    result = {"ruleVersion": ver["version"], "claimedAmount": str(claimed), "ruleConflict": False,
              "denialClause": None, "firedRules": fired}

    def deny(rule_id: str, cl: str, decision="DENIED"):
        fired.append(rule_id)
        result.update(decision=decision, payableAmount="0.00", denialClause=cl)
        return result

    if not (inception <= adm and (lapse is None or adm < lapse)):
        return deny("R01", "2.1", "INELIGIBLE")
    if not clm.get("isAccident") and adm < inception + timedelta(days=int(val("INITIAL_WAITING_DAYS"))):
        return deny("R02", clause("INITIAL_WAITING_DAYS"))
    months = months_between(inception, adm)
    if int(pk["specific_disease_waiting"]) == 1 and months < int(val("SPECIFIC_WAITING_MONTHS")):
        return deny("R03", clause("SPECIFIC_WAITING_MONTHS"))
    related = set(ped_related(clm["diagnosisCode"]))
    declared = {p["code"] for p in case.get("pedDeclarations", [])}
    if related & declared and months < int(val("PED_WAITING_MONTHS")):
        return deny("R04", clause("PED_WAITING_MONTHS"))
    undisclosed = [p for p in clm.get("priorConditions", [])
                   if p["code"] in related and p["code"] not in declared
                   and date.fromisoformat(p["onsetDate"]) < inception]
    if undisclosed:
        if months >= int(val("MORATORIUM_MONTHS")):
            fired.append("R05-MORATORIUM")
        else:
            fired.append("R05-CONFLICT")
            result["ruleConflict"] = True
    if clm["packageCode"] in val("EXCLUDED_PACKAGES").split(";"):
        return deny("R06", clause("EXCLUDED_PACKAGES"))

    lines = [{"category": i["category"], "quantity": Decimal(str(i["quantity"])),
              "unit": Decimal(str(i["unitPrice"])), "amount": Decimal(str(i["amount"]))} for i in clm["items"]]
    for ln in lines:
        ln["adm"] = ln["amount"]
    if val("CONSUMABLES_COVERED") != "true":
        for ln in lines:
            if ln["category"] == "CONSUMABLES" and ln["adm"] > 0:
                ln["adm"] = Decimal("0.00")
                if "R07" not in fired:
                    fired.append("R07")

    cap_pct = Decimal(val("ROOM_RENT_CAP_PCT"))
    if cap_pct > 0:
        cap = si * cap_pct / Decimal(100)
        room = next((l for l in lines if l["category"] == "ROOM_RENT"), None)
        if room is not None and room["unit"] > cap:
            fired.append("R08-ROOM")
            for ln in lines:
                if ln["category"] == "ROOM_RENT":
                    ln["adm"] = r2(cap * ln["quantity"])
                elif ln["category"] in PROPORTIONAL and val("PROPORTIONATE_DEDUCTION") == "true":
                    # multiply first, divide once: amount x cap / room rate (exact in both implementations)
                    ln["adm"] = r2(ln["adm"] * cap / room["unit"])
    icu_pct = Decimal(val("ICU_CAP_PCT"))
    if icu_pct > 0:
        icu_cap = si * icu_pct / Decimal(100)
        for ln in lines:
            if ln["category"] == "ICU" and ln["unit"] > icu_cap:
                ln["adm"] = r2(icu_cap * ln["quantity"])
                if "R08-ICU" not in fired:
                    fired.append("R08-ICU")

    admissible = r2(sum(l["adm"] for l in lines))
    sub_key = f"SUBLIMIT:{clm['packageCode']}"
    if sub_key in rules and admissible > Decimal(rules[sub_key]["value"]):
        admissible = Decimal(rules[sub_key]["value"]).quantize(Decimal("0.01"))
        fired.append("R09")

    pct = Decimal(val("COPAY_PCT_ENTRY_AGE_61") if int(pol["entryAge"]) >= 61 else val("COPAY_PCT"))
    copay = r2(admissible * pct / Decimal(100))
    if copay > 0:
        fired.append("R10")
    payable = admissible - copay

    balance = max(si - Decimal(str(case.get("paidInPolicyYear", 0))), Decimal(0))
    if payable > balance:
        payable = r2(balance)
        fired.append("R11")
    result["admissibleAmount"] = str(admissible)
    result["copayAmount"] = str(copay)
    result["payableAmount"] = str(r2(payable))
    if payable <= 0:
        result["decision"] = "DENIED"
        result["denialClause"] = "8.1"
    elif r2(payable) == claimed:
        result["decision"] = "APPROVED"
    else:
        result["decision"] = "PARTIALLY_APPROVED"
    return result
