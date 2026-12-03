# PRISM scoring service. Build context: repository root.
FROM python:3.12-slim
WORKDIR /app
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 \
    PRISM_DATA_DIR=/app/data PRISM_ARTIFACTS_DIR=/app/ml-service/artifacts
RUN apt-get update && apt-get install -y --no-install-recommends libgomp1 && rm -rf /var/lib/apt/lists/*
COPY ml-service/requirements.txt ml-service/requirements.txt
RUN pip install --no-cache-dir -r ml-service/requirements.txt
COPY data/reference data/reference
COPY ml-service ml-service
RUN chmod +x ml-service/docker-entrypoint.sh && useradd --create-home prism && \
    mkdir -p data/generated ml-service/artifacts evaluation/results && chown -R prism /app
USER prism
WORKDIR /app/ml-service
EXPOSE 8000
HEALTHCHECK --interval=15s --timeout=5s --start-period=30m --retries=3 \
  CMD python -c "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8000/health', timeout=4)"
ENTRYPOINT ["./docker-entrypoint.sh"]
