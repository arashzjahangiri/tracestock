# Ingestion.Api

Data import API (feature F2). Customers upload CSV or Excel files, or the service pulls sales from an ERP; the rows are staged in PostgreSQL as text, for the data-quality report (task 6) to check. Design: [ADR 0014](../../docs/adr/0014-csv-excel-connector.md) (files), [ADR 0015](../../docs/adr/0015-rest-connector-and-mock-erp.md) (ERPs).

## Import a file

```sh
curl -F profile=online-retail-ii -F file=@online_retail_II.xlsx http://ingestion.localhost:9080/imports
# 202 Accepted, Location: /imports/<id>
curl http://ingestion.localhost:9080/imports/<id>
# status queued → running → succeeded (rowCount) or failed (error)
```

- A **profile** (`Imports:Profiles` in `appsettings.json`) says how to read a file: format, delimiter or sheets, header row, and which header holds each field. `online-retail-ii` reads the F1 workbook; `sales-csv` reads a CSV whose headers are the field names.
- Rows go to `ingest.sales_row`, one text column per field, with the sheet and row number they came from; empty cells are NULL. A file that does not match its profile fails with the reason, and leaves no rows.
- Uploads may be 256 MB (`Imports:MaxUploadBytes`). A file waits in the pod until the worker has staged it, so a restart fails unfinished imports; upload them again.

## Pull from an ERP

```sh
curl -X POST http://ingestion.localhost:9080/imports/sources/<name>
# 202 Accepted, Location: /imports/<id>; then as for a file
```

- A **source** (`Imports:Sources:{name}`) is a Business Central company (`BusinessCentral`: base URL, token URL, tenant, company ID, client ID and secret) or an SAP system (`SapSalesOrders`: base URL, user and password). Logins come from environment variables, filled from a Secret.
- A pull follows the ERP's pages and asks only for documents changed after the source's watermark (`ingest.source_watermark`), which moves only when a pull succeeds. Values are staged as the ERP sent them; `net_amount` holds the line's net amount.
- `src/Erp.Mock` answers in both formats for tests and the demo.

## Database

The role `ingestion` owns the schema `ingest` and nothing else. CloudNativePG creates both and replaces the password every 30 days; the service reads it from the Secret `tracestock-data/pg-ingestion-password` through the Kubernetes API every minute, so nothing restarts (`deploy/gitops/platform/data/ingestion.yaml`). Migrations in `Database/Migrations` run at start.

## Build and test

- Shared setup comes from `src/ServiceDefaults`: OpenTelemetry, `/health` and `/alive`, resilience. Imports are traced in their own trace, linked to the upload request.
- Image: `dotnet publish -c Release /t:PublishContainer -p:ContainerRegistry=harbor.localhost:9443` builds `tracestock/ingestion-api` on a chiseled, non-root base; no Dockerfile.
- Deployed by the chart `deploy/helm/ingestion-api` at http://ingestion.localhost:9080; `GET /hello` still proves the pipeline.
- Tests: `dotnet test --solution TraceStock.slnx` (needs Docker for the integration tests); without Docker add `--filter-not-trait "Category=Integration"`.
