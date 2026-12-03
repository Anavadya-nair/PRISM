"""Fraud and anomaly detection (M5).

Ownership split for blind evaluation:
  features.py, train.py  -> the modeller. Never read data/generated/hidden_labels.
  inject.py              -> a different teammate. Writes injected claims + hidden labels.
  evaluate.py            -> joins hidden labels only after scores are frozen.
"""
