# PRISM — Predictive Risk Intelligence for Smart claims Management

PRISM is a working prototype for **Indian individual indemnity health insurance**. It runs two separate pipelines:

1. **Claims.** Every claim is checked against a versioned policy wording, clause by clause. The payable amount is worked out line by line, and every deduction cites a clause. The claim is screened for fraud with an Isolation Forest plus six transparent rules, then either decided automatically or sent to a human reviewer.
2. **Preventive care.** A calibrated model predicts which members are likely to become high-cost in the next 12 months, with SHAP explanations. Rule-based care-gap detection finds overdue monitoring tests. Consenting members are placed on an outreach list that a person reviews before anything reaches the member.

A **hard wall** separates the two pipelines. A member's health-risk score never enters claim adjudication, claim routing, premiums or renewals. The wall is built into the data contracts and enforced by tests on both sides.

> All data is synthetic. The products, policy wording and package rates are illustrative and do not belong to any real insurer. Model results describe behaviour on synthetic data only.

**The full explanation of how the system works, the design decisions, the worked examples and the results is in [docs/PROJECT_DOCUMENTATION.md](docs/PROJECT_DOCUMENTATION.md).**

---

## What is in the repository

| Folder | What it is | Stack |
|---|---|---|
| [ml-service/](ml-service/) | Synthetic data generator (Synthea format), data layers, risk model, fraud model, the independent adjudication oracle, and the scoring API | Python 3.12, pandas, scikit-learn, XGBoost, SHAP, FastAPI |
| [backend/](backend/) | Rule engine, claim state machine and router, care-gap engine, hash-chained audit log (`Prism.Core`), plus the REST API with auth, workflow worker and database (`Prism.Api`) | ASP.NET Core (.NET 10), EF Core, SQLite or PostgreSQL |
| [frontend/](frontend/) | Web app with separate portals for policyholders, claims officers, fraud analysts and administrators | React, TypeScript, Vite, Tailwind CSS, Recharts |
| [data/reference/](data/reference/) | Policy products and rule versions, package rates, room rates, care-gap rules (the single source of truth for both Python and C#) | JSON / CSV |
| [evaluation/](evaluation/) | Committed results (risk, fraud, latency) and the latency measurement script | Markdown / JSON |
| [docs/](docs/) | Project documentation | Markdown |

## Quick start (local, no Docker)

Requirements: Python 3.12, .NET SDK 10, Node.js 22.

```bash
# 1. ML service: generate data, train both models, export the demo seed (a few minutes)
cd ml-service
python -m venv .venv
.venv/Scripts/activate            # Windows;  on macOS/Linux: source .venv/bin/activate
pip install -r requirements.txt
python -m prism_ml.pipeline all
uvicorn prism_ml.api.main:app --port 8000

# 2. API (new terminal) — creates prism.db, seeds 3,000 members and processes their claims
cd backend/src/Prism.Api
dotnet run                        # http://localhost:5080 (Development profile)

# 3. Web app (new terminal)
cd frontend
npm install
npm run dev                       # http://localhost:5173
```

API documentation: http://localhost:5080/swagger

## Quick start (Docker)

```bash
docker compose up --build         # then open http://localhost:8080
```

On first start the `ml` container generates data and trains the models before the API seeds PostgreSQL, which takes several minutes. Set `JWT_KEY`, `POSTGRES_PASSWORD` and `DEMO_PASSWORD` in the environment for anything beyond a local demo.

## Demo accounts

All use the password `Prism@2026`.

| Role | Email | Sees |
|---|---|---|
| Policyholder | `member1@prism.local` (also `member2`, `member3`) | Own policy, own claims with clause-by-clause explanation, document upload, reminders, consent |
| Claims officer | `officer@prism.local` | Claims queue, senior-review decisions, cashless intake, member lookup (no risk scores), workflow metrics |
| Fraud analyst | `analyst@prism.local` | Fraud review queue and decisions, score distribution, provider analytics |
| Administrator | `admin@prism.local` | Everything above, plus the risk dashboard, outreach review, settings, policy versions, models, audit log and users |

## Tests

```bash
cd ml-service && python -m pytest -q          # 21 tests: oracle vs hand cases, contracts, features, API
cd backend && dotnet test Prism.slnx           # 239 tests: 186-case golden set, routing contract, state machine, RBAC, API flows
cd frontend && npm run build                   # type check + production build
```

GitHub Actions runs all three on every push ([.github/workflows/ci.yml](.github/workflows/ci.yml)).

## Headline results (synthetic data)

| Area | Result |
|---|---|
| Adjudication correctness | C# engine matches the independent Python oracle on all 186 golden claims, including 10 hand-computed cases |
| High-cost risk model (XGBoost, isotonic-calibrated) | Test PR-AUC 0.421 (prevalence 0.100; last-year-cost heuristic 0.230), ROC-AUC 0.745, Brier 0.073 |
| Fraud screening (blind injection, 112 anomalies in 2,909 claims) | Precision@145 = 0.40 combined, vs 0.25 for rules alone |
| Straight-through processing | 88.7% of routed seed claims decided automatically |
| Decision latency (complete cashless claim) | p50 0.12 s, p95 0.33 s, measured end to end (target: 1 hour) |
| Audit | Hash chain verified intact across every row |

See [evaluation/results/](evaluation/results/) for full tables, including fairness by age band and sex.

## Author

Anavadya Nair
