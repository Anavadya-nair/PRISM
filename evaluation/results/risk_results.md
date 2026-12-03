# Risk model results (risk-xgboost-20261203-2e1e74)

Target: next-12-month cost in top 10%. Train index dates 2021-01-01, 2022-01-01, 2023-01-01; calibration 2024-01-01; test 2025-01-01 on held-out patients.
Rows: train 47961, calibration 15987, test 4013. Test prevalence 0.1004.

## Model comparison (test set, discrimination on raw scores)

| Model | PR-AUC | ROC-AUC |
|---|---|---|
| heuristic_last_year_cost | 0.2301 | 0.6787 |
| logistic_regression | 0.4179 | 0.7441 |
| random_forest | 0.3794 | 0.7475 |
| xgboost | 0.4208 | 0.7448 |
| stacking | 0.4164 | 0.7517 |

Selection: ship stacking only if PR-AUC(stacking) - PR-AUC(xgboost) >= 0.01. Margin = -0.0044. **Shipped: xgboost.**

## Shipped model (calibrated)

PR-AUC 0.4208, ROC-AUC 0.7448, Brier 0.0729 (uncalibrated 0.1869).

High band (p >= 0.3): flagged 253, precision 0.4862, recall 0.3052.
Medium+ (p >= 0.1): flagged 960, precision 0.2365, recall 0.5633.

### Calibration (deciles of predicted probability)

| Mean predicted | Observed rate | n |
|---|---|---|
| 0.0374 | 0.0373 | 402 |
| 0.0437 | 0.0299 | 401 |
| 0.0439 | 0.0549 | 401 |
| 0.0465 | 0.0374 | 401 |
| 0.0496 | 0.0522 | 402 |
| 0.0582 | 0.0823 | 401 |
| 0.0919 | 0.0848 | 401 |
| 0.1016 | 0.1047 | 401 |
| 0.1308 | 0.1397 | 401 |
| 0.4216 | 0.3806 | 402 |

## Robustness target: any admission in next 12 months

Prevalence 0.0905. LR PR-AUC 0.1724, XGBoost PR-AUC 0.1827.

## Fairness (test set)

### By age_band

| Group | n | Prevalence | Recall@High | Precision@High | Mean predicted | Observed | Share of outreach list | Share of high-cost members |
|---|---|---|---|---|---|---|---|---|
| 0-17 | 365 | 0.0247 | 0.0 | 0.0 | 0.0416 | 0.0247 | 0.0 | 0.0223 |
| 18-39 | 1200 | 0.0683 | 0.0488 | 1.0 | 0.067 | 0.0683 | 0.01 | 0.2035 |
| 40-59 | 1328 | 0.0836 | 0.2162 | 0.7059 | 0.0779 | 0.0836 | 0.1546 | 0.2754 |
| 60+ | 1120 | 0.1795 | 0.4726 | 0.4419 | 0.1898 | 0.1795 | 0.8354 | 0.4988 |

### By sex

| Group | n | Prevalence | Recall@High | Precision@High | Mean predicted | Observed | Share of outreach list | Share of high-cost members |
|---|---|---|---|---|---|---|---|---|
| F | 2035 | 0.1081 | 0.2682 | 0.4504 | 0.1081 | 0.1081 | 0.5212 | 0.5459 |
| M | 1978 | 0.0925 | 0.3497 | 0.5246 | 0.0969 | 0.0925 | 0.4788 | 0.4541 |

Results are on synthetic data and describe the model's behaviour on that data only.
