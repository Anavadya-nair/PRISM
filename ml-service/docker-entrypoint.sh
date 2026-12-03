#!/bin/sh
# First start: generate the synthetic dataset, train both models and export the backend seed.
# Later starts reuse the volumes and go straight to serving.
set -e
if [ ! -f "$PRISM_ARTIFACTS_DIR/risk/model.joblib" ] || [ ! -f "$PRISM_DATA_DIR/generated/seed/manifest.json" ]; then
  echo "No trained models found: running the PRISM pipeline (several minutes on first start)"
  for step in generate ingest layers inject risk fraud evaluate seed; do
    python -m prism_ml.pipeline "$step"
  done
fi
exec uvicorn prism_ml.api.main:app --host 0.0.0.0 --port 8000
