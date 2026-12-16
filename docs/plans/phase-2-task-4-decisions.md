# Phase 2 task 4: decisions to make (handoff)

Written on 2026-12-16 so the decisions for Phase 2 task 4 ([phase-2.md](phase-2.md): "CSV/Excel connector in `src/Ingestion.Api`", done when its integration tests with Testcontainers pass) can be made on another machine. No code is written yet. Delete this file in the task's final commit, once ADR 0014 records the decisions.

## Rules for the agent resuming this

- Every design choice gets an inside-the-box and an outside-the-box option, and the user approves before code. The seven below are proposals, not decisions.
- Before every commit, show the user what changed and a proposed commit title, and wait for a yes. One approval covers one commit. Then `git pull --rebase` (release runs add bot commits) and push.
- Commit titles only, no body, under 10 words. Commit as `Arash <1642826+arashzjahangiri@users.noreply.github.com>` (check `git config user.email`). No Claude co-author or "Generated with" lines.
- In plan docs, mark solved risks as "✅ Resolved <date>: …" in place; never delete them.
- Never print secret values (age key, decrypted SOPS values, CA key, cosign keys, database, Harbor or Grafana passwords).
- Verify library versions, licences and APIs against current documentation before writing code; the libraries named below are unverified.

## Where things stand

- Phase 2 tasks 1–3 are done (ROADMAP: P2 3 of 10). Task 3 loaded the F1 dataset raw into `raw.online_retail_ii` (1,067,371 rows, errors kept) and generated `gen.*` with a Python Job ([ADR 0013](../adr/0013-python-services-and-the-f1-dataset.md)).
- `src/Ingestion.Api` is still the skeleton: `GET /hello` plus ServiceDefaults (OpenTelemetry, `/health`, `/alive`). No database access, no packages beyond OpenTelemetry and resilience (`Directory.Packages.props`). Tests: `tests/Ingestion.Api.Tests` (xunit v3, `Microsoft.AspNetCore.Mvc.Testing`).
- It runs in namespace `tracestock`. The database (`pg`, PostgreSQL 18 + TimescaleDB, CloudNativePG) runs in `tracestock-data`, and its only credentials Secret, `pg-app` (owner of database `app`), exists only there.
- `release.yml` runs `dotnet test` on the in-cluster runner `tracestock-k3d`, which has **no Docker** (unprivileged runners, ADR 0009). `ci.yml` (GitHub-hosted, has Docker) runs only on pull requests, and work lands on `main` directly.

## The seven decisions

★ marks the recommendation made on 2026-12-16.

### 1. What the connector writes

- **Inside**: typed canonical tables (`ingest.sales`, `ingest.stock`); rows that fail typing go to a rejected-rows table.
- **Outside ★**: staging first. Every mapped row is stored as text with its file, sheet and row number, per import batch. Typing, validation and the data-quality report become task 6. Same "keep every error" pattern as the F1 raw load, and a clean split between tasks 4 and 6.

### 2. Column mapping

- **Inside ★**: named profiles in config (`appsettings.json`): delimiter, sheet, date format, header → field. Prepares F3 (config-driven onboarding).
- **Outside**: detect columns from their header names. Clever, but unpredictable.

### 3. The API

- **Inside**: synchronous upload that answers when the import is done. The full F1 workbook (1 million rows) would hold one request open for tens of seconds.
- **Outside ★**: asynchronous import. `POST /imports` answers 202 with a batch ID, a background worker processes it, `GET /imports/{id}` shows status and row counts.

### 4. Libraries (verify versions and licences first)

- **Inside**: CsvHelper and ClosedXML. Well known, but ClosedXML loads the whole workbook into memory.
- **Outside ★**: Sylvan.Data.Csv and ExcelDataReader, both streaming readers, low memory on large files.

### 5. Database access

- **Inside ★**: Npgsql with binary `COPY` and plain SQL migration files, the same style as `python/datasets/src/tracestock_datasets/schema.sql`; fast for bulk rows.
- **Outside**: EF Core with migrations. Familiar, but slow for bulk inserts and heavier.

### 6. Database credentials across namespaces

- **Inside ★**: a dedicated role `ingestion` that owns only its `ingest` schema. OpenTofu generates its password into a Secret in both namespaces, and CloudNativePG manages the role (`spec.managed.roles` with a password Secret; verify the API). Least privilege. Cost: existing clusters need one manual `tofu apply`, because `up.ps1` applies OpenTofu only when it creates a cluster (the lesson from the root-app retry fix, article 4).
- **Outside**: move `Ingestion.Api` into `tracestock-data` and use `pg-app`, the database owner. Simpler, but a service shares the data plane's namespace and its owner rights.

### 7. Where the Testcontainers tests run

- **Inside ★**: integration tests carry a trait; `release.yml` skips them, and a new GitHub-hosted workflow `dotnet.yml` runs all tests on every push to `main` (like `python.yml`). Tests use `postgres:18`, pinned by digest; staging needs no TimescaleDB.
- **Outside**: run the integration tests in the cluster against the real CloudNativePG database. Highest fidelity, but tests share state with live data.

## After the decisions

1. Write ADR 0014 with the chosen options and their reasons.
2. Build, test (including a real import of the F1 workbook or a large slice of it through the connector on the cluster), then show the files, evidence and a commit title, and wait for approval.
3. Update `docs/ROADMAP.md` (task 4 row, F2) and `docs/plans/phase-2.md`, and delete this file in the final commit.
