# Ingestion.Api

Data import API (feature F2). For now a skeleton that proves the pipeline: `GET /hello` returns a message and its trace ID, so the request can be found in Grafana (Tempo).

- Shared setup comes from `src/ServiceDefaults`: OpenTelemetry, `/health` and `/alive`, resilience.
- Image: `dotnet publish -c Release /t:PublishContainer -p:ContainerRegistry=harbor.localhost:9443` builds `tracestock/ingestion-api` on a chiseled, non-root base; no Dockerfile.
- Deployed by the chart `deploy/helm/ingestion-api` at http://ingestion.localhost:9080/hello.
- Tests: `dotnet test --solution TraceStock.slnx`.
