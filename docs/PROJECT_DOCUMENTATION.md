# PRISM — Project Documentation

**Predictive Risk Intelligence for Smart claims Management**
Author: Anavadya Nair · December 2026

This document explains the whole project: what problem it solves, the insurance and machine-learning ideas it uses, how every part works, how it was tested, what the results are, and where its limits are. It is written so that someone who has never seen the code can study it from start to finish and then answer questions about it.

---

## Contents

1. [The project in one page](#1-the-project-in-one-page)
2. [Background: the insurance ideas](#2-background-the-insurance-ideas)
3. [Background: the machine-learning ideas](#3-background-the-machine-learning-ideas)
4. [Architecture](#4-architecture)
5. [Data: where it comes from and how it is prepared](#5-data-where-it-comes-from-and-how-it-is-prepared)
6. [The claims pipeline](#6-the-claims-pipeline)
7. [The preventive-care pipeline](#7-the-preventive-care-pipeline)
8. [The hard wall between the two pipelines](#8-the-hard-wall-between-the-two-pipelines)
9. [Backend implementation](#9-backend-implementation)
10. [The ML service](#10-the-ml-service)
11. [The web application](#11-the-web-application)
12. [Testing and evaluation method](#12-testing-and-evaluation-method)
13. [Results](#13-results)
14. [Worked examples: the ten hand-computed claims](#14-worked-examples-the-ten-hand-computed-claims)
15. [Running and configuring the project](#15-running-and-configuring-the-project)
16. [Limitations](#16-limitations)
17. [Future work](#17-future-work)
18. [Glossary](#18-glossary)
- [Appendix A — PRISM sample policy wording](#appendix-a--prism-sample-policy-wording)
- [Appendix B — Product rule parameters by version](#appendix-b--product-rule-parameters-by-version)
- [Appendix C — Package rate table](#appendix-c--package-rate-table)
- [Appendix D — API reference](#appendix-d--api-reference)
- [Appendix E — Questions to check your understanding](#appendix-e--questions-to-check-your-understanding)

---

## 1. The project in one page

### The problem

In Indian retail health insurance, three things go wrong often enough to matter:

1. **Claim decisions are slow and hard to explain.** A policyholder gets a payout lower than the bill, sees a line such as "proportionate deduction" or "non-payable items", and cannot tell which clause of their policy caused it. Cashless approvals at a hospital desk can take hours.
2. **Fraud, waste and abuse are found late.** Duplicate bills, inflated packages and split ("unbundled") procedures are often caught, if at all, after payment.
3. **Insurers react to illness instead of preventing it.** Members with diabetes or hypertension who skip routine monitoring tests are more likely to be admitted later, and nobody reminds them.

### What PRISM does

PRISM is a working prototype with **two pipelines** and four kinds of user.

| Pipeline | Input | What happens | Output |
|---|---|---|---|
| **Claims** | A claim (cashless or reimbursement) with an itemised bill | Checked against the policy version in force on the admission date, rule by rule (R01–R11); payable worked out line by line; fraud-screened by an anomaly model plus six rules; routed | An automatic decision with every deduction tied to a clause, or a place in a human review queue |
| **Preventive care** | A member's clinical history (encounters, conditions, tests, medications) | A calibrated model predicts the chance of becoming high-cost in the next 12 months, with an explanation; rules find overdue monitoring tests | A prioritised outreach list of consenting members, which a reviewer approves before any reminder reaches the member |

| User | Main job in PRISM |
|---|---|
| Policyholder | See the policy and balance, file reimbursement claims, upload documents, read the clause-by-clause explanation of each decision, manage consent, read reminders |
| Claims officer | Key in cashless claims, decide claims in **senior review** (high value or rule conflict), look up members (no health-risk data) |
| Fraud analyst | Decide claims in **fraud review**, study score distributions and provider analytics |
| Administrator | Everything, plus the risk dashboard, outreach review, thresholds, policy versions, models, audit log and users |

### The hard wall

The single most important design rule: **a member's predicted health risk must never influence whether or how much a claim is paid, or the member's premium or renewal.** If it did, the preventive model would become a tool for denying sick people, which is both unethical and, under Indian insurance regulation, unacceptable. PRISM enforces this structurally: the data contracts used for claim routing and fraud scoring have no field that could carry risk, and tests fail if someone adds one (section 8).

### What makes it more than a demo

- The rule engine was checked against an **independent second implementation** (a Python "oracle") on a **186-claim golden set**, ten of which were worked out by hand. Both agree on every case.
- The fraud model was evaluated **blind**: anomalies were injected by a separate script whose labels the model code never reads.
- The risk model was evaluated on **later years and unseen patients**, with **calibration** and **fairness** checks, and compared against simpler baselines it had to beat.
- Every state change, decision and setting change is written to a **hash-chained audit log** that detects tampering.

All data is **synthetic**; nothing here describes real people or a real insurer.

---

## 2. Background: the insurance ideas

You need these terms to understand the rules. Each is implemented in the rule engine (section 6.3) and written as a clause in the sample policy (Appendix A).

| Term | Meaning | PRISM rule |
|---|---|---|
| **Indemnity policy** | Pays the actual hospital cost incurred, up to limits (as opposed to a fixed benefit amount) | — |
| **Sum insured (SI)** | The maximum the policy pays in one policy year | R11 |
| **Policy year** | The 12 months from the inception date (or its anniversary) | R11 |
| **Cashless claim** | The hospital (a *network* hospital) bills the insurer directly; the patient pays only deductions | Intake |
| **Reimbursement claim** | The patient pays the hospital and then claims the money back with documents | Portal |
| **TPA** | Third-party administrator that handles claims for insurers; staff key cashless requests into PRISM's intake screen | Intake |
| **Initial waiting period** | Illness claims in the first N days (usually 30) after inception are not covered; accidents are | R02 |
| **Specific disease waiting period** | Listed procedures (cataract, hernia, gall bladder, knee replacement…) are covered only after N months (usually 24) | R03 |
| **Pre-existing disease (PED)** | A condition the person had before buying the policy. If **declared**, claims related to it are covered only after a PED waiting period (36 or 48 months, reduced to 36/24 by the 2024 reform) | R04 |
| **Moratorium** | After N months (60 since 2024, 96 before) of continuous cover, the insurer can no longer contest a claim on grounds of non-disclosure (except proven fraud) | R05 |
| **Non-disclosure** | The person had a condition before inception but did not declare it. Inside the moratorium this is a legitimate reason for review; outside it, it is not | R05 |
| **Permanent exclusion** | Treatments never covered by a product (e.g. cosmetic surgery; maternity on basic plans) | R06 |
| **Non-payable items** | Consumables such as gloves and masks, not paid unless the product covers them | R07 |
| **Room rent cap** | Maximum room rent per day, often 1% of SI; ICU cap often 2% | R08 |
| **Proportionate deduction** | If you stay in a room costlier than your cap, the insurer also scales down the *room-linked* charges (nursing, doctor fees, OT, other) by the ratio cap / actual rate. Pharmacy, implants, diagnostics and ICU are exempt | R08 |
| **Sub-limit** | A maximum payable for a specific procedure (e.g. ₹1,50,000 for knee replacement on Basic) | R09 |
| **Co-payment** | A fixed percentage of every admissible claim that the policyholder bears (e.g. 20% on senior plans) | R10 |
| **Package rate** | A pre-agreed bundled price for a procedure at a hospital; used to judge whether a bill is unusually high | Fraud |

**Rule versions.** Policy terms change over time. PRISM stores every product as **versioned rule sets**: each product has `v2023.1` (effective 2015-01-01) and `v2024.1` (effective 2024-04-01, the reform that shortened PED waiting and the moratorium). A claim is always judged by the version in force **on its admission date**, not on the day it is processed. Hand cases H-07 and H-08 (section 14) show the same member denied before the reform and paid after it.

---

## 3. Background: the machine-learning ideas

| Idea | What it means here |
|---|---|
| **Supervised classification** | The risk model learns from past members whose next-12-month cost is known, to predict a probability for members whose future is unknown |
| **Class imbalance** | Only 10% of members are "high-cost" by definition (top decile), so accuracy is meaningless: predicting "no" for everyone is 90% accurate |
| **PR-AUC** | Area under the precision–recall curve. The right headline metric for rare positives. A random model scores about the prevalence (≈0.10 here); higher is better |
| **ROC-AUC** | Probability that a random positive is ranked above a random negative. Reported, but optimistic under imbalance |
| **Calibration** | A predicted 30% should come true about 30% of the time. Raw tree-model scores are not calibrated; **isotonic regression**, fitted on a separate calibration year, maps raw scores to calibrated probabilities |
| **Brier score** | Mean squared error of predicted probabilities against 0/1 outcomes; lower is better and it rewards calibration |
| **Time split** | Train on earlier years, test on a later year, so the test imitates real use (predicting the future) |
| **Patient split** | Test members are never seen in training (an 80/20 split by a hash of the member ID), so the model cannot memorise individuals |
| **Data leakage** | Using information that would not be available at prediction time. PRISM's feature code only looks at events strictly before the index date; labels only at events after it |
| **XGBoost** | Gradient-boosted decision trees; strong on tabular data |
| **Stacking** | A meta-model that combines several models' predictions; PRISM ships it only if it beats XGBoost clearly |
| **SHAP** | Splits one prediction into additive contributions from each feature, so a reviewer sees *why* a member scored high |
| **Isolation Forest** | Unsupervised anomaly detector: unusual points are isolated by fewer random splits. Needs no fraud labels, which suits a domain where confirmed fraud labels are scarce |
| **Precision@k** | Of the k claims a team can actually review, what fraction are truly anomalous. PRISM sets k from analyst capacity (5% of volume) |
| **Noisy-OR** | A way to combine independent signals: combined = 1 − Π(1 − sᵢ). Any strong signal pushes the result high; weak signals add up |
| **Blind injection** | Plant known anomalies in the data with a separate script, hide the labels, then measure how many the detector finds |
| **Fairness check** | Compare the model's behaviour across groups (age band, sex): precision, recall, calibration, and each group's share of the outreach list against its share of truly high-cost members |

---

## 4. Architecture

### 4.1 Components

```mermaid
flowchart LR
    subgraph Browser
        UI[React web app<br/>4 role portals]
    end
    subgraph API[ASP.NET Core API  ·  .NET 10]
        CTRL[Controllers<br/>auth · RBAC · validation]
        CORE[Prism.Core<br/>rule engine · router<br/>state machine · care gaps · hash chain]
        WORKER[Claim worker<br/>DB-backed outbox]
        DB[(SQLite or<br/>PostgreSQL)]
    end
    subgraph ML[Python ML service  ·  FastAPI]
        RISK[Risk model<br/>XGBoost + isotonic + SHAP]
        FRAUD[Fraud model<br/>Isolation Forest + 6 rules]
    end
    REF[[data/reference<br/>policy versions · package rates<br/>care-gap rules]]

    UI -- JSON over HTTPS, JWT --> CTRL
    CTRL --> CORE
    CTRL --> DB
    WORKER --> CORE
    WORKER --> DB
    WORKER -- /v1/fraud/score --> FRAUD
    WORKER -- /v1/risk/score-batch --> RISK
    REF --> CORE
    REF --> ML
```

| Component | Responsibility | Why it is separate |
|---|---|---|
| **Web app** (`frontend/`) | Screens for each role; never makes decisions | Presentation only |
| **API** (`backend/src/Prism.Api`) | Authentication, authorisation, validation, persistence, workflow, audit | The system of record |
| **Prism.Core** (`backend/src/Prism.Core`) | Pure logic with no database or HTTP: rule engine, router, state machine, care-gap engine, hash chain | Pure functions are easy to test exhaustively (the 186-case golden set runs against this) |
| **ML service** (`ml-service/`) | Trains models offline; serves stateless scoring endpoints | Python has the ML libraries; keeping it stateless means the API owns all data |
| **Reference data** (`data/reference/`) | Policy rule versions, package rates, room rates, care-gap rules | One source of truth read by both Python and C#, so the two can never silently disagree |

### 4.2 Life of a claim (summary)

```mermaid
sequenceDiagram
    participant U as Policyholder / officer
    participant A as API
    participant W as Worker
    participant E as Rule engine (Core)
    participant M as ML service
    U->>A: POST claim (idempotency key)
    A->>A: validate, store as Received, audit, wake worker
    W->>E: policy active? documents complete?
    alt documents missing
        W->>A: AwaitingDocuments + notify member
        U->>A: upload documents (magic-byte check)
        A->>W: wake
    end
    W->>E: adjudicate (R01–R11, version by admission date)
    E-->>W: decision, payable, trace, line results
    W->>A: Adjudicated (+ audit)
    W->>M: fraud score (claim-side features only)
    M-->>W: combined score, rules hit, top features
    W->>E: route (claim-side signals only)
    alt review signal
        W->>A: FraudReview or SeniorReview
    else none
        W->>A: final state = rule decision, notify
    end
```

### 4.3 Technology choices

| Layer | Choice | Reason |
|---|---|---|
| Frontend | React 19, TypeScript, Vite, Tailwind CSS 4, Recharts | Typed UI, fast build, charts with tooltips and legends |
| API | ASP.NET Core on .NET 10, EF Core 10, ASP.NET Identity, JWT bearer auth, FluentValidation, Serilog | Mature, typed, strong security primitives; `decimal` arithmetic for money |
| Database | SQLite by default; PostgreSQL in Docker | Zero-setup development; production-grade database for deployment. Same model on both (a test builds the PostgreSQL schema) |
| ML | Python 3.12, pandas, scikit-learn, XGBoost, SHAP, FastAPI, Pydantic | Standard ML stack; Pydantic gives strict request contracts |
| Packaging | Docker Compose (postgres, ml, api, web), GitHub Actions CI | One command to run; tests on every push |

---

## 5. Data: where it comes from and how it is prepared

The pipeline is run with `python -m prism_ml.pipeline all`, which executes these steps in order:

| Step | Module | Output |
|---|---|---|
| `generate` | `synth/generate.py` | Synthea-format CSVs for 20,000 synthetic patients (2018-01-01 to 2026-11-30) |
| `ingest` | `data/ingest.py` | Clean tables with every cost re-priced to rupees |
| `layers` | `data/policies.py`, `data/claims.py` | One policy per member, PED declarations, itemised claims from 2023 onwards |
| `inject` | `fraud/inject.py` | Claims with planted anomalies; labels in a separate hidden folder |
| `risk` | `risk/train.py` | Trained, calibrated risk model + `evaluation/results/risk_results.*` |
| `fraud` | `fraud/train.py` | Trained fraud model and its threshold |
| `evaluate` | `fraud/evaluate.py` | `evaluation/results/fraud_results.*` (the only code that reads hidden labels) |
| `golden` | `adjudication/golden.py` | The 186-case golden claim set for the C# tests |
| `seed` | `data/seed.py` | A 3,000-member demo subset the API loads on first start |

### 5.1 Synthetic population (Synthea format)

[Synthea](https://github.com/synthetichealth/synthea) is the standard open-source synthetic patient generator, but it needs Java 11+ and models US payers and dollar costs. PRISM therefore includes its own generator that writes **the same CSV files and columns Synthea writes** (patients, organizations, conditions, encounters, observations, medications, procedures). Every later step reads Synthea format, so real Synthea output can be used instead by pointing `PRISM_SYNTHEA_DIR` at its `output/csv` folder.

The generator builds in a few documented dynamics so that the risk model has something real to learn:

- chronic conditions (type 2 diabetes, hypertension, hyperlipidaemia, coronary artery disease, CKD, COPD, asthma, obesity, knee osteoarthritis, heart failure, cancer) accumulate with age along logistic prevalence curves;
- a hidden **frailty** term drifts as a random walk, so last year predicts next year, but imperfectly;
- **adherence** drives both monitoring frequency and disease control, so overdue monitoring is *correlated* with later admissions (the care-gap hypothesis) without causing them deterministically;
- admission rates rise with a hidden severity score; elective and accidental admissions add noise unrelated to severity.

### 5.2 Re-pricing to rupees

Synthea's costs are US-style placeholders. `ingest.py` throws them away and re-prices every encounter from PRISM's **team-built** reference tables (Appendix C), multiplied by a city-tier factor (tier 1 ×1.30, tier 2 ×1.00, tier 3 ×0.80):

- inpatient / day-care: package base rate + (length of stay × general-ward room rate) + implant cost; the package is found from the procedure code, else the reason code, else "general medical admission";
- other encounters: a flat rate per encounter class + the cost of lab tests done;
- medications: number of dispenses × monthly cost of that drug.

These tables are illustrative, not actuarial, and not copied from any insurer or from the PM-JAY package master.

### 5.3 Policy layer

One individual policy per member (`data/policies.py`):

- product: **Senior Shield** for 70% of members with entry age ≥ 60; otherwise **Comprehensive** 35% / **Basic** 65%;
- sum insured: uniform over the product's options (Appendix B);
- inception: uniform between 2014-01-01 and 2025-06-30;
- 6% of policies lapse at a random date;
- PED: a chronic condition with onset before inception is **declared with probability 0.85**; the other 15% are undisclosed, which is what exercises the moratorium / non-disclosure rule.

### 5.4 Claims layer

Every inpatient or day-care encounter from 2023-01-01 becomes an itemised claim (`data/claims.py`). With P = package rate scaled by city tier:

| Line | Amount |
|---|---|
| ROOM_RENT | ward days × room rate for the chosen room category |
| ICU | ICU days × ICU rate |
| NURSING | length of stay × ₹400 |
| PROFESSIONAL_FEES | 30% of P (surgical/day care) or 12% (medical) |
| OT_CHARGES | 12% of P (surgical/day care only) |
| PHARMACY | 18% of P |
| CONSUMABLES | 4% of P |
| IMPLANTS | the package's implant cost |
| DIAGNOSTICS | 12% of P |
| OTHER | 20% of P (medical) or 6% (surgical/day care) |

Each percentage line is jittered ±10%. The **package benchmark** (the expected bill at package rate in a general ward) is stored with the claim and used by the fraud rule "billed amount far above package rate".

### 5.5 Blind anomaly injection

`fraud/inject.py` is treated as owned by a teammate who is **not** the fraud modeller. It plants five families of anomaly, each at low, medium and high intensity:

| Family | What it simulates |
|---|---|
| DUPLICATE | A claim resubmitted exactly, with a shifted date, or slightly changed |
| UPCODING | A claim rebilled under a costlier package, amounts inflated 0–60% |
| PHANTOM | A reimbursement claim for an admission that never happened, submitted late |
| PROVIDER_SPIKE | A hospital submits a burst of extra claims in one month |
| UNBUNDLING | One procedure split into several professional-fee / OT lines |

After injection every claim is renumbered in submission order so IDs reveal nothing. The labels go to `data/generated/hidden_labels/`, which only `fraud/evaluate.py` reads; a test checks that no fraud-model module references that folder.

### 5.6 Demo seed

The full 20,000-member population is used for training. The app only needs enough members to demonstrate the workflow, so `seed` exports a random subset: **3,000 members, 3,000 policies, 1,717 PED declarations, 118 hospitals, 1,136 claims (8,484 bill lines), 22,994 encounters, 45,076 observations, 8,621 medication records**, with three years of clinical history. Injection labels are never exported.

---

## 6. The claims pipeline

### 6.1 Claim states

```mermaid
stateDiagram-v2
    [*] --> Received
    Received --> Ineligible: no active policy (2.1)
    Received --> AwaitingDocuments: mandatory document missing
    Received --> Adjudicated: rules applied
    AwaitingDocuments --> Received: documents uploaded
    AwaitingDocuments --> ClosedIncomplete: timeout (30 days)
    Adjudicated --> FraudReview
    Adjudicated --> SeniorReview
    Adjudicated --> Approved
    Adjudicated --> PartiallyApproved
    Adjudicated --> Denied
    FraudReview --> Approved
    FraudReview --> PartiallyApproved
    FraudReview --> Denied
    SeniorReview --> Approved
    SeniorReview --> PartiallyApproved
    SeniorReview --> Denied
```

The allowed transitions are a table in `ClaimStateMachine`; any other move throws. The final states (Approved, PartiallyApproved, Denied, Ineligible, ClosedIncomplete) have no exits. The claim's `State` column is an optimistic **concurrency token**, so two reviewers deciding the same claim at once cannot both succeed: the second gets HTTP 409 "the claim changed while you were deciding".

### 6.2 Intake

Claims arrive two ways:

- **Policyholder portal** (`POST /api/me/claims`): reimbursement claims only; documents are uploaded afterwards.
- **Cashless intake** (`POST /api/claims/intake`): a claims officer keys in a request from a **network** hospital, ticking the documents received.

Every submission carries an **idempotency key**. A retried or double-clicked submission returns the original claim instead of creating a second one. Validation (FluentValidation) checks the package code, item categories, quantities and prices, that discharge ≥ admission, and that admission is not in the future.

**Required documents** (from `policy_products.json`):

| Claim type | Documents |
|---|---|
| Cashless | Pre-authorisation form, discharge summary, final bill, investigation reports, ID proof |
| Reimbursement | Claim form, discharge summary, final bill, payment receipts, investigation reports, ID proof, cancelled cheque |

Uploads accept PDF, JPG and PNG up to 10 MB. The server checks the file's **magic bytes** (its real content type), not just its name, so a text file renamed `.pdf` is rejected.

### 6.3 The rule engine (R01–R11)

`AdjudicationEngine.Adjudicate` is a pure function: given the policy snapshot, declared PEDs, the claim, its bill lines, any prior conditions, and the amount already paid this policy year, it returns a decision, amounts, per-line results and a **trace** of every rule with its clause, outcome (`PASS`, `FAIL`, `APPLIED`, `FLAG`, `NOT_APPLICABLE`, `SKIPPED`), a plain-language detail, and the running amount before and after.

The rule set used is the product version **in force on the admission date**. Money is `decimal` and every rounding is to 2 decimals, **half away from zero**.

| # | Rule | Clause | Logic | On failure |
|---|---|---|---|---|
| R01 | Eligibility | 2.1 | inception ≤ admission and (no lapse or admission < lapse date) | **INELIGIBLE**, payable 0 |
| R02 | Initial waiting | 4.1 | admission < inception + `INITIAL_WAITING_DAYS` and **not** an accident → fail | **DENIED** |
| R03 | Specific waiting | 4.2 | package is a listed procedure and completed months < `SPECIFIC_WAITING_MONTHS` → fail | **DENIED** |
| R04 | PED waiting | 4.3 | diagnosis is related to a **declared** PED and months < `PED_WAITING_MONTHS` → fail | **DENIED** |
| R05 | Moratorium / non-disclosure | 4.4 | a related condition began before inception but was **not declared**: if months ≥ `MORATORIUM_MONTHS` the claim cannot be contested (PASS); otherwise **FLAG** a rule conflict (amount still computed) | Conflict → senior review |
| R06 | Exclusions | 5.1 | package in `EXCLUDED_PACKAGES` → fail | **DENIED** |
| R07 | Non-payables | 6.2 | if `CONSUMABLES_COVERED` is false, every CONSUMABLES line → 0 | Deduction |
| R08-ROOM | Room cap & proportionate deduction | 3.2, 3.3 | cap = SI × `ROOM_RENT_CAP_PCT` / 100. If room rate > cap: room line = cap × days; if `PROPORTIONATE_DEDUCTION`, each NURSING, PROFESSIONAL_FEES, OT_CHARGES, OTHER line × (cap / room rate). ICU, pharmacy, consumables, implants, diagnostics exempt | Deduction |
| R08-ICU | ICU cap | 3.2 | ICU cap = SI × `ICU_CAP_PCT` / 100; any ICU line above it → cap × days | Deduction |
| R09 | Sub-limit | 3.4 | if `SUBLIMIT:<package>` exists and admissible > it → admissible = sub-limit | Deduction |
| R10 | Co-payment | 7.1 | co-pay % = `COPAY_PCT_ENTRY_AGE_61` if entry age ≥ 61, else `COPAY_PCT`; co-pay = admissible × % | Deduction |
| R11 | Sum insured balance | 8.1 | balance = SI − amount already paid on finalised claims admitted in the same policy year; payable = min(payable, balance) | Deduction; if payable ≤ 0 → **DENIED** (8.1) |

**Decision**: payable = claimed → APPROVED; 0 < payable < claimed → PARTIALLY_APPROVED; payable ≤ 0 → DENIED. When a gate rule fails (R01–R04, R06), evaluation stops, every remaining rule is recorded as `SKIPPED`, and the denial cites the clause.

"Related" (for R04 and R05) is defined in `policy_products.json` under `pedRelated`: for example, hypertension and coronary artery disease are related to a stroke or heart-attack diagnosis.

The proportionate-deduction formula is **line amount × cap / room rate**. This was chosen deliberately over "× (1 − excess ratio)": both give the same answer, but the first is the form written in the policy wording, so a reviewer can check it with a calculator.

### 6.4 Fraud screening

After adjudication the worker builds a **claim-side** context and calls the ML service (section 10). The context uses only information available before the claim is decided:

- the claim and its lines: amount vs package benchmark, number of lines, length of stay vs typical, days from discharge to submission, days since inception, pharmacy and diagnostics shares, number of professional-fee and OT lines;
- earlier claims of the same member: exact duplicates (same provider, package, amount within ₹0.50, admission within 1 day), near duplicates (same package within 7 days, amount within 10%), claims in the previous 90 days;
- the hospital's trailing 30 days: claim count, mean amount, share of high-value packages (base rate ≥ ₹1,00,000), each compared with its **peer group** (same specialty and city tier) as a z-score.

The response contains the anomaly percentile, the rule score, the **combined score**, any rules triggered, and the top features that made the claim unusual (from SHAP on the Isolation Forest).

### 6.5 Routing

`ClaimRouter.Route` is a pure function over the `RoutingInput` record. It checks, in order:

1. policy inactive → **Ineligible**;
2. documents incomplete → **AwaitingDocuments**;
3. exact duplicate of a claim already paid → **FraudReview**;
4. a hard fraud rule triggered → **FraudReview**;
5. no fraud score yet (ML service down) → stay **Adjudicated** and retry; *never auto-approve without a fraud score*;
6. combined score ≥ fraud threshold (setting, default 0.8619) → **FraudReview**;
7. claimed amount > senior-review threshold (setting, default ₹2,00,000) → **SeniorReview**;
8. rule conflict (R05 flag) → **SeniorReview**;
9. otherwise → the rule engine's decision becomes final (**auto-decision**).

**A fraud score never denies a claim.** It can only send the claim to a person. Denials come only from a documented policy rule (with its clause) or from a human reviewer who must cite a clause.

### 6.6 Human review

Reviewers decide from the claim page. The API enforces:

- a **fraud analyst** can decide only claims in FraudReview; a **claims officer** only claims in SeniorReview; an **admin** either;
- a reason of at least 10 characters is required (it is shown to the policyholder);
- **APPROVED** pays the rule-computed amount (impossible if that is 0);
- **PARTIALLY_APPROVED** needs an amount between 0 and the rule-computed amount: a reviewer can lower the payout but never raise it above what the policy allows;
- **DENIED** must cite a policy clause.

Each decision records whether it **overrides** the engine (different decision or amount). The workflow metrics count overrides.

### 6.7 Reliability

- **Outbox worker.** The claim's own state is the work queue: `Received` claims are adjudicated; `Adjudicated` claims whose retry time has come are scored and routed; `AwaitingDocuments` claims older than the timeout are closed. Claims are processed in submission order, so sum-insured balances accumulate in the right order.
- **Wake-up signal.** Submissions and uploads wake the worker immediately; the 5-second poll remains as a fallback.
- **ML outage.** If scoring fails, the claim stays `Adjudicated` with exponential back-off (10 s × 2ⁿ, capped at 10 minutes). A test simulates the outage and checks that the claim is neither auto-approved nor paid twice when the service returns.
- **Transactions.** Each state change, its result rows and its audit entry are written in one database transaction.

### 6.8 Notifications

The member is notified when documents are needed, when a claim goes under review, when it is decided (with the payable amount or the denial clause), when it is closed for missing documents, and when a reviewer approves a preventive reminder.

---

## 7. The preventive-care pipeline

### 7.1 Prediction target

For a member at an **index date**, the label is 1 if their total healthcare cost in the following 365 days is in the **top 10%** of all members at that index date. A secondary target, "any hospital admission in the next 12 months", is reported as a robustness check.

### 7.2 Features (29)

All computed from the 365 days **before** the index date; chronic flags use onset dates strictly before it.

| Group | Features |
|---|---|
| Demographics | age, sex |
| Chronic conditions | count, plus flags for T2 diabetes, hypertension, hyperlipidaemia, coronary artery disease, CKD, COPD, asthma, obesity, knee osteoarthritis, heart failure, cancer |
| Utilisation (12 months) | ambulatory, wellness, outpatient/lab, emergency, urgent-care and inpatient encounter counts; inpatient days; total cost |
| Treatment | distinct chronic medications |
| Latest results | HbA1c, systolic BP, eGFR |
| Monitoring | months since last HbA1c, months since last BP, HbA1c tests in 12 months |

The **same** `build_features` function is used for training and for live scoring, so the two cannot drift apart.

### 7.3 Data split

| Set | Index dates | Members | Rows |
|---|---|---|---|
| Train | 2021-01-01, 2022-01-01, 2023-01-01 | 80% (hash of member ID) | 47,961 |
| Calibration | 2024-01-01 | same 80% | 15,987 |
| Test | 2025-01-01 | the held-out 20% | 4,013 |

Test members were never seen in training, and the test year is after every training year.

### 7.4 Models and selection

Five scorers are compared on the test set:

1. **Heuristic**: last year's cost (what an insurer could do with no model);
2. **Logistic regression** (scaled features);
3. **Random forest**;
4. **XGBoost**, tuned with 3-fold cross-validation **grouped by member** on training data;
5. **Stacking**: logistic regression on out-of-fold predictions of 2–4.

The rule, fixed before looking at test results: **ship stacking only if it beats XGBoost's PR-AUC by at least 0.01**; otherwise ship the simpler XGBoost. Stacking came out 0.0044 *below* XGBoost, so **XGBoost shipped**.

### 7.5 Calibration and bands

The shipped model's raw scores are calibrated with **isotonic regression** fitted on the 2024 calibration year. Calibrated probabilities are bounded to **[0.001, 0.99]**: an unbounded isotonic fit assigned exactly 1.0 to its top block, which a finite calibration year cannot justify. Calibration brought the Brier score from 0.187 to 0.073.

| Band | Calibrated probability |
|---|---|
| Low | < 0.10 |
| Medium | 0.10 – 0.30 |
| High | ≥ 0.30 |

### 7.6 Explanations

For each scored member the service returns the top five SHAP contributions (TreeExplainer on the XGBoost model, in log-odds space), each with a readable label and the member's value, for example "Has malignant neoplastic disease", "Healthcare cost, past 12 months (INR)", "Age". The admin member page shows them as a diverging bar chart: red raises the score, blue lowers it.

### 7.7 Care gaps

Care gaps are found by **rules**, not by the model, so they are transparent and clinically reviewable. Rule set `cg-2026.1`:

| Rule | Condition | Test | Due every | Source cited |
|---|---|---|---|---|
| CG-DM-HBA1C | Type 2 diabetes | HbA1c | 6 months | ADA Standards of Care, Section 6 |
| CG-DM-KIDNEY | Type 2 diabetes | eGFR | 12 months | ADA Standards of Care, Section 11 |
| CG-HTN-BP | Hypertension | Blood pressure | 3 months | India Hypertension Control Initiative protocol |
| CG-CKD-EGFR | CKD stage 3 | eGFR | 12 months | KDIGO CKD guideline |

A gap is open when the last result is older than the interval (or there is none). The engine only flags **monitoring** gaps; it never recommends treatment. The rule file notes that each rule must be clinically validated before real use.

### 7.8 Outreach

- **Consent first.** Only members who granted `PREVENTIVE_OUTREACH` consent get an outreach task (purpose limitation under the DPDP Act, 2023). Consent is re-checked when a reviewer approves, and withdrawing consent deletes any pending task at once.
- **Priority** = number of open gaps × calibrated risk probability, so a member with several overdue tests *and* high risk comes first.
- **Human review.** An admin (standing in for a care-management reviewer) approves or rejects each task. Only on approval does the member get a notification and see the reminder: test names and last dates, with "this is not medical advice". The member never sees a risk score.
- **Dynamic re-scoring.** When a member's new claim is finalised, the worker re-scores that member (setting `Risk.RescoreOnNewAdmission`), so the risk view reflects the new admission.

---

## 8. The hard wall between the two pipelines

The wall is enforced in four independent ways, so one mistake cannot breach it:

| Layer | Enforcement |
|---|---|
| **Routing contract** (C#) | `RoutingInput` carries claim-side signals only. `RoutingContractTests` uses reflection to fail if any property name contains `risk`, `health`, `band`, `caregap`, `gap`, `clinical`, `condition`, `hba1c`, `chronic` or `probability` |
| **Fraud contract** (Python) | `FraudScoreRequest` is a strict Pydantic model (extra fields forbidden) with no member-health field; `test_contract.py` checks this and that no fraud module imports the risk model or reads hidden labels |
| **Code paths** | `ClaimProcessor` never reads `RiskAssessments`, `CareGaps`, conditions or observations |
| **Data minimisation by role** | Claims officers and fraud analysts cannot call risk, outreach or clinical endpoints (HTTP 403, covered by the RBAC test matrix); the member-detail endpoint returns risk and clinical data to admins only |

Why it matters: the alternative, using predicted illness to deny or price claims, would turn a preventive tool into discrimination against the sick, and would conflict with the duty to settle claims on the policy terms alone.

---

## 9. Backend implementation

### 9.1 Projects

```
backend/
├── Prism.slnx
├── src/
│   ├── Prism.Core/          pure logic, no I/O
│   │   ├── Policy/Catalog.cs              rule sets, versions, packages, PED relations
│   │   ├── Adjudication/AdjudicationEngine.cs   R01–R11, trace, clause titles
│   │   ├── Workflow/ClaimWorkflow.cs      states, transitions, RoutingInput, ClaimRouter
│   │   ├── CareGaps/CareGapEngine.cs      gap rules, priority
│   │   └── Audit/HashChain.cs             SHA-256 chain compute + verify
│   └── Prism.Api/
│       ├── Program.cs                     DI, DB provider switch, auth, rate limit, CORS, OpenAPI
│       ├── Data/                          entities, DbContext, CSV seeder
│       ├── Services/                      ClaimProcessor, ClaimIntake, ClaimWorker, MemberPipeline,
│       │                                  MlClient, TokenService, Settings/Audit/Notification services
│       └── Controllers/                   Auth, Me, Reference, Claims, Fraud, Members, Risk, Outreach, Admin, Health
└── tests/Prism.Tests/
    ├── Core/GoldenClaimTests.cs           186 golden cases
    ├── Core/WorkflowTests.cs              routing contract, routes, state machine, care gaps, hash chain
    ├── Api/ApiTests.cs                    end-to-end API flows with a stub ML service
    └── Api/PostgresSchemaTests.cs         the model builds correctly for PostgreSQL
```

### 9.2 Data model (main tables)

| Area | Tables |
|---|---|
| Identity | ASP.NET Identity users/roles, `RefreshTokens` (hashed) |
| Reference | `PolicyVersions`, `PolicyRules`, `PackageRates`, `Settings` |
| Members | `Members`, `Policies`, `PedDeclarations`, `Consents`, `Providers` |
| Clinical (preventive side only) | `Encounters`, `Conditions`, `Observations`, `Medications`, `RiskAssessments`, `CareGaps`, `OutreachTasks` |
| Claims | `Claims`, `ClaimItems`, `ClaimStateHistory`, `AdjudicationResults`, `RuleTraces`, `FraudScores`, `ClaimDecisions`, `Documents` |
| Cross-cutting | `AuditLog`, `Notifications`, `ModelVersions` |

Money is `decimal` in code. On SQLite it is stored as an integer number of **paise** (SQLite has no exact decimal type); on PostgreSQL as `numeric(18,2)`. Timestamps are UTC (`timestamptz` on PostgreSQL, UTC ticks on SQLite). The policy rule configuration is loaded from `policy_products.json` into the database on first start; the admin "Policy rules" page reads it from there.

Every risk assessment stores the model version and a **feature snapshot hash**, and every fraud score stores the model version and the threshold in force, so any past decision can be traced to the exact model that produced it.

### 9.3 Audit log

Every significant action appends a row: `Seq, At, Actor, Action, EntityType, EntityId, Payload, PrevHash, Hash`, where

```
Hash = SHA-256( canonical(Seq, At, Actor, Action, EntityType, EntityId, Payload, PrevHash) )
```

and `PrevHash` is the previous row's hash (a fixed genesis value for row 1). Editing or deleting any row breaks every later hash; `GET /api/admin/audit/verify` walks the chain and reports the first broken row. `Seq` is the primary key, so two concurrent writers cannot fork the chain: the loser of a key collision retries on the new tail.

Logged actions include logins and failed logins, claim submission, adjudication, routing, decisions, document uploads, consent changes, outreach approvals and rejections, setting changes and user creation.

### 9.4 Security

| Control | Implementation |
|---|---|
| Authentication | ASP.NET Identity passwords (≥ 8 characters with upper case, lower case, a digit and a symbol); JWT access tokens (30 minutes, HMAC-SHA256, key ≥ 32 characters required at start-up) |
| Sessions | Refresh tokens (7 days) stored hashed and **rotated** on every use; re-use of an already-used token revokes all of that user's sessions (theft response) |
| Brute force | Account lockout after 5 failures for 10 minutes; login rate limit 10 per minute per IP |
| Authorisation | Role-based on every controller (four roles); policyholder endpoints filter every query by the member ID in the token (row-level security, tested) |
| Input | FluentValidation on claim submission; upload type checked by magic bytes; 10 MB limit |
| Headers | `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`; CORS limited to the web origin |
| Dependencies | No known vulnerable packages (`dotnet` NU1903 clean, `npm audit` clean at time of writing) |

### 9.5 Settings (changeable by admin, audited)

| Key | Default | Meaning |
|---|---|---|
| `Fraud.Threshold` | 0.8619 | Combined score at or above which a claim goes to fraud review |
| `Routing.SeniorReviewValueThreshold` | 200000 | Claims above this amount go to senior review |
| `Documents.TimeoutDays` | 30 | Days before an incomplete claim is closed |
| `Risk.RescoreOnNewAdmission` | true | Re-score a member when their new claim is finalised |

---

## 10. The ML service

`ml-service/prism_ml/api/main.py` (FastAPI) loads both trained models at start-up and is **stateless**: it stores nothing, and the API owns all data.

| Endpoint | Purpose |
|---|---|
| `GET /health` | Status and loaded model versions |
| `GET /v1/models` | Model metadata: version, features, bands, test metrics, calibration curve, fraud threshold |
| `POST /v1/risk/score` | Score one member from their history |
| `POST /v1/risk/score-batch` | Score up to 500 members |
| `POST /v1/fraud/score` | Score one claim from claim-side context |

### 10.1 Fraud model

- **Training data**: claims admitted before **2025-07-01** (4,515 claims); later claims are the evaluation period.
- **Features (16)**: amount / package benchmark, log amount, number of lines, LOS / typical, days to submit, days since inception, pharmacy share, diagnostics share, professional-fee lines, OT lines, exact duplicates, near duplicates, member claims in 90 days, provider volume z, provider mean-amount z, provider high-value-share z.
- **Isolation Forest**: 300 trees, up to 512 samples per tree. A claim's anomaly score is converted to its **percentile** among training claims.
- **Anomaly strength** = (max(0, percentile − 0.5) / 0.5)², so only the upper half counts: the 90th percentile gives 0.64 and the 99th gives 0.96.
- **Six rules**, each with a weight:

| Rule | Weight | Fires when |
|---|---|---|
| F-DUP-EXACT (hard) | 0.95 | Exact duplicate of an earlier claim |
| F-DUP-NEAR | 0.60 | Same member and package within 7 days, amount within 10% |
| F-AMT-PKG | 0.60 | Billed amount > 1.5 × package benchmark |
| F-DX-MISMATCH | 0.50 | Package not consistent with the diagnosis |
| F-UNBUNDLE | 0.60 | Several professional-fee or OT lines for one admission |
| F-PROV-SPIKE | 0.40 | Provider's 30-day volume > 3 SD above its peer group |

- **Rule score** = noisy-OR of triggered weights; **combined score** = 1 − (1 − anomaly strength) × (1 − rule score).
- **Threshold** = the combined-score quantile that flags **5%** of training-period claims, i.e. set from analyst capacity, not chosen by eye: **0.8619**.
- **Explanation**: SHAP on the forest; features that shortened the isolation path (made the claim easier to isolate) are reported as the top contributors.

---

## 11. The web application

React single-page app; the API is reached at `/api` (proxied by Vite in development and by nginx in Docker). Access tokens are refreshed automatically once on a 401.

| Role | Pages |
|---|---|
| Policyholder | **My policy** (sum insured, balance meter, plain-language policy terms, declared conditions) · **My claims** · **Claim detail** (status, clause-by-clause trace, bill lines with allowed amount and reason for each deduction, documents with upload, history) · **New claim** · **Reminders** · **Notifications** · **Consents** |
| Claims officer | **Claims queue** (filter by state, search) · **Claim detail** with decision form for senior review · **Cashless intake** · **Members** (no risk data) · **Workflow metrics** (STP rate, latency, claims by status) |
| Fraud analyst | **Fraud queue** (hard rules first, then by score) · claim detail with **fraud panel** (score, threshold, rules hit, feature contributions) and decision form · **Score summary** (histogram with threshold line; rule frequency) · **Provider analytics** (peer z-scores) |
| Admin | **Overview** · **Risk dashboard** (band counts, probability histogram, bands by age group, top-risk members with main drivers) · **Member detail** (risk, SHAP chart, care gaps, clinical summary, consents, score history, re-score) · **Outreach review** · **Settings** · **Policy rules** (every version and the package table) · **Models** (metrics, calibration chart, registry) · **Audit log** with chain verification · **Users** |

Claim pages refresh automatically while a claim is being processed. Charts use one consistent colour-blind-safe palette, every chart has hover tooltips, multi-series charts have a legend, and status badges always carry a text label and an icon, never colour alone.

---

## 12. Testing and evaluation method

### 12.1 Adjudication: differential testing

Two independent implementations of the same policy wording:

- the **C# engine** (`Prism.Core`), which the app uses;
- a **Python oracle** (`prism_ml/adjudication/oracle.py`), written separately from the wording.

`golden.py` generates **186 golden claims** covering 18 categories (room-rent proportionate 21, sub-limit 17, clean approve 16, non-payables 15, co-pay 13, specific waiting 12, sum-insured balance 11, PED version change 10, ICU cap 10, ineligible 10, initial waiting 8, PED waiting 8, non-disclosure conflict 7, moratorium 6, exclusion 6, combined 6, accident exemption 5, SI exhausted 5). Ten of them (H-01 to H-10, section 14) were **computed by hand** from the wording; the oracle must reproduce those, and the C# engine must reproduce every case: decision, payable amount to the paisa, rule version, conflict flag, denial clause and the set of rules that fired. Decision mix: 107 partially approved, 38 denied, 31 approved, 10 ineligible.

### 12.2 Risk model

Test-set PR-AUC (headline), ROC-AUC, Brier, a calibration table by decile, precision and recall at each band threshold, the robustness target, and fairness tables by **age band** (0–17, 18–39, 40–59, 60+) and **sex**, covering prevalence, recall and precision at the High band, mean predicted vs observed, and each group's share of the outreach list vs its share of truly high-cost members.

### 12.3 Fraud model

Blind injection (section 5.5). In the evaluation period (claims from 2025-07-01: 2,909 claims, 112 injected anomalies), three scorers are compared at **k = 5% of volume = 145**: rules only, Isolation Forest only, and combined. Reported: precision@k, recall overall and per family and intensity, false-positive rate, weekly-queue precision, and precision/recall at the routing threshold.

### 12.4 Workflow

- **Straight-through processing (STP)** = automatic final decisions ÷ all routed claims (decided automatically, decided by a reviewer, or waiting in a review queue).
- **Decision latency** = time from submission to the routed state, measured end to end with `evaluation/scripts/measure_latency.py`.

### 12.5 Automated test suites

| Suite | Count | Covers |
|---|---|---|
| .NET (`dotnet test`) | 239 | 186 golden claims; routing contract and every route; state-machine transitions; care-gap rules and priority; hash-chain tamper detection; RBAC matrix (401/403/200 by role); idempotent resubmission; row-level security; ML outage (no auto-approve, no double pay); high anomaly score goes to a human, not a denial; documents wait/resume and magic-byte rejection; refresh-token rotation and reuse rejection; STP denominator; PostgreSQL schema (numeric money, timestamptz) |
| Python (`pytest`) | 21 | Oracle vs hand cases; fraud-request contract has no risk fields; fraud modules never touch the risk model or hidden labels; feature leakage windows; API end to end with trained models |
| Frontend | build | TypeScript type check and production build |

All three run in GitHub Actions on every push; CI trains small models (5,000 patients) so the Python API tests run too.

---

## 13. Results

All results are on **synthetic** data. They show the system behaves as designed; they are not evidence of real-world performance.

### 13.1 Adjudication

The C# engine and the Python oracle agree on **all 186 golden claims**, including the 10 hand-computed cases.

### 13.2 Risk model (test year 2025, 4,013 unseen members, prevalence 0.100)

| Model | PR-AUC | ROC-AUC |
|---|---|---|
| Heuristic: last year's cost | 0.230 | 0.679 |
| Logistic regression | 0.418 | 0.744 |
| Random forest | 0.379 | 0.748 |
| **XGBoost (shipped)** | **0.421** | 0.745 |
| Stacking | 0.416 | 0.752 |

- Calibrated Brier score **0.0729** (0.1869 before calibration).
- **High band** (≥ 0.30): 253 members flagged, precision **0.486**, recall 0.305.
- **Medium or above** (≥ 0.10): 960 flagged, precision 0.237, recall 0.563.
- Calibration: in the nine lower deciles predicted and observed rates differ by at most 2.4 percentage points (most by about 1); the top decile predicts 0.42 against 0.38 observed, i.e. slightly over-confident at the top.
- Robustness target (any admission): XGBoost PR-AUC 0.183 vs logistic regression 0.172 (prevalence 0.091).

**Reading these honestly.** XGBoost is only marginally better than logistic regression (0.421 vs 0.418), and the simpler model would be a defensible choice. Both nearly double the last-year-cost heuristic, which is the real comparison: the model adds value over what an insurer can do without one.

**Fairness.**

| Age band | Share of outreach list (High band) | Share of truly high-cost members | Precision@High | Recall@High |
|---|---|---|---|---|
| 0–17 | 0.0% | 2.2% | — | 0.00 |
| 18–39 | 1.0% | 20.4% | 1.00 | 0.05 |
| 40–59 | 15.5% | 27.5% | 0.71 | 0.22 |
| 60+ | **83.5%** | 49.9% | 0.44 | 0.47 |

The model is well calibrated within each age band (mean predicted ≈ observed), but the High-band list is dominated by members aged 60+. Younger high-cost members are mostly missed: their costs come from acute, less predictable events. By sex the picture is balanced (women 52% of the list vs 55% of high-cost members). **Implication:** if outreach were limited to the High band, younger members would be under-served; section 17 lists remedies.

### 13.3 Fraud screening (2,909 evaluation claims, 112 injected, k = 145)

| Scorer | Precision@145 | Recall | False-positive rate |
|---|---|---|---|
| Rules only | 0.248 | 0.321 | 0.039 |
| Isolation Forest only | 0.393 | 0.509 | 0.032 |
| **Combined** | **0.400** | **0.518** | **0.031** |

Recall by family (combined): duplicates **1.00**, unbundling **1.00**, phantom admissions 0.26, upcoding 0.04, provider spikes 0.00. By intensity: high 0.71, medium 0.38, low 0.50.

At the routing threshold (0.8619) the evaluation period flags 177 claims (6.1%), precision 0.33, recall 0.52. The share is slightly above the 5% design capacity, the expected drift between training and later periods.

**Reading these honestly.** The detector is strong where an anomaly changes the *shape* of a claim (duplicates, extra lines) and weak where it only changes the *label* on a plausible-looking claim (upcoding to a costlier package within normal amounts). Provider spikes are invisible at single-claim level in the test period (only one low-intensity spike fell there) and are better caught by the **provider analytics** view, which compares each hospital's monthly volume with its peers.

### 13.4 Workflow (seed run: 1,136 claims processed on first start)

| Outcome | Claims |
|---|---|
| Approved | 237 |
| Partially approved | 568 |
| Denied (policy rule) | 107 |
| Ineligible | 41 |
| Fraud review | 82 |
| Senior review | 39 |
| Closed, documents not received | 59 |
| Awaiting documents | 3 |

- **STP rate 88.7%**: 953 of 1,074 routed claims decided automatically.
- **Decision latency** for a complete cashless claim (n = 50): **p50 0.12 s, p95 0.33 s, max 0.75 s**, against the proposal's one-hour cashless target. (The workflow page shows about 100–130 s for the *seed* claims: those 1,136 claims are loaded in one batch and queue behind each other, so that figure measures backlog, not per-claim processing.)
- **Audit**: hash chain verified intact over every row.

### 13.5 Preventive pipeline (3,000 demo members, scored at the demo date)

201 members in the High band, 568 in Medium; 569 open care gaps; 345 outreach tasks created for consenting members with gaps (about 75% of seeded members have outreach consent).

---

## 14. Worked examples: the ten hand-computed claims

These are the cases computed by hand from the policy wording (Appendix A) before the engine was trusted. Rupee amounts use Indian digit grouping. Use them to practise: cover the "Working" column and compute it yourself.

| Case | Situation | Working | Result |
|---|---|---|---|
| **H-01** | Basic, SI ₹3,00,000, entry age 40. Pneumonia, 4 days in a private room at ₹5,000/day. Bill ₹44,700 (room 20,000; nursing 1,600; fees 4,200; pharmacy 6,300; consumables 1,400; diagnostics 4,200; other 7,000) | Consumables 1,400 → 0 (6.2). Room cap 1% of 3,00,000 = 3,000 < 5,000, ratio 0.6 (3.2, 3.3). Room 3,000 × 4 = 12,000; nursing 1,600 × 0.6 = 960; fees 4,200 × 0.6 = 2,520; other 7,000 × 0.6 = 4,200; pharmacy 6,300 and diagnostics 4,200 exempt. Admissible 30,180. No co-pay | **Partially approved ₹30,180** (BASIC-v2024.1) |
| **H-02** | Same bill on Comprehensive, SI ₹5,00,000 | No room cap, consumables covered, no co-pay | **Approved ₹44,700** in full |
| **H-03** | Senior Shield, SI ₹5,00,000, entry age 65. Cataract day care, 74 months after inception. Bill ₹32,600 | 74 ≥ 24 months specific waiting (4.2). Consumables → 0: 31,400. Sub-limit 50,000 not reached. Co-pay 20% = 6,280 (7.1) | **Partially approved ₹25,120** |
| **H-04** | Basic, SI ₹3,00,000, entry age 58. Total knee replacement, bill ₹2,21,600, room at the cap | Room 3,000 = cap, no deduction. Consumables → 0: 2,14,400. Sub-limit ₹1,50,000 (3.4). Entry age 58 → no co-pay | **Partially approved ₹1,50,000** |
| **H-05** | Basic. Illness admission 19 days after inception | 30-day initial waiting period, not an accident (4.1) | **Denied, clause 4.1** |
| **H-06** | Comprehensive. Accidental fracture 19 days after inception, bill ₹78,500 | Accident: initial waiting does not apply. No cap, consumables covered | **Approved ₹78,500** |
| **H-07** | Basic, SI ₹3,00,000. Declared hypertension. Stroke on 10 Mar 2024, inception 15 Jan 2021 | Version in force on 10 Mar 2024 is **BASIC-v2023.1** (PED waiting 48 months). 37 completed months < 48 (4.3) | **Denied, clause 4.3** |
| **H-08** | Same member, stroke 38 months after inception, **after** 1 Apr 2024. Bill ₹84,100 with 2 ICU days at ₹9,000 | Version **BASIC-v2024.1** (PED waiting 36) → 38 ≥ 36 passes. Room 1,500 ≤ 3,000. ICU cap 2% = 6,000 < 9,000 → ICU 6,000 × 2 = 12,000 (3.2). Consumables → 0. Admissible 74,900 | **Partially approved ₹74,900** |
| **H-09** | Comprehensive, SI ₹5,00,000, ₹4,80,000 already paid this policy year. Bill ₹44,700 | Admissible 44,700, but balance = 5,00,000 − 4,80,000 = 20,000 (8.1) | **Partially approved ₹20,000** |
| **H-10** | Basic, SI ₹5,00,000. Heart attack 43 months after inception (2022). Coronary artery disease began in 2019 and was **not declared** | Undisclosed related condition before inception, 43 < 60-month moratorium → **rule conflict** flagged (4.4); amount still computed: bill 67,100, consumables → 0, room 2,500 ≤ 5,000, ICU 9,000 ≤ 10,000 → 64,700 | **Partially approved ₹64,700 with conflict → routed to senior review** |

H-07 and H-08 together show **rule versioning**: the same member, the same kind of claim, a different outcome only because the 2024 reform was in force on the second admission date. H-10 shows that the engine does not deny for non-disclosure by itself: it computes the amount and hands the judgement to a person.

---

## 15. Running and configuring the project

### 15.1 Local

```bash
# ML service
cd ml-service
python -m venv .venv && .venv/Scripts/activate        # macOS/Linux: source .venv/bin/activate
pip install -r requirements.txt
python -m prism_ml.pipeline all                       # data + models + results + golden set + seed
uvicorn prism_ml.api.main:app --port 8000

# API
cd backend/src/Prism.Api
dotnet run                                            # http://localhost:5080, Swagger at /swagger

# Web
cd frontend && npm install && npm run dev             # http://localhost:5173
```

On first start the API creates the database, loads policy versions and settings, seeds the 3,000-member demo set and the demo users, and the worker then adjudicates, scores and routes every seeded claim, scores every member, builds care gaps and the outreach queue.

### 15.2 Docker

`docker compose up --build`, then open http://localhost:8080. The services are `postgres`, `ml` (runs the pipeline on first start, then serves), `api` (PostgreSQL provider, waits for `ml` to be healthy) and `web` (nginx serving the built app and proxying `/api`).

### 15.3 Configuration (environment variables override `appsettings.json`)

| Setting | Default | Notes |
|---|---|---|
| `Database__Provider` | `Sqlite` | `Postgres` to use `ConnectionStrings__Postgres` |
| `Jwt__Key` | (dev key in Development only) | Required, ≥ 32 characters |
| `Ml__BaseUrl` | `http://127.0.0.1:8000` | Use the IPv4 address on Windows: `localhost` adds about 2 s per call through IPv6 fallback |
| `Seed__Directory` | `../../../data/generated/seed` | Where the demo CSVs are |
| `Seed__DemoPassword` | `Prism@2026` | Password for the demo users |
| `Clock__Today` | (real date) | Fix "today" for reproducible demos |
| `Worker__Enabled`, `Worker__IntervalSeconds` | `true`, `5` | Background worker |
| `RateLimit__LoginPerMinute` | `10` | Per IP |
| `PRISM_SYNTHEA_DIR` (ML) | `data/synthea` | Point at real Synthea `output/csv` to use real Synthea |
| `PRISM_DATA_DIR`, `PRISM_ARTIFACTS_DIR` (ML) | repo folders | Used by Docker and CI |

### 15.4 Measuring latency

With the stack running: `python evaluation/scripts/measure_latency.py 50 4` (50 claims for members on page 4 of the member list). It writes real claims into the demo database.

---

## 16. Limitations

1. **Synthetic data only.** The population, costs, policies and anomalies are generated. The models learned dynamics that were *designed into* the generator, so their scores show the pipeline works; they do not predict real-world performance. Real claims data would need a data-sharing agreement and a fresh evaluation.
2. **Team-built reference tables.** Package and room rates are plausible but not actuarial or official.
3. **Sample policy wording.** The three products and Appendix A are modelled on common Indian retail wordings but are simplified: no pre/post-hospitalisation cover, no restoration of sum insured, no cumulative bonus, no domiciliary or AYUSH cover, no multi-member floater policies.
4. **Sum-insured balance counts finalised claims only.** Two large claims of the same member processed close together could each see the full balance. A production system would reserve the amount of pending claims.
5. **Fraud detection gaps.** Upcoding within normal amounts and provider-level spikes are poorly detected per claim (section 13.3). Precision of 0.40 means most reviewed claims are false alarms, which is typical of fraud screening but means analyst time is the binding constraint.
6. **Risk model fairness.** The High band concentrates on the 60+ age group; younger high-cost members are largely missed (section 13.2).
7. **Care-gap rules** are four monitoring rules with cited sources, not clinically validated for deployment.
8. **Document handling** checks type and size only; there is no OCR, no content verification and no malware scanning, and files are stored on local disk.
9. **Single instance.** The worker and the wake-up signal assume one API instance; several instances would need a distributed lock or queue (the database-state outbox itself is safe to share).
10. **PostgreSQL path** is covered by a schema test and the Docker configuration, but the full Docker stack was not run end to end on the development machine (Docker was not available there); the SQLite path is the one exercised end to end.
11. **Regulatory scope.** The design follows the spirit of IRDAI's health-insurance regulations and the DPDP Act, 2023 (consent, purpose limitation, human review, explanations), but it has not been reviewed by a lawyer or regulator.

---

## 17. Future work

- Reserve pending claim amounts against the sum-insured balance.
- Provider-level anomaly detection over time (monthly volume and mix), feeding the fraud queue directly.
- A supervised fraud model once confirmed investigation outcomes exist, with the Isolation Forest kept for new patterns.
- Fairness remedies for the outreach list: per-age-band thresholds or quotas, or ranking by *preventable* risk (open gaps) rather than total risk.
- OCR on discharge summaries and bills to cross-check claimed lines.
- Pre-authorisation flow for cashless claims (estimate at admission, final bill at discharge).
- Floater policies, cumulative bonus, restoration benefit and pre/post-hospitalisation cover in the rule engine.
- Model monitoring: drift in feature distributions and in the flagged share, with scheduled recalibration.

---

## 18. Glossary

| Term | Meaning |
|---|---|
| Adjudication | Deciding whether and how much of a claim to pay under the policy terms |
| Admissible amount | What the policy allows after deductions, before co-pay and the SI balance |
| Golden set | A fixed set of inputs with known correct outputs, used to test an implementation |
| Oracle | An independent implementation used only to produce expected results |
| Outbox | A pattern where pending work is recorded in the database and a worker processes it, so no work is lost if a process crashes |
| Idempotency key | A client-chosen ID that makes a repeated request have the same effect as one request |
| Hash chain | A log where each entry includes the hash of the previous entry, making tampering detectable |
| RBAC | Role-based access control |
| Row-level security | Restricting which rows a user may see (a policyholder sees only their own claims) |
| STP | Straight-through processing: decisions made automatically with no human touch |
| PED | Pre-existing disease |
| SI | Sum insured |
| DPDP Act | India's Digital Personal Data Protection Act, 2023 |
| IRDAI | Insurance Regulatory and Development Authority of India |

---

## Appendix A — PRISM sample policy wording

*This is a simplified, illustrative wording written for the project. It is not any insurer's product. Clause numbers match the `clause` fields in `data/reference/policy_products.json`, the engine's trace and the denial reasons shown to members. Numerical values for each product and version are in Appendix B.*

**Section 2 — Cover**

**2.1 Policy in force on the date of admission.** The Company will pay for in-patient hospitalisation only if this Policy is in force on the date of admission. No claim is payable for an admission before the inception date or on or after the date the Policy lapses.

**Section 3 — Limits**

**3.2 Room rent and ICU limits.** Where the Schedule states a room rent limit, the amount payable for room, boarding and nursing accommodation is limited to the stated percentage of the sum insured per day. Where the Schedule states an ICU limit, ICU charges are limited to the stated percentage of the sum insured per day.

**3.3 Proportionate deduction.** Where the Schedule says proportionate deduction applies and the Insured Person occupies a room whose daily rate exceeds the room rent limit, the following associated medical expenses are payable only in the proportion that the room rent limit bears to the actual daily room rate: nursing charges, professional fees of doctors and surgeons, operation theatre charges and other hospital charges. Pharmacy, implants, diagnostic tests and ICU charges are not subject to proportionate deduction.

**3.4 Procedure sub-limits.** For the procedures named in the Schedule, the total amount payable for one admission (before co-payment) shall not exceed the sub-limit stated.

**Section 4 — Waiting periods**

**4.1 Initial waiting period.** No claim is payable for any illness for which the Insured Person is admitted within the number of days stated in the Schedule from the inception date. This clause does not apply to hospitalisation caused by an accident.

**4.2 Specific disease / procedure waiting period.** Treatment of the listed conditions and procedures (including cataract, hernia, gall bladder surgery and joint replacement) is payable only after the Insured Person has completed the number of months of continuous cover stated in the Schedule.

**4.3 Pre-existing disease waiting period.** Expenses related to a pre-existing disease declared in the proposal and accepted by the Company are payable only after the Insured Person has completed the number of months of continuous cover stated in the Schedule.

**4.4 Moratorium and non-disclosure.** After the Insured Person has completed the moratorium period stated in the Schedule of continuous cover, no claim shall be contested on grounds of non-disclosure or misrepresentation, except on grounds of established fraud. Before the end of the moratorium, where a condition related to the claim existed before inception and was not disclosed, the claim shall be referred for review before any decision is made.

**Section 5 — Exclusions**

**5.1 Permanent exclusions.** The treatments listed against this product in the Schedule are not covered under any circumstances (for example cosmetic surgery; maternity where not covered).

**Section 6 — Non-payable items**

**6.2 Non-payable items.** Unless the Schedule states that consumables are covered, items such as gloves, masks, disposables and similar consumables are not payable.

**Section 7 — Co-payment**

**7.1 Co-payment.** The Insured Person shall bear the percentage of every admissible claim stated in the Schedule. Where the Schedule states a different percentage for persons whose age at entry was 61 years or more, that percentage applies to them.

**Section 8 — Sum insured**

**8.1 Sum insured.** The Company's total liability for all claims admitted in a policy year shall not exceed the sum insured. A claim is payable only up to the balance of the sum insured remaining in the policy year in which the admission occurs.

---

## Appendix B — Product rule parameters by version

Version `v2023.1` is effective from 2015-01-01; version `v2024.1` from 2024-04-01. Only the parameters that change between versions are marked.

| Parameter (clause) | Basic Care | Comprehensive | Senior Shield |
|---|---|---|---|
| Sum insured options | ₹3L, ₹5L | ₹5L, ₹10L, ₹25L | ₹3L, ₹5L, ₹10L |
| Initial waiting (4.1) | 30 days | 30 days | 30 days |
| Specific waiting (4.2) | 24 months | 24 months | 24 months |
| **PED waiting (4.3)** v2023.1 → v2024.1 | **48 → 36 months** | **36 → 24 months** | **48 → 36 months** |
| **Moratorium (4.4)** v2023.1 → v2024.1 | **96 → 60 months** | **96 → 60 months** | **96 → 60 months** |
| Room rent cap (3.2) | 1% of SI/day | none | 1% of SI/day |
| ICU cap (3.2) | 2% of SI/day | none | 2% of SI/day |
| Proportionate deduction (3.3) | yes | no | yes |
| Consumables covered (6.2) | no | yes | no |
| Excluded (5.1) | Cosmetic rhinoplasty, normal delivery | Cosmetic rhinoplasty | Cosmetic rhinoplasty, normal delivery |
| Sub-limits (3.4) | Cataract ₹40,000; knee replacement ₹1,50,000 | Normal delivery ₹50,000 | Cataract ₹50,000; knee replacement ₹1,50,000 |
| Co-pay (7.1) | 0%; 20% if entry age ≥ 61 | 0% | 20% |

---

## Appendix C — Package rate table

Base rates at a tier-2 city (tier 1 × 1.30, tier 3 × 0.80). "Specific waiting" marks packages under clause 4.2. Room rates per day: general ₹1,500, semi-private ₹3,000, private ₹5,000, deluxe ₹8,000, ICU ₹9,000.

| Code | Package | Base rate | Typical stay | ICU days | Implant | Specific waiting |
|---|---|---|---|---|---|---|
| PKG-CARD-PCI | Coronary angioplasty, single stent | ₹1,50,000 | 4 | 1 | ₹30,000 | |
| PKG-CARD-MI-MED | Heart attack, medical management | ₹60,000 | 5 | 2 | | |
| PKG-CARD-HF | Heart failure, medical management | ₹45,000 | 5 | 1 | | |
| PKG-NEUR-STROKE | Stroke, medical management | ₹80,000 | 7 | 2 | | |
| PKG-MED-PNEU | Pneumonia | ₹35,000 | 5 | | | |
| PKG-MED-COPD | COPD exacerbation | ₹30,000 | 4 | | | |
| PKG-MED-ASTHMA | Acute severe asthma | ₹22,000 | 3 | | | |
| PKG-MED-DKA | Uncontrolled diabetes / DKA | ₹40,000 | 4 | 1 | | |
| PKG-NEPH-AKI | Acute kidney injury on CKD | ₹50,000 | 5 | 1 | | |
| PKG-MED-DENGUE | Dengue fever | ₹25,000 | 4 | | | |
| PKG-MED-FEVER | Acute febrile illness | ₹18,000 | 3 | | | |
| PKG-GSUR-APPX | Laparoscopic appendectomy | ₹45,000 | 3 | | | |
| PKG-GSUR-HERNIA | Laparoscopic hernia repair | ₹50,000 | 2 | | ₹8,000 | yes |
| PKG-GSUR-CHOLE | Laparoscopic cholecystectomy | ₹55,000 | 3 | | | yes |
| PKG-OPHT-CAT | Cataract with IOL (per eye), day care | ₹30,000 | 1 | | ₹8,000 | yes |
| PKG-ORTH-TKR | Total knee replacement | ₹1,80,000 | 5 | | ₹60,000 | yes |
| PKG-ORTH-ORIF | Fracture fixation (accident) | ₹70,000 | 4 | | ₹15,000 | |
| PKG-OBG-DEL | Normal delivery | ₹30,000 | 2 | | | |
| PKG-ONC-CHEMO | Chemotherapy cycle, day care | ₹40,000 | 1 | | | |
| PKG-COSM-RHINO | Cosmetic rhinoplasty | ₹90,000 | 2 | | | |
| PKG-MED-GEN | General medical admission | ₹20,000 | 3 | | | |

---

## Appendix D — API reference

Interactive documentation is served at `/swagger` (OpenAPI document at `/openapi/v1.json`).

| Method & path | Roles | Purpose |
|---|---|---|
| `POST /api/auth/login` · `/refresh` · `/logout`, `GET /api/auth/me` | any | Sign in, rotate tokens, sign out, current user |
| `GET /api/me/summary` · `/claims` · `/claims/{id}` · `/notifications` · `/consents` · `/reminders` | Policyholder | Own data only |
| `POST /api/me/claims` · `/claims/{id}/documents` · `/notifications/{id}/read`, `PUT /api/me/consents/{purpose}` | Policyholder | Submit, upload, mark read, change consent |
| `GET /api/reference/claim-form` | any signed-in | Hospitals, packages, categories, required documents, clause titles |
| `GET /api/claims` · `/claims/{id}` · `/claims/stats` | Officer, Analyst, Admin | Queue, detail (with fraud panel), workflow metrics |
| `POST /api/claims/{id}/decision` | Analyst (FraudReview), Officer (SeniorReview), Admin | Human decision |
| `POST /api/claims/intake` | Officer, Admin | Cashless intake |
| `POST /api/claims/{id}/retry` | Admin | Retry scoring now |
| `GET /api/fraud/queue` · `/summary` · `/providers` | Analyst, Admin | Fraud queue, score summary, provider analytics |
| `GET /api/members` · `/members/{id}` | Officer, Admin (risk & clinical for Admin only) | Member lookup |
| `POST /api/members/{id}/risk` | Admin | Re-score one member |
| `GET /api/risk/overview`, `POST /api/risk/score-all` | Admin | Risk dashboard, batch re-score |
| `GET /api/outreach`, `POST /api/outreach/rebuild` · `/{id}/review` | Admin | Outreach queue, rebuild gaps, approve/reject |
| `GET /api/admin/settings`, `PUT /api/admin/settings/{key}` | Admin | Thresholds |
| `GET /api/admin/policy-versions` · `/packages` · `/models` · `/dashboard` | Admin | Configuration and models |
| `GET /api/admin/audit` · `/audit/verify` | Admin | Audit log and chain verification |
| `GET/POST /api/admin/users` | Admin | Users |
| `GET /api/health` | anonymous | Database and ML service status |

---

## Appendix E — Questions to check your understanding

1. Why is PR-AUC, not accuracy, the headline metric for the risk model? What PR-AUC would a random model get here?
2. A Basic ₹5,00,000 member stays 3 days in a ₹8,000 room with ₹6,000 nursing and ₹10,000 pharmacy. What is admissible for these three lines? *(Cap 5,000, ratio 0.625: room 15,000; nursing 3,750; pharmacy 10,000.)*
3. Why does a high fraud score send a claim to a reviewer instead of denying it?
4. What would break if the router could see the member's risk band? Which tests would catch it?
5. Why is the claim judged by the rule version on the admission date and not the processing date? Which hand cases show this?
6. How is the fraud threshold 0.8619 chosen? What happens to analyst workload if it is lowered to 0.80?
7. Why does the isotonic calibrator use a separate year (2024) from training?
8. In H-10, why is the claim not simply denied for non-disclosure?
9. What does the audit chain detect, and what does it *not* prevent?
10. Why does the straight-through rate include claims still waiting in review in its denominator?
