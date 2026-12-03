"""Leakage rules for risk features."""

from datetime import date

from prism_ml.risk.features import FEATURES, build_features, history_to_frames


def _frames(extra_enc=(), extra_obs=()):
    member = {"member_id": "m1", "birth_date": "1960-05-05", "gender": "F"}
    history = {
        "encounters": [{"encounter_class": "ambulatory", "start": "2024-06-01", "stop": "2024-06-01", "cost_inr": 600},
                       *extra_enc],
        "conditions": [{"code": "44054006", "start": "2015-01-01", "chronic": True},
                       {"code": "38341003", "start": "2025-03-01", "chronic": True}],
        "observations": [{"code": "4548-4", "date": "2024-06-01", "value": 8.1}, *extra_obs],
        "medications": [],
    }
    return history_to_frames(member, history)


def _feat(frames, idx=date(2025, 1, 1)):
    return build_features(frames["members"], frames["encounters"], frames["conditions"], frames["observations"],
                          frames["medications"], idx).iloc[0]


def test_columns():
    assert list(_feat(_frames()).index) == FEATURES


def test_future_events_do_not_leak():
    base = _feat(_frames())
    future = _feat(_frames(
        extra_enc=[{"encounter_class": "inpatient", "start": "2025-02-01", "stop": "2025-02-05", "cost_inr": 90000}],
        extra_obs=[{"code": "4548-4", "date": "2025-01-02", "value": 12.0}]))
    assert base.equals(future)


def test_condition_after_index_not_flagged():
    f = _feat(_frames())
    assert f["has_t2d"] == 1 and f["has_htn"] == 0
    assert f["hba1c_latest"] == 8.1
    assert f["months_since_hba1c"] > 6  # overdue at index date
