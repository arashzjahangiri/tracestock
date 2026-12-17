# Ingestion.Api

Data import API (feature F2). Customers upload CSV or Excel files, or the service pulls sales from an ERP; the rows are staged in PostgreSQL as text, then checked: a data-quality report lists missing, wrong and duplicate values (feature F4), and the rows without errors are kept typed and published to Kafka as daily sales and stock. Design: [ADR 0014](../../docs/adr/0014-csv-excel-connector.md) (files), [ADR 0015](../../docs/adr/0015-rest-connector-and-mock-erp.md) (ERPs), [ADR 0016](../../docs/adr/0016-data-quality-report.md) (report), [ADR 0017](../../docs/adr/0017-daily-sales-and-stock-events.md) (events).

## Import a file

```sh
curl -F profile=online-retail-ii -F file=@online_retail_II.xlsx http://ingestion.localhost:9080/imports
# 202 Accepted, Location: /imports/<id>
curl http://ingestion.localhost:9080/imports/<id>
# status queued → running → succeeded (rowCount, acceptedRows, errorRows, warningRows) or failed (error)
```

- A **profile** (`Imports:Profiles` in `appsettings.json`) says how to read a file: format, delimiter or sheets, header row, which header holds each field, and how its values are written: `DateFormat` (`DateTime` or `ODataV2Date`), `NumberFormat` (`Decimal`) and the `TimeZone` of times without one. `online-retail-ii` reads the F1 workbook; `sales-csv` reads a CSV whose headers are the field names.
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

## Data-quality report

```sh
curl http://ingestion.localhost:9080/imports/<id>/report
# per rule, severity and field: the count and the first five examples; accepted rows per kind
curl 'http://ingestion.localhost:9080/imports/<id>/issues?severity=error&limit=100'
# every issue, a page at a time; pass the answer's next as after=
```

- The check runs in the import's own transaction, so a batch is `succeeded` only with its report and typed rows, and a failed check leaves nothing.
- **Errors** keep a row out: an order, SKU, quantity, date or price (or net amount) that is missing or not in the declared format, and every copy of a row after the first (also across sheets). **Warnings** keep it: a missing customer or description, spaces around a SKU or order, and a negative quantity on a sale.
- Problems go to `ingest.quality_issue`, one row each. Rows without errors go to `ingest.sales_line`, typed, with `kind` `sale`, `cancellation` (order `C…`) or `adjustment` (`A…`).
- Values must match their format exactly: `1e5`, `NaN` and `01/12/2010` are wrong, although PostgreSQL would read them. ERP sources have their API's formats fixed in code.

## Events to Kafka

- Every import ends by adding up its days: `ingest.daily_sales` per store, SKU and local day (sold, returned, written off, net amount, lines), and, for the store with generated stock (`Events:GeneratedStockStore`, `f1-uk`), `ingest.daily_stock` (received, sold, on hand). Lines equal in every value count once across imports, so the same file uploaded again changes nothing.
- These tables are the outbox. A background publisher sends each changed day to `sales.recorded` or `stock.changed`, keyed `<store>/<sku>`, as a CloudEvent whose id is a hash of its content ([contracts/events](../../contracts/events/README.md)). A late file publishes its days again; the newest event per day wins.
- Each profile and source names its `Store`. `Events:BootstrapServers` empty turns the publisher off; the days wait and go out when it runs.
- Each chunk of up to 1,000 events is one span in the import's trace.

## Database

The role `ingestion` owns the schema `ingest` and nothing else. CloudNativePG creates both and replaces the password every 30 days; the service reads it from the Secret `tracestock-data/pg-ingestion-password` through the Kubernetes API every minute, so nothing restarts (`deploy/gitops/platform/data/ingestion.yaml`). Migrations in `Database/Migrations` run at start.

## Build and test

- Shared setup comes from `src/ServiceDefaults`: OpenTelemetry, `/health` and `/alive`, resilience. Imports are traced in their own trace, linked to the upload request.
- Image: `dotnet publish -c Release /t:PublishContainer -p:ContainerRegistry=harbor.localhost:9443` builds `tracestock/ingestion-api` on a chiseled, non-root base; no Dockerfile.
- Deployed by the chart `deploy/helm/ingestion-api` at http://ingestion.localhost:9080; `GET /hello` still proves the pipeline.
- Tests: `dotnet test --solution TraceStock.slnx` (needs Docker for the integration tests); without Docker add `--filter-not-trait "Category=Integration"`. Set `TRACESTOCK_F1_WORKBOOK` to `online_retail_II.xlsx` to also compare the report with the F1 counts of ADR 0013. The integration tests start PostgreSQL 18 and Kafka 4.4.
