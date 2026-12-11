# Smallest image that exercises the builder end to end: a base pull through the cache, a RUN step
# inside rootless BuildKit, a non-root user and a Python entrypoint (ADR 0011).
FROM python:3.13-slim
RUN useradd --uid 10001 --no-create-home --shell /usr/sbin/nologin app
COPY app.py /app/app.py
USER 10001
ENTRYPOINT ["python", "/app/app.py"]
