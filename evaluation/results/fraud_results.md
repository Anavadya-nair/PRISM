# Fraud scoring results (blind injection)

Model fraud-iforest-20261203-1a1283. Evaluation period: 2909 claims, 112 injected anomalies ({'DUPLICATE': 28, 'PHANTOM': 27, 'UPCODING': 25, 'UNBUNDLING': 22, 'PROVIDER_SPIKE': 10}).
Analyst capacity = 5% of volume -> k = 145.

| Scorer | Precision@k | Recall (all) | FPR | Weekly-queue precision | Recall DUPLICATE | Recall PHANTOM | Recall PROVIDER_SPIKE | Recall UNBUNDLING | Recall UPCODING |
|---|---|---|---|---|---|---|---|---|---|
| rule_only_baseline | 0.2483 | 0.3214 | 0.039 | 0.2568 | 0.7143 | 0.0741 | 0.0 | 0.4545 | 0.16 |
| isolation_forest_only | 0.3931 | 0.5089 | 0.0315 | 0.3716 | 0.9643 | 0.2963 | 0.0 | 1.0 | 0.0 |
| combined | 0.4 | 0.5179 | 0.0311 | 0.3716 | 1.0 | 0.2593 | 0.0 | 1.0 | 0.04 |

Recall by intensity (combined): {"high": 0.7143, "low": 0.5, "medium": 0.3824}

At the routing threshold 0.8619: {'flagged': 177, 'share_flagged': 0.0608, 'precision': 0.3277, 'recall': 0.5179}.

These numbers describe detection of injected synthetic anomalies, not of real fraud.
