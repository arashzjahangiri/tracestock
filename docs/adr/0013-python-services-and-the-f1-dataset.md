# 13. Python services run as signed images; the F1 dataset loads through a Job

- Status: Accepted
- Date: 2026-12-16
- Related: [ADR 0007](0007-hand-written-helm-charts.md), [ADR 0009](0009-base-image-and-vulnerability-loop.md), [ADR 0010](0010-rebuild-missing-images-per-machine.md), [ADR 0011](0011-rootless-buildkit-image-builder.md), [ADR 0012](0012-data-platform-cloudnativepg-and-strimzi.md), [Phase 2 plan](../plans/phase-2.md) (task 3, decisions 2 and 3)

## Context

Task 3 delivers feature F1: the UCI Online Retail II dataset loaded raw with its errors kept, plus a seeded generator for the stock and lead times the dataset lacks, giving the same data on every machine. It is the first Python code in the repository, so it also sets how Python code is built, tested, released and run.

Facts checked on 2026-12-16:

- The dataset: CC BY 4.0, 1,067,371 rows in one workbook `online_retail_II.xlsx` (two sheets, `Year 2009-2010` and `Year 2010-2011`), inside a 45,622,418-byte zip with SHA-256 `572e3627…e67bfb`. Citation: Chen, D. (2012), https://doi.org/10.24432/C5CG6D.
- Reading the workbook with type guessing loses data: the `Invoice` column looks numeric, so all 19,494 cancellation invoices (`C…`) and 6 adjustments (`A…`) were dropped, and prices showed float noise. Read as text, every value is present.
- Known errors, as delivered: 19,494 cancellations, 6 adjustments, 243,007 rows without a customer, 4,382 without a description, 34,335 exact duplicate rows, 1,088 invoices (45,046 rows) present in both sheets (2010-12-01 to 12-09), one stock code with a trailing space, prices with up to 3 decimals.
- .NET's `System.Random` does not promise the same stream across versions, and DuckDB's `random()` is not repeatable under parallel execution. numpy's PCG64 is repeatable for a pinned numpy version.

## Decisions

Each was chosen from an inside-the-box and an outside-the-box option on 2026-12-16.

1. **A Python package in a uv workspace** (outside the box): `python/` is a uv workspace (Python 3.13, `uv.lock`), and `python/datasets` its first member. This pulls part of task 8 (workspace, pytest in CI) forward. Rejected: PowerShell plus DuckDB plus a C# generator, which needed a hand-written random generator and put the rules far from the Python backtest that uses them.
2. **It runs as a Kubernetes Job** (outside the box): the image is built by the in-cluster BuildKit (ADR 0011), scanned and signed in Harbor, and runs in `tracestock-data`, where the database Secret `pg-app` lives. The workbook is cached on a 1 Gi volume `f1-cache`, downloaded only when its SHA-256 does not match. Rejected: a host script with `kubectl port-forward`.
3. **Determinism is proven** (outside the box): pytest pins the hash of the generated tables for a fixed input, and the new workflow `python.yml` runs it on every push to `main` (work does not go through pull requests). The Job checks the full output against `F1_EXPECTED_TABLES_SHA256` before writing it, and records the hash in `gen.run`.
4. **Base image `python:3.13-slim`**, pinned by digest (inside the box). Measured on the built image: 265 findings, 63 High, none Critical, so Harbor allows it. A hardened base stays open for task 8.
5. **The Job's name carries the image tag** (`f1-load-sha-…`), as an ordinary resource (outside the box, chosen 2026-12-16 after the first try failed). Each release creates a new Job, and Argo CD prunes the old one; a running Job is never interrupted. The first try, an Argo CD Sync hook with `BeforeHookCreation`, did not run again for a new tag: Argo CD leaves hook resources out of its comparison, so a commit that changed only the hook's image left the app "Synced", and automatic sync never started. Rejected as the fix: an ordinary Job named `f1-load` with `Force=true,Replace=true`, which would delete a running Job on a sync.
6. **The Job has its own app `datasets` in wave 10** (inside the box), not in the `data` app. In `data` (wave 3, a platform app), a missing image would fail the platform wait in `up.ps1`, which then never reaches `images.ps1`, the step that builds the image. Apps that run our images now carry the annotation `tracestock.io/our-images: "true"`, and `Wait-Apps -PlatformOnly` skips those, instead of skipping by namespace.
7. **A release workflow per Python service**: `release-datasets.yml` on `tracestock-k3d` tests, builds, signs and commits the new tag into the Job manifest, in the image and in the Job's name. `images.ps1` learns Dockerfile images (ADR 0010): a manifest under `deploy/gitops/platform` naming `tracestock/<name>:sha-…` is rebuilt from `python/<name>/Dockerfile` with `docker build`, without provenance or SBOM attestations, because they make the push an index whose inner manifest Harbor refuses as unsigned (HTTP 412).

## The tables

- `raw.online_retail_ii`: the eight workbook columns as delivered, plus `source_sheet` and `source_row` (the Excel row number), a hypertable on `invoice_date` (30-day chunks, 26 for this data). Every cell is read as text and converted by the loader; a value that does not convert stops the load instead of becoming empty. `raw.load_run` records the source and row count.
- `gen.supplier`, `gen.sku_supply`, `gen.opening_stock`, `gen.receipt`, and `gen.run` (source, settings, tables hash). The rules are at the top of `python/datasets/src/tracestock_datasets/generate.py`; every number comes from the Job's environment.

## Generator rules and the expedited receipts

Demand is the real daily sales of product codes, without cancellations, adjustments and exact duplicates. Each SKU gets a supplier and a lead time; opening stock covers 30 days; a reorder rule places orders; and an expedited same-day receipt covers any real sale that would otherwise meet missing stock, so history stays possible and stock is never negative.

This wholesale demand is lumpy, so many receipts are expedited. Changing the rule's settings, or the rule itself (reorder point from the largest recent lead-time demand), did not bring the share of expedited receipts below about 41 %. Measured in units it is small where the volume is, so the share is reported by units:

| SKUs selling in … of weeks | SKUs | Share of all units | Expedited receipts | Expedited units |
|---|---|---|---|---|
| 50–100 % | 1,619 | 73.3 % | 39.6 % | 5.6 % |
| 25–50 % | 1,156 | 17.2 % | 43.8 % | 13.4 % |
| 0–25 % | 2,168 | 9.6 % | 42.7 % | 18.9 % |

Chosen (inside the box): keep the rule with `F1_SAFETY_DAYS=21`, the best measured value (9.2 % of all units expedited, against 13.5 % at 7). An expedited receipt stands for fast or drop-ship supply. Rejected (outside the box): made-to-order for SKUs selling in under 25 % of weeks, which adds a second kind of SKU for the forecast and the backtest. The backtest simulates its own policies on the real demand and uses only the generated opening stock and lead times, so the share does not affect it.

## Measured (2026-12-16, Windows desktop)

| Check | Result |
|---|---|
| Tests (`uv run pytest`) | 7 passed, including the pinned hash |
| Job, first run | 55 s: fetch 6.6 s, read 5.5 s, raw `COPY` 9.0 s, generate 3.7 s, `gen` load 0.5 s |
| Job, second run | 8 s, "tables are current" |
| Tables hash | `0c5159059dfbd7aff43e2929599a941032f2f59154607d419a9cdf7a8e47a641`, the same in a Python 3.13.11 container and the 3.13.18 image |
| Generated | 20 suppliers, 4,943 SKUs, 69,114 receipts |
| Peak memory of read + generate | about 1.1 GiB (Job limit 2 GiB, request 1 GiB) |

## Consequences

- A second language and a second build path (BuildKit) now ship to production. `python.yml` and the release workflow are the guards.
- The image carries 63 High findings from the base. The daily re-scan and weekly rebuild (ADR 0009) cover it until a hardened base is chosen.
- A numpy upgrade or a generator rule change changes the tables hash on purpose: the test and `F1_EXPECTED_TABLES_SHA256` must be updated together.
- The manifest started with the tag `bootstrap`, which `images.ps1` skips (it is not a `sha-…` tag). The first release run (`sha-dc3b8b0-r1`, 1 min 46 s) replaced it.
- No `ttlSecondsAfterFinished` on the Job: Argo CD would see the cleaned-up Job as missing and create it again. Finished Jobs stay until the next release prunes them.
