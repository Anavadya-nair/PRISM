# Claim decision latency

Measured with `evaluation/scripts/measure_latency.py` on 2026-12-03 (Windows laptop; API on SQLite, scoring service
local). 50 cashless intake claims, each with complete documents, timed from the submission request until the claim
reached its routed state (approved / partially approved / ineligible / fraud review). Includes the client's 100 ms polling.

| Measure | Value |
|---|---|
| n | 50 |
| p50 | 0.12 s |
| p95 | 0.33 s |
| max | 0.75 s |
| Outcomes | 43 approved, 4 partially approved, 1 ineligible, 2 fraud review |

Objective (proposal): automatic cashless decision within 1 hour. Met with a wide margin.

The **Workflow metrics** page in the app reports a much larger p50/p95 for the historical claims. Those ~1,100 claims are
loaded in one batch at first start and wait in the queue behind each other, so their figure measures the backlog,
not per-claim processing. An earlier run of this script before the worker was woken on submission gave p50 5.1 s,
which was the worker's 5-second poll interval.
