# 14. The CSV/Excel connector stages rows as text through an asynchronous import

- Status: Accepted (decisions approved on 2026-12-16; decision 6 revised the same day for automatic setup and password rotation)
- Date: 2026-12-16
- Related: [ADR 0007](0007-hand-written-helm-charts.md), [ADR 0009](0009-base-image-and-vulnerability-loop.md), [ADR 0012](0012-data-platform-cloudnativepg-and-strimzi.md), [ADR 0013](0013-python-services-and-the-f1-dataset.md), [Phase 2 plan](../plans/phase-2.md) (task 4, feature F2)

## Context

Task 4 adds the first connector to `src/Ingestion.Api`: a customer uploads a CSV or Excel file, and its rows reach PostgreSQL. It is done when integration tests with Testcontainers pass. The data-quality report (F4) is task 6, and the REST connector is task 5.

Starting point on 2026-12-16:

- `Ingestion.Api` is a skeleton: `GET /hello` plus ServiceDefaults (OpenTelemetry, `/health`, `/alive`), no database access. It runs in the namespace `tracestock`; tests are in `tests/Ingestion.Api.Tests` (xunit v3).
- The database is `pg` (PostgreSQL 18 with TimescaleDB, CloudNativePG, ADR 0012) in `tracestock-data`. Its only credentials, the owner Secret `pg-app`, exist only there, and a pod can read Secrets only in its own namespace.
- `release.yml` runs `dotnet test` on the in-cluster runner, which has no Docker (ADR 0009); `ci.yml` (GitHub-hosted, with Docker) runs only on pull requests, and work lands on `main` directly.
- The F1 workbook has 1,067,371 rows. Typing it on load lost data until every cell was read as text (ADR 0013).

Facts checked on 2026-12-16:

- NuGet: Sylvan.Data.Csv 1.4.4 (MIT, April 2026), ExcelDataReader 3.9.0 (MIT, June 2026, builds for netstandard2.0/2.1 and net8.0), CsvHelper 34.1.0 (MS-PL or Apache-2.0), ClosedXML 0.105.1 (MIT), Sylvan.Data.Excel 0.5.8 (MIT), Npgsql 11.0.0 (PostgreSQL licence, net10.0), Testcontainers.PostgreSql 4.17.0 (MIT), KubernetesClient 21.0.41 (Apache-2.0).
- CloudNativePG 1.31 on this cluster has the `DatabaseRole` resource with password modes `generate`, `secret`, `external` and `setNull`. A `generate` password is written to a `kubernetes.io/basic-auth` Secret in the cluster's namespace (`username`, `password`, `pgpass`) and can rotate with `duration` and `renewBefore`. Npgsql has `UsePeriodicPasswordProvider` for passwords that change. The `Database` resource manages schemas (`name`, `owner`, `ensure`, `permissions`).
- Kestrel limits a request body to about 28.6 MB by default (`MaxRequestBodySize` 30,000,000 bytes), less than the F1 workbook.

## Decisions

Each was chosen from an inside-the-box and an outside-the-box option on 2026-12-16 ([the options](../plans/phase-2-task-4-decisions.md)).

1. **Staging as text** (outside the box). The connector stores every mapped row as text, with its batch, file, sheet and row number. Typing, validation and the data-quality report are task 6. Rejected: typed tables with a rejected-rows table, which would decide what an error is in the connector and lose the raw value of a bad cell. This keeps the "keep every error" rule of the F1 raw load (ADR 0013).
2. **Named mapping profiles in configuration** (inside the box). A profile in `appsettings.json` names the format (CSV or Excel), the delimiter and encoding, the sheet, the header row, the date format to use later, and the header → field mapping. The upload names its profile. Rejected: detecting the mapping from header names, which is unpredictable. Profiles prepare F3 (onboarding by configuration).
3. **An asynchronous import** (outside the box). `POST /imports` takes the file and the profile name, stores the file, answers `202 Accepted` with the batch ID and a `Location` header, and a background worker imports it. `GET /imports/{id}` shows the status (`queued`, `running`, `succeeded`, `failed`), the row counts and the error. Rejected: a synchronous upload that holds one request open for tens of seconds on a large file.
4. **Streaming readers**: Sylvan.Data.Csv for CSV and ExcelDataReader for `.xlsx`. Both read row by row, so memory stays flat for a million rows. Rejected: CsvHelper with ClosedXML (ClosedXML loads the whole workbook into memory), and Sylvan.Data.Excel (one API for both, but still below 1.0). Every cell is read as its text form; nothing is typed while reading.
5. **Npgsql with binary `COPY` and plain SQL migrations** (inside the box). Rows are written with `COPY … FROM STDIN (FORMAT BINARY)`. The schema lives in numbered `.sql` files embedded in the service and applied at start, under an advisory lock, recorded in `ingest.schema_migration`. This is the same style as `python/datasets/src/tracestock_datasets/schema.sql`. Rejected: EF Core, which is slow for bulk inserts without an extra library.
6. **A dedicated role `ingestion` with its own schema and a rotating password** (outside the box). Everything is declared in git, next to the cluster in `deploy/gitops/platform/data/`, so Argo CD creates it on new and existing clusters alike:
   - a `DatabaseRole` `ingestion` (login, no other attributes) whose password CloudNativePG generates (`password.mode: generate`) into the Secret `pg-ingestion-password` in `tracestock-data`, with `duration: 720h` (30 days) and `renewBefore: 168h` (7 days). PostgreSQL's `VALID UNTIL` follows the expiry, so a rotation that stalls for more than 7 days locks the role out;
   - the `Database` `pg-app` gets the schema `ingest` owned by `ingestion` (a new schema grants nothing to `PUBLIC`), so the role needs no rights on the rest of the database. The same `Database` grants it `CONNECT`, which initdb leaves to the owner only;
   - a `Role` and `RoleBinding` in `tracestock-data` let only the ServiceAccount `ingestion-api` (namespace `tracestock`) `get` the one Secret `pg-ingestion-password` (`resourceNames`), nothing else;
   - the service reads that Secret through the Kubernetes API (KubernetesClient 21.0.41, Apache-2.0) inside Npgsql's periodic password provider (`UsePeriodicPasswordProvider`, refreshed every minute, retried every 5 s after a failure). A rotation changes only the password of new connections; open ones stay authenticated, so nothing restarts. For up to a minute after a rotation a new connection can fail authentication; the import retries it after the next refresh. It connects to `pg-rw.tracestock-data:5432`.

   Rejected, after the user asked for automatic setup and rotation on 2026-12-16:
   - a password generated by OpenTofu and written into both namespaces (the first choice): it needs a manual `tofu apply` on existing clusters, because `up.ps1` runs OpenTofu only when it creates a cluster, and it never rotates;
   - a CronJob that mirrors the generated Secret into `tracestock`: one more component, the password stored twice, and a copier that needs to read in one namespace and write in another;
   - the External Secrets Operator: the standard tool for this, but an operator running all the time on machines short of memory;
   - moving `Ingestion.Api` into `tracestock-data` with the owner Secret `pg-app`, which gives a service owner rights on the data plane.
7. **Integration tests on GitHub-hosted runners** (inside the box). Tests that need Docker carry the trait `Category=Integration`. `release.yml` skips them (`--filter-not-trait`), and a new workflow `dotnet.yml` runs all tests on every push to `main`, like `python.yml`. They use Testcontainers.PostgreSql with `postgres:18`, pinned by digest: staging needs no TimescaleDB. Rejected: running them in the cluster against the real database, where tests share state with live data.

## Design details

These follow from the decisions; they are not separate choices.

- **Tables** (schema `ingest`): `ingest.import_batch` (ID, profile, file name, SHA-256, size, status, row counts, error, times) and one staging table per kind of data, starting with `ingest.sales_row`: batch ID, source sheet, source row, and one `text` column per mapped field. A profile maps to one kind. Task 5 and later kinds (stock) add their own staging tables.
- **Upload size**: the `POST /imports` endpoint raises Kestrel's request limit to 256 MB; other endpoints keep the default.
- **Where the file waits**: on an `emptyDir` volume of the pod until the worker has imported it, then it is deleted. A batch that is `queued` or `running` when the service starts again is marked `failed` with the reason, and the file is uploaded again. The service runs one replica, so one worker handles batches one at a time.
- **Tracing**: the import runs in its own trace, linked to the request that queued it, so the 202 answers fast and the import still shows in Tempo.

## Consequences

- The service's pod gets a Kubernetes API token. The `Role` limits it to reading one Secret, and the chart keeps the token off every other workload (`automountServiceAccountToken` only on `ingestion-api`).
- The password changes every 30 days with no restart and no manual step. If the CloudNativePG operator is down for more than the 7-day renewal window, the password expires and the service cannot connect: `kubectl get databaserole` shows the expiry, and a `PasswordGenerationSkipped` event says why.
- Other passwords (Argo CD, Grafana, Harbor) still never rotate; this is the first credential that does.
- Task 6 inherits text: every type check, date parse and number parse happens there, on SQL over `ingest.*_row`, where it can count and report each problem.
- A pod restart loses a queued upload; the caller sees `failed` and uploads again. A shared volume or object storage would remove that, and is not needed for one replica.
- `dotnet.yml` adds a GitHub-hosted run on every push to `main` that touches .NET code. `release.yml` still runs the unit tests on the in-cluster runner before it builds.

## Results

Measured on 2026-12-16 on the MacBook Pro 2011 with Kubuntu:

- 21 tests pass: 14 unit tests (7 s, no Docker) and 7 integration tests against `postgres:18` in Testcontainers, among them a real rotation: the role's password changes in PostgreSQL and in the fake Secret, the pool is cleared, and the next import succeeds with the new password.
- The F1 workbook (45.6 MB, larger than Kestrel's default limit) uploaded in 2.1 s through `online-retail-ii`, Release build against `postgres:18`: 1,067,371 rows staged in 105 s, split 525,461 / 541,910 between the two sheets, with 243,007 rows without customer and 19,494 cancellations, the same counts as the F1 raw load (ADR 0013). The service's memory peaked at 133 MB, under the pod's 256 Mi limit; `ingest.sales_row` takes 222 MB.
- In the cluster on the same machine, the first F1 upload failed after 2 minutes: every row was sent, then Npgsql stopped waiting for PostgreSQL to finish the `COPY` after its default 30 s command timeout (`TimeoutException`; PostgreSQL logged "unexpected EOF on client connection with an open transaction", and its next checkpoint needed 14 s to sync 15 buffers). The transaction rolled back, leaving no rows. The staging transaction now runs as explicit `BEGIN` … `COMMIT` with every step under `Imports:CopyTimeout` (15 minutes), and a test checks that a failure after rows were sent leaves none and the next import still works.
- In the cluster, the first deployment could not connect: CloudNativePG's initdb lets only the owner connect to `app`, and the tests had used a database anyone may connect to. The `Database` now grants `CONNECT` to `ingestion`, and the test database refuses it to everyone else, so the tests fail without the grant (`190cf8d`).
- With `sha-13f0a37-r16` deployed, the F1 workbook uploaded through `ingestion.localhost` in 2.7 s and staged 1,067,371 rows in 69 s. CloudNativePG issued the password at 17:52 UTC with expiry 2027-01-15, and the role's `VALID UNTIL` matches it.

