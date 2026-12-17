# Roadmap and status

The plan has 8 phases over about 20 weeks and 26 features: 8 core features (C) for every role, and 6 each for the Lead (L), Senior (S) and Forward Deployed (F) roles. Each phase ends with a system that can be demonstrated. This file is the single place to follow progress; it is updated at the end of every task. The full plan is the [project plan doc](https://claude.ai/artifact/1ZFpYtkQyD2xr6awFNwDM4).

Status: ✅ done · 🟡 in progress · ⬜ not started

## Phases

| Phase | Weeks | Theme | Scope | Features | Status |
|---|---|---|---|---|---|
| P1 | 1–3 | Platform | k3d, Argo CD, Harbor, GitHub Actions + ARC, observability stack | base for C8 | ✅ 2026-12-09 |
| P2 | 4–6 | Data and backtest | Customer A import, connectors, data-quality report, forecast, backtest | C7 S6 F1 F2 F4 | 🟡 in progress, 3 of 10 tasks done ([plan](plans/phase-2.md)) |
| P3 | 7–9 | Agents | Four agents, MCP tools, event store, evidence bundle, end-to-end trace | C1 C2 C3 C8 | ⬜ |
| P4 | 10–11 | RAG and UI | RAG over contracts, planner UI with approval, Keycloak tenancy | C4 C5 F5 | ⬜ |
| P5 | 12–13 | Evals and safety | Eval suite as CI gate, LLM-as-judge, guardrails | C6 S2 S3 S4 | ⬜ |
| P6 | 14–15 | LLMOps | LiteLLM routing and cache, cost budgets and alerts, MLflow, shadow, canary | S5 L4 L5 | ⬜ |
| P7 | 16–17 | Reuse and tuning | LoRA fine-tune, agent golden path, config-driven onboarding | S1 L2 F3 | ⬜ |
| P8 | 18–20 | Publish | ADRs and AI engineering standard, governance pack, ROI report, demo video | L1 L3 L6 F6 | ⬜ |

## Features

| ID | Feature | Done when | Phase | Status | Evidence |
|---|---|---|---|---|---|
| C1 | Agents: demand, stock-risk, replenishment, explainer | A demand-shift event gives a draft PO with an explanation | P3 | ⬜ | |
| C2 | Deterministic calculation tools (forecast, safety stock, reorder point, order quantity) | Each number in a proposal comes from a tool result | P3 | ⬜ | |
| C3 | Traceability: evidence bundle and "Why this quantity?" panel | The planner sees data snapshot, tool calls, model and prompt version | P3 | ⬜ | |
| C4 | Human approval workflow with feedback events | Approve and reject write events to the event store | P4 | ⬜ | |
| C5 | RAG over supplier contracts and policies | recall@5 is measured in CI; agents cite the clause they used | P4 | ⬜ | |
| C6 | Eval suite as a CI gate | CI stops the release when the score is below the limit | P5 | ⬜ | |
| C7 | Backtesting with KPIs against a simple reorder rule | Report shows stock-out rate, inventory cost, acceptance rate | P2 | ⬜ | |
| C8 | End-to-end observability | One trace goes from the Kafka event to the approved PO | P3 | 🟡 | Base done in P1: OTel Collector, Tempo, Loki, Prometheus; `/hello` trace found by `demo.ps1` |
| L1 | 10 or more ADRs | Each tool choice has an ADR in the repo | P8 | 🟡 | 13 ADRs in [docs/adr](adr) |
| L2 | Agent golden path (template) | A new agent is added in one hour from the template | P7 | ⬜ | |
| L3 | AI engineering standard | Prompt review, eval limits and model release rules are written | P8 | ⬜ | |
| L4 | Cost and latency budget per proposal | Grafana alerts fire when a budget is exceeded | P6 | ⬜ | |
| L5 | Model release flow: registry, shadow mode, canary | A new model goes through all three steps before release | P6 | ⬜ | |
| L6 | Governance pack: EU AI Act risk note, model cards, audit log | All three documents are in the repo | P8 | ⬜ | |
| S1 | LoRA fine-tune of the explainer model | Eval report compares the fine-tuned model with the base model | P7 | ⬜ | |
| S2 | LLM-as-judge with a written rubric | Judge scores are checked against human scores | P5 | ⬜ | |
| S3 | Eval history per prompt and model version | Langfuse shows the score trend over versions | P5 | ⬜ | |
| S4 | Guardrails: prompt injection, tool permissions, PII masking | Attack test set passes; no PII in logs | P5 | ⬜ | |
| S5 | Model routing and caching | Small and large models are routed by task; cache hit rate is shown | P6 | ⬜ | |
| S6 | Python AI layer (evals, forecasting, fine-tuning) | All three run as Python packages with pytest | P2 | ⬜ | |
| F1 | Customer A: UCI Online Retail II dataset | Raw data loads with its errors kept for the import tests | P2 | ✅ | 1,067,371 rows in `raw.online_retail_ii`, errors kept; seeded stock and lead times ([ADR 0013](adr/0013-python-services-and-the-f1-dataset.md)) |
| F2 | Connectors: CSV/Excel, REST, mock ERP (Dynamics, SAP formats) | Each connector has integration tests with Testcontainers | P2 | ⬜ | `src/Ingestion.Api` skeleton exists |
| F3 | Config-driven onboarding | A new customer runs in one day with config only | P7 | ⬜ | |
| F4 | Data-quality report at import | Report lists missing, wrong and duplicate values | P2 | ⬜ | |
| F5 | Multi-tenancy: Keycloak realms, Postgres row-level security | Tenant A cannot read tenant B data (test proves it) | P4 | ⬜ | |
| F6 | ROI report and 5-minute demo video | Business reader can read the report without technical help | P8 | ⬜ | P1 demo script exists: `deploy/k3d/demo.ps1` |

## Phase 1: what was delivered

| Task | Result | Commit | ADR |
|---|---|---|---|
| 1. Platform install approach | OpenTofu installs only Argo CD; Argo CD installs the rest | `006eab3` | 0002 |
| 2. OpenTofu bootstrap | Argo CD and the `root` app | `2e061ed` | 0002 |
| 3. App-of-apps | `deploy/gitops/apps`, sync waves | `2e061ed` | 0002 |
| 4. cert-manager | Local CA `tracestock-ca`, stable across rebuilds | `43ee106`, `e85cc41` | |
| 5. Observability | Prometheus, Grafana, Loki, Tempo, OTel Collector | `83c2cf0`, `81016b5` | |
| 6. Harbor | Private registry with Trivy, SBOM, cosign enforcement | `c81da9c` | 0003 |
| 7. ARC | In-cluster runners via a GitHub App, unprivileged | `f505702`, `a1d2908` | 0004, 0009 |
| 8. First service | `Ingestion.Api` + ServiceDefaults, chart, tests | `b78ba13` | 0007 |
| 9. CI/CD | Test, build, sign, deploy through Git; weekly rebuild | `6220c7b`, `a1d2908` | 0008, 0009 |
| 10. Demo | `deploy/k3d/demo.ps1`, 7 checked stages in about 2.5 min | `436a163` | |

Added along the way, beyond the plan: the toolbox image and SOPS-encrypted secrets (ADR 0005), loopback-only ports (ADR 0006), fast `up.ps1` / `sync.ps1` with image caches, and the base-image comparison (ADR 0009).

## Next: Phase 2

Data and backtest (C7, S6, F1, F2, F4). The plan was approved on 2026-12-10: ten tasks, starting with ADR 0011 (image builder for non-.NET services). The tasks, the decisions and their reasons are in [plans/phase-2.md](plans/phase-2.md). In short: Kafka stays in Phase 2 as one small broker, stock and lead times are generated because the dataset has none, the dataset's errors are kept for the data-quality report, and acceptance rate waits for Phase 3.

| Task | Result | Commit | ADR |
|---|---|---|---|
| 1. Image builder for non-.NET services | ✅ rootless BuildKit; Python image built, scanned, signed (check run 48787228158) | `19a47b2` | 0011 |
| 2. CloudNativePG + TimescaleDB, Strimzi Kafka | ✅ PostgreSQL 18 + TimescaleDB 2.32 (extension image), one KRaft broker; smoke tests passed on both machines, restart passed on the Windows desktop and the MacBook Pro 2011 with Kubuntu; +0.9 GiB used, 2.3 GiB requested | merge of `phase-2-task-2` | 0012 |
| 3. F1 dataset and stock/lead-time generator | ✅ 1,067,371 raw rows, errors kept; seeded generator, tables hash pinned and equal across Python builds; Job 55 s, re-run 8 s; same rows and hash on the MacBook Pro 2011 with Kubuntu (Job 4 min 5 s) after two fixes: the Job's sync wave (`a392bd0`) and the Polars compat runtime for CPUs without AVX2 (`742d5ab`) | first commit of `python/datasets` | 0013 |
| 4. CSV/Excel connector | ✅ `POST /imports` stages CSV/Excel rows as text by named profile; 21 tests (7 with Testcontainers, among them a real password rotation) pass on GitHub; F1 workbook through the ingress: 1,067,371 rows in 69 s on the MacBook Pro 2011 with Kubuntu; role `ingestion` with a password CloudNativePG rotates every 30 days, read by the service without restarts | `1747503` | 0014 |
| 5. REST connector and mock ERP | ✅ `POST /imports/sources/{name}` pulls sales incrementally from Business Central or SAP formats, staged as sent; mock ERP `src/Erp.Mock` on a 688-row F1 sample, in tests and in the cluster; 32 tests (11 with Testcontainers) pass on GitHub; in the cluster each source staged 688 rows and a repeat pull 0 | `06e2821`, `cc3c141` | 0015 |
| 6. Data-quality report | ✅ Each import is checked in SQL in its own transaction; `GET /imports/{id}/report` and `/issues` list missing, wrong and duplicate values, and rows without errors are kept typed in `ingest.sales_line`; on the F1 workbook: 1,067,371 rows, 34,335 duplicates, 243,007 missing customers, 4,382 missing descriptions, 1,033,036 accepted, checked in 65 s, matching ADR 0013 | `eb17de1`, `8c7a05c` | 0016 |
| 7. Publish sales and stock events | ⬜ | | |
| 8. Python workspace: forecast, evals, finetune | ⬜ | | |
| 9. Backtest | ⬜ | | |
| 10. Demo, learning doc, ROADMAP | ⬜ | | |
