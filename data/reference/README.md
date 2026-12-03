# Reference tables

These tables are **team-built and illustrative**. They are not copied from any insurer or from the PM-JAY Health Benefit Package master, and they are not actuarial data. They exist so that synthetic encounters can be priced in rupees with plausible relative magnitudes.

| File | What it holds | Used by |
|---|---|---|
| `package_rates.csv` | Package (bundled) rate per admission type at a tier-2 city base, typical length of stay, ICU days, implant cost, accident flag, the diagnoses a package is clinically consistent with, and whether it falls under the 24-month specific-disease waiting period | Re-pricing, claim itemisation, adjudication (specific waiting), fraud rule "billed amount above package rate" and "procedure inconsistent with diagnosis" |
| `room_rates.csv` | Room rent per day by room category, tier-2 base | Claim itemisation, room-rent cap checks |
| `care_gap_rules.json` | Care-gap rules: condition, test, interval, citation | Backend care-gap engine (linked into the API build as `Reference/`) |

City-tier multipliers applied on top of these base rates: tier 1 = 1.30, tier 2 = 1.00, tier 3 = 0.80.

Codes: condition codes marked `SNOMED` in `ml-service/prism_ml/reference.py` are SNOMED CT concept IDs; codes starting `PRISM-` are internal codes used where the project did not need a standard code. Observation codes are LOINC.

Before replacing any of these with an external table (for example published PM-JAY package rates), check its licence and record the source here.
