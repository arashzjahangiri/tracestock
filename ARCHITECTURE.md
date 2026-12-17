# TraceStock architecture

TraceStock is a self-hosted agentic inventory planner. AI agents notice demand changes, flag products at risk of a stock-out and write draft purchase orders (POs). A human planner approves or rejects each draft. The one feature that sets TraceStock apart is that **every proposal is traceable**: the planner can see which data the agents used, which tools produced each number, and which model and prompt wrote the explanation.

This document describes how the system is built. It starts with the rules that shape every design choice, then walks from the outside in: the system context, the services, the proposal flow, the data, and finally how it is built, deployed and run locally. Items marked _proposed_ are design choices that still need an ADR.

## 1. Design rules

Five rules drive the architecture. Most later sections follow directly from them.

1. **The LLM never calculates numbers.** Deterministic code calculates every quantity. The LLM only selects tools, reasons about the results and explains them. Because of this, every number in a proposal can be traced back to a tool call.
2. **Every proposal carries its evidence.** A proposal is stored together with an evidence bundle (section 7), and the bundle is append-only.
3. **A human makes the decision.** Agents draft; a planner approves or rejects. Rejections flow back into the eval suite, so the system learns from them.
4. **Self-hosted and open source only.** Everything runs in Docker or on Kubernetes. No managed cloud services are used. GitHub and GitHub Actions are the only hosted services.
5. **Event-driven.** A Kafka event starts the agents, and every state change is an event. This makes the system replayable, which is how backtesting works.

## 2. System context

TraceStock sits between a customer's existing data sources and the planner who orders stock. It reads sales, stock and supplier data, and it gives the planner draft POs with their evidence.

```mermaid
flowchart LR
    planner(["Inventory planner"])
    sources["Customer data<br/>CSV / Excel, REST API,<br/>mock ERP (Dynamics, SAP)"]
    docs["Supplier contracts<br/>and policies"]
    ts["TraceStock"]
    gh["GitHub<br/>code, Actions CI"]
    hf["Open model weights<br/>Qwen, Llama, Mistral"]

    sources -->|sales, stock, lead times| ts
    docs -->|indexed for RAG| ts
    ts -->|draft POs with evidence| planner
    planner -->|approve or reject| ts
    gh -->|images via GitOps| ts
    hf -->|pulled once, served locally| ts
```

## 3. Services

The system has ten building blocks. The diagram groups them by responsibility. The agent workers sit in the middle: they read events, call tools for numbers, call RAG for contract terms and call the LLM gateway for reasoning.

```mermaid
flowchart TB
    subgraph edge["Ingestion"]
        ing["Ingestion API (.NET)<br/>connectors F2, data-quality report F4"]
    end

    subgraph backbone["Event backbone"]
        kafka{{"Kafka<br/>sales, stock, proposal events"}}
        nats{{"NATS JetStream<br/>agent task dispatch"}}
    end

    subgraph agentlayer["Agent layer"]
        agents["Agent workers (.NET)<br/>demand, stock-risk,<br/>replenishment, explainer"]
        mcp["MCP tool server<br/>forecast, safety stock,<br/>reorder point, order quantity"]
        fc["Forecast service<br/>FastAPI + statsforecast"]
    end

    subgraph ai["AI services"]
        rag["RAG<br/>TEI embeddings + reranker,<br/>pgvector / Qdrant"]
        gw["LLM gateway (LiteLLM)<br/>routing, cache, budgets"]
        models["Model serving<br/>Ollama, vLLM, llama.cpp"]
        guard["Guardrails<br/>Llama Guard, NeMo, Presidio"]
    end

    subgraph decide["Proposals and planner"]
        prop["Proposals API<br/>CQRS, evidence bundle C3"]
        es[("Marten event store<br/>on PostgreSQL")]
        ui["Planner UI<br/>Why this quantity? panel"]
        kc["Keycloak<br/>SSO, realm per tenant"]
    end

    subgraph data["Data platform"]
        pg[("PostgreSQL + TimescaleDB")]
    end

    subgraph ops["Evals and LLMOps"]
        lf["Langfuse<br/>traces, prompt versions, scores"]
        mlf["MLflow<br/>model registry"]
    end

    ing --> pg
    ing --> kafka
    kafka --> agents
    agents <--> nats
    agents --> mcp
    mcp --> fc
    mcp --> pg
    agents --> rag
    agents --> gw
    gw --> guard
    gw --> models
    agents --> prop
    prop --> es
    prop -->|outbox| kafka
    ui --> prop
    ui --> kc
    gw --> lf
    models -.-> mlf
```

| Service | Language | Responsibility | Features |
|---|---|---|---|
| `src/Ingestion.Api` | C# | Load customer data through connectors, report data-quality problems, publish domain events | F1, F2, F4 |
| `src/Agents.Worker` | C# | Run the four agents with Microsoft Agent Framework | C1 |
| `src/Agents.Mcp` | C# | Expose the deterministic calculation tools over MCP | C2 |
| `src/Proposals.Api` | C# | Store proposals and evidence as events, serve the planner UI, publish through an outbox | C3, C4 |
| `src/Planner.Ui` | TypeScript | Show proposals, the evidence panel and the approve/reject workflow | C3, C4 |
| `src/AppHost` | C# | Aspire orchestration for local development | — |
| `python/datasets` | Python | Load the F1 dataset raw and generate stock and lead times (a Job) | F1 |
| `python/forecast` | Python | Demand forecast service | C2, S6 |
| `python/evals` | Python | Eval suite and LLM-as-judge | C6, S2 |
| `python/backtest` | Python | Replay Kafka history and compute KPIs | C7 |
| `python/finetune` | Python | LoRA fine-tune of the explainer model | S1 |

## 4. The proposal flow

This is the core use case: a demand change becomes a draft PO, and the planner decides. The sequence shows why traceability is cheap here. Each agent step is a tool call or a retrieval with a recorded result, so the evidence bundle is just the collected record of the run. Event names are _proposed_.

```mermaid
sequenceDiagram
    autonumber
    participant I as Ingestion API
    participant K as Kafka
    participant D as Demand agent
    participant R as Stock-risk agent
    participant P as Replenishment agent
    participant E as Explainer agent
    participant T as MCP tools
    participant Q as RAG
    participant G as LLM gateway
    participant A as Proposals API
    participant U as Planner (UI)

    I->>K: SalesRecorded / StockChanged (key: store + SKU)
    K->>D: consume event
    D->>T: forecast(store, sku)
    T-->>D: forecast + model version
    D->>R: DemandShiftDetected (via NATS)
    R->>T: safetyStock, reorderPoint
    T-->>R: numbers
    R->>P: StockOutRisk (via NATS)
    P->>Q: contract terms (MOQ, lead time)
    Q-->>P: clauses with document IDs
    P->>T: orderQuantity(...)
    T-->>P: quantity
    P->>E: draft + all tool results
    E->>G: explain, citing tool results
    G-->>E: explanation + model, prompt version, tokens
    E->>A: DraftPO + evidence bundle
    A->>A: append ProposalDrafted to event store
    A->>K: publish via outbox
    U->>A: open "Why this quantity?"
    U->>A: approve or reject (with reason)
    A->>K: ProposalApproved / ProposalRejected
```

### Agents

| Agent | Input | Tools it calls | Output |
|---|---|---|---|
| Demand | Sales and stock events | `forecast` | Demand shift detected, or nothing |
| Stock-risk | Demand shift | `safetyStock`, `reorderPoint` | Stock-out risk with a date |
| Replenishment | Stock-out risk | `orderQuantity`, RAG for contract terms | Draft quantity |
| Explainer | Draft and all tool results | LLM gateway only | Explanation that references each number |

The explainer is the only agent that writes free text, and its text must cite tool results. The eval suite checks that every number in the explanation matches a tool result (section 8).

### Proposal lifecycle

A proposal is event-sourced in Marten, so its state is the result of its events. A rejection is not a dead end: it becomes a new scenario in the eval golden dataset.

```mermaid
stateDiagram-v2
    [*] --> Drafted: ProposalDrafted
    Drafted --> Approved: ProposalApproved
    Drafted --> Rejected: ProposalRejected
    Approved --> [*]
    Rejected --> [*]
    note right of Rejected
        The reason becomes a new
        eval scenario (feedback loop)
    end note
```

## 5. Data architecture

Data takes two paths. The operational path serves the agents and the UI in near real time. The analytics path builds batch models for reports and backtests. OpenLineage connects both, so Marquez can show which tables a given run used.

```mermaid
flowchart LR
    src["Customer data<br/>Online Retail II, connectors"] --> ing["Ingestion API<br/>data-quality report"]
    ing --> pg[("PostgreSQL + TimescaleDB<br/>sales, stock, lead times")]
    ing --> kafka{{"Kafka"}}
    pg --> dag["Dagster jobs<br/>dbt models"]
    dag --> s3[("SeaweedFS or Garage<br/>Parquet")]
    s3 --> duck["DuckDB<br/>analytics"]
    kafka --> bt["Backtest<br/>Kafka replay"]
    bt --> kpi["KPI report<br/>stock-out rate, inventory cost,<br/>acceptance rate"]
    dag -.->|OpenLineage| mq["Marquez"]
    ing -.->|OpenLineage| mq
```

| Store | Technology | Holds |
|---|---|---|
| Operational | PostgreSQL + TimescaleDB on CloudNativePG | Sales and stock (time-partitioned), lead times, read replica for the UI |
| Events | Marten on PostgreSQL | Proposal events and evidence bundles (append-only) |
| Stream | Kafka | Domain events, kept for replay |
| Vectors | pgvector, Qdrant | Contract and policy chunks (an ADR compares the two) |
| Objects | SeaweedFS or Garage | Parquet files, model files, source documents |
| Analytics | DuckDB over Parquet | dbt models for reports |

## 6. Kafka topics and partitioning

Kafka topics use **store + SKU as the key**. Each partition has one consumer at a time, so the events for one SKU are processed in order. The topic names below are _proposed_.

| Topic | Producer | Consumers |
|---|---|---|
| `sales.recorded` | Ingestion API | Demand agent, backtest |
| `stock.changed` | Ingestion API | Demand agent, stock-risk agent, backtest |
| `proposals.events` | Proposals API (outbox) | Backtest, eval feedback, analytics |
| `*.dlq` | Any consumer after retries | Manual inspection |

## 7. Traceability: the evidence bundle

Every `PurchaseProposal` is stored with an evidence bundle. The bundle answers the planner's question "Why this quantity?" and it is the audit record for the governance pack.

```mermaid
classDiagram
    class PurchaseProposal {
        ProposalId
        StoreId
        Sku
        Quantity
        Status
    }
    class EvidenceBundle {
        DataSnapshot
        LineageRunId
        Explanation
    }
    class DataSnapshot {
        AsOf
        InputRowsHash
    }
    class ForecastInfo {
        ModelName
        ModelVersion
        Parameters
    }
    class ToolCall {
        ToolName
        Arguments
        Result
    }
    class RetrievedChunk {
        DocumentId
        ChunkText
    }
    class LlmInfo {
        ModelName
        ModelVersion
        PromptVersion
        Tokens
        Cost
    }
    class Decision {
        Outcome
        Reason
        DecidedBy
    }
    PurchaseProposal "1" --> "1" EvidenceBundle
    EvidenceBundle --> DataSnapshot
    EvidenceBundle --> ForecastInfo
    EvidenceBundle "1" --> "*" ToolCall
    EvidenceBundle "1" --> "*" RetrievedChunk
    EvidenceBundle --> LlmInfo
    PurchaseProposal "1" --> "0..1" Decision
```

| Field | Content |
|---|---|
| Data snapshot | As-of timestamp and a hash of the input rows (sales, stock, lead times) |
| Lineage | OpenLineage run ID; Marquez shows the source tables |
| Forecast | Forecast model name, version and parameters |
| Tool calls | Each tool name, its arguments and its result |
| Retrieved context | Contract and policy chunks from RAG, with document IDs |
| LLM | Model name and version, prompt version (Langfuse), token count, cost |
| Explanation | The explainer text, with a reference to each number it uses |
| Decision | Planner approve or reject, with an optional reason |

## 8. Evals and LLMOps

Every release must pass the eval suite. The suite runs on each pull request, and the release stops when any score is below its limit. Langfuse keeps the score history per prompt and model version.

```mermaid
flowchart LR
    golden["Golden dataset<br/>~50 retail scenarios"] --> suite
    reject["Planner rejections"] -->|new scenarios| golden
    suite["Eval suite"] --> det["Deterministic checks<br/>quantity in tolerance,<br/>numbers match tool results"]
    suite --> rule["Rule checks<br/>cites demand, stock, contract"]
    suite --> ragc["RAG checks<br/>recall@5, faithfulness"]
    suite --> judge["LLM-as-judge<br/>rubric, checked against humans"]
    suite --> safe["Safety checks<br/>prompt injection, PII leaks"]
    det & rule & ragc & judge & safe --> gate{"All scores<br/>above limits?"}
    gate -->|yes| release["Release continues"]
    gate -->|no| stop["Release stops"]
    gate -.-> lf["Langfuse score history"]
```

Model changes follow a release flow (L5): a new model is registered in MLflow, runs in shadow mode next to the current model, then goes to a canary before full release. LiteLLM enforces cost and latency budgets per proposal, and Grafana alerts fire when a budget is exceeded (L4).

## 9. Security and multi-tenancy

| Concern | Mechanism |
|---|---|
| Identity | Keycloak SSO with RBAC; one realm per tenant |
| Tenant isolation | PostgreSQL row-level security; a test proves tenant A cannot read tenant B (F5) |
| Prompt injection and output checks | Llama Guard and NeMo Guardrails in front of the models |
| PII | Microsoft Presidio masks PII before prompts and logs |
| Tool permissions | Each agent may call only its own MCP tools |
| Secrets | OpenBao, synced to Kubernetes by External Secrets Operator |
| Service traffic | Linkerd mTLS between services |
| Supply chain | Trivy scans, Syft SBOM, Cosign signatures, images in Harbor |

## 10. Scalability and reliability

TraceStock scales by partitioning work per store and SKU and by keeping agent workers stateless. A k6 load test proves each target.

- **Stateless workers:** agent workers keep no local state, so KEDA can scale them on Kafka consumer lag and NATS queue depth.
- **LLM throughput:** vLLM uses continuous batching. LiteLLM routes easy tasks to a small model and caches repeated prompts.
- **Database:** CloudNativePG runs PostgreSQL with a read replica for the UI. TimescaleDB partitions sales and stock by time.
- **Delivery guarantees:** the outbox pattern publishes events, consumers are idempotent, and failed messages go to a dead-letter topic after retries.
- **Resilience:** Polly policies (retry, timeout, circuit breaker) wrap calls to the LLM gateway and the forecast service. Linkerd adds retries between services.
- **Load tests:** k6 for the APIs and JMeter for comparison. The report gives throughput, p95 latency and cost per 1,000 proposals.

## 11. Build and deployment

Code goes from a pull request to the cluster without any inbound port to the home network. GitHub Actions builds and tests, Harbor stores signed images, and Argo CD pulls the desired state from Git.

```mermaid
flowchart LR
    pr["Pull request"] --> hosted["GitHub-hosted runners<br/>build, lint, xUnit, pytest,<br/>Testcontainers, Trivy"]
    pr --> arc["Self-hosted runners in k3s (ARC)<br/>eval suite, guardrail tests, GPU jobs"]
    hosted & arc --> merge["Merge to main"]
    merge --> img["Build images on ARC runners<br/>Syft SBOM, Cosign sign"]
    img --> harbor[("Harbor")]
    merge --> rel["Release workflow<br/>updates image tags in deploy/gitops"]
    rel --> argo["Argo CD<br/>app-of-apps"]
    harbor --> argo
    argo --> k3s["k3s cluster"]
    k3s --> smoke["k6 smoke test,<br/>shadow / canary for models"]
```

Image builds run on the in-cluster ARC runners, because GitHub-hosted runners cannot reach Harbor on the laptop ([ADR 0004](docs/adr/0004-arc-runners-with-dind.md)). The runners register with GitHub as the App `tracestock-arc-arashzj`; they call out to GitHub, so no port is opened.

OpenTofu installs only Argo CD and the secrets Argo CD cannot take from Git. Argo CD then installs everything else from `deploy/gitops` with the app-of-apps pattern, the platform parts included, so Git is the single source of truth ([ADR 0002](docs/adr/0002-argo-cd-installs-the-platform.md)). In the layout below, the parts marked _planned_ do not run yet.

```mermaid
flowchart TB
    tofu["OpenTofu<br/>deploy/tofu"] -->|installs| argocd
    subgraph cluster["k3s / k3d cluster"]
        argocd["argocd"]
        subgraph platform["Platform, synced by Argo CD"]
            certm["cert-manager<br/>tracestock-ca issuer"]
            obs["observability<br/>Prometheus, Grafana, Tempo, Loki,<br/>OTel Collector"]
            harborns["harbor<br/>with Trivy"]
            arcns["arc-systems, arc-runners<br/>CI runners tracestock-k3d"]
            kcns["keycloak (planned)"]
            bao["openbao + external-secrets (planned)"]
            mesh["linkerd, keda, cnpg-system (planned)"]
        end
        subgraph apps["Apps, synced by Argo CD"]
            tsapp["tracestock<br/>APIs, agents, MCP, UI"]
            aisvc["tracestock-ai<br/>LiteLLM, Ollama / vLLM, TEI, forecast"]
            datans["tracestock-data<br/>PostgreSQL, Kafka, NATS, Qdrant"]
            llmops["llmops<br/>Langfuse, MLflow, Marquez"]
        end
    end
    argocd -->|"syncs first (sync waves)"| platform
    argocd -->|syncs Helm charts| apps
```

## 12. Local environments

There are three ways to run TraceStock locally. Each serves a different purpose, and none replaces the others.

| Environment | Starts with | Used for |
|---|---|---|
| Aspire AppHost | `dotnet run --project src/AppHost` | The daily dev loop: .NET and Python services, Kafka, NATS, PostgreSQL, Qdrant and Ollama in one command, with the Aspire dashboard for traces, logs and metrics |
| Docker Compose | `docker compose up` | A quick start for readers who do not use .NET |
| k3d | `pwsh deploy/k3d/up.ps1` | Testing Helm charts and Argo CD before deploying to k3s |

### The k3d cluster

A machine needs only **Docker, PowerShell 7 and git**. Every other CLI (k3d, OpenTofu, kubectl, Helm, sops, age) runs in the toolbox image `deploy/toolbox`, and the secrets come encrypted from `secrets/` ([ADR 0005](docs/adr/0005-toolbox-and-sops.md)). Setup for Windows 11 and Kubuntu 24.04 is in [docs/new-machine.md](docs/new-machine.md).

| Action | Command | Typical time |
|---|---|---|
| Start, check or repair (after a reboot too) | `pwsh deploy/k3d/up.ps1` | 7 s if healthy, about 1 min after a Docker restart |
| Rebuild from scratch | `pwsh deploy/k3d/up.ps1 -Recreate` | about 6 min with warm image caches |
| Apply a pushed commit | `pwsh deploy/k3d/sync.ps1` | about 1 min |
| Get logins | `pwsh deploy/k3d/credentials.ps1 [argocd\|grafana\|harbor]` | a few seconds |
| Trust the root CA (Linux; `up.ps1` runs it, sudo once per machine) | `pwsh deploy/k3d/trust.ps1` | instant when done |
| Build deployed images this Harbor lacks, e.g. after a release on another machine (`up.ps1` runs it) | `pwsh deploy/k3d/images.ps1` | instant when nothing is missing, about 80 s per image ([ADR 0010](docs/adr/0010-rebuild-missing-images-per-machine.md)) |
| Demo and end-to-end check | `pwsh deploy/k3d/demo.ps1` ([guide](docs/demos/p1-platform.md)) | about 2.5 min |

The cluster (`deploy/k3d/cluster.yaml`) has 1 server and 1 agent on k3s `v1.35.5-k3s1`, with Traefik as ingress. The API (`6550`), ingress (`9080`/`9443`) and local registry (`5000`) listen on `127.0.0.1` only, so nothing is reachable from the local network; Traefik uses the same ports inside the cluster, so `harbor.localhost:9443` works on the laptop, on the nodes and in pods ([ADR 0006](docs/adr/0006-loopback-ports-and-in-cluster-routing.md)). Four pull-through caches keep rebuilds fast, and Docker's auto-restart is off for the cluster so `up.ps1` can start the server first. Details: [deploy/k3d/README.md](deploy/k3d/README.md).

### Access the platform UIs

Each UI has the user `admin`. Passwords are generated per cluster and change on every `-Recreate`, so read them with the script instead of writing them down:

```powershell
pwsh deploy/k3d/credentials.ps1 argocd    # or grafana, harbor; no name prints all three
```

| UI | URL | Where the password comes from |
|---|---|---|
| Argo CD | http://argocd.localhost:9080 | Secret `argocd-initial-admin-secret` in namespace `argocd`, made by Argo CD at install |
| Grafana | https://grafana.localhost:9443 | Secret `grafana-admin` in namespace `observability`, made by OpenTofu so Argo CD re-renders cannot change it (a changing password used to replace the pod and log everyone out) |
| Harbor | https://harbor.localhost:9443 | OpenTofu output `harbor_admin_password`, made by OpenTofu so Argo CD re-renders cannot change it |

The script holds no secrets: it reads them from the local cluster and the local OpenTofu state, which never leave the machine. HTTPS without warnings and `docker push` need the root CA trusted on the machine: on Linux `up.ps1` does it (asking for sudo once), on Windows follow [docs/new-machine.md](docs/new-machine.md).

### Decision: k3d runs on Docker Desktop (Option 1)

Decided on 2026-12-07 in [ADR 0001](docs/adr/0001-k3d-on-docker-desktop.md). Ingress uses ports 9080/9443 because 8080 is often taken by other local containers. Option 2 stays below for reference; with the toolbox, the same scripts now also run on plain Linux.

| | Option 1: Docker Desktop on Windows | Option 2: Docker Engine in WSL (Ubuntu 24.04) |
|---|---|---|
| Setup | Install `k3d` and `helm` with winget; Docker Desktop is already installed | Install Docker Engine, k3d, helm and kubectl inside WSL; add a `Taskfile.yml` |
| Pros | Matches the plan; fastest start | Less overhead; same shell and paths as CI runners; no Docker Desktop license |
| Cons | Docker Desktop adds RAM and disk overhead; Windows paths differ from CI | About an hour more setup; two Docker daemons on one machine |

The full stack needs about 10–15 GB of Docker disk, so keep at least 20 GB free on the Docker drive.

## 13. Technology summary

| Layer | Technology |
|---|---|
| Languages | C# (.NET 10), Python, TypeScript |
| Agents | Microsoft Agent Framework, MCP |
| Models | Qwen, Llama, Mistral (open weights) via Ollama, vLLM, llama.cpp |
| LLM gateway | LiteLLM |
| RAG | Hugging Face TEI with BGE models, pgvector, Qdrant |
| Guardrails | Llama Guard, NeMo Guardrails, Presidio |
| Fine-tuning | PEFT/LoRA, Unsloth |
| LLMOps | MLflow, Langfuse |
| Forecasting | FastAPI, statsforecast |
| Data | PostgreSQL, TimescaleDB, CloudNativePG, Marten, DuckDB, Parquet, dbt, Dagster |
| Lineage | OpenLineage, Marquez |
| Messaging | Kafka, NATS JetStream |
| Identity | Keycloak |
| Platform | k3d, k3s, Traefik, cert-manager, Linkerd, KEDA, OpenBao, External Secrets Operator |
| Developer tooling | Toolbox image (k3d, OpenTofu, kubectl, Helm, sops, age), SOPS + age for secrets in Git |
| CI/CD | GitHub Actions, ARC, Harbor, Trivy, Cosign, Syft, Helm, Argo CD, OpenTofu |
| Observability | OpenTelemetry, Prometheus, Grafana, Tempo, Loki |
| Testing | xUnit, Testcontainers, pytest, k6, JMeter |

## 14. Architecture decisions

Each tool choice gets an ADR in `docs/adr/`. Accepted so far:

| ADR | Decision |
|---|---|
| [0001](docs/adr/0001-k3d-on-docker-desktop.md) | Run the local k3d cluster on Docker Desktop |
| [0002](docs/adr/0002-argo-cd-installs-the-platform.md) | OpenTofu installs only Argo CD; Argo CD installs the platform |
| [0003](docs/adr/0003-harbor-in-cluster.md) | Run Harbor in the cluster (routing superseded by 0006) |
| [0004](docs/adr/0004-arc-runners-with-dind.md) | In-cluster GitHub Actions runners (Docker-in-Docker later removed by 0009) |
| [0005](docs/adr/0005-toolbox-and-sops.md) | Toolbox image for every CLI, and SOPS + age for secrets |
| [0006](docs/adr/0006-loopback-ports-and-in-cluster-routing.md) | Loopback-only ports, with Traefik on 9080/9443 inside the cluster |
| [0007](docs/adr/0007-hand-written-helm-charts.md) | Hand-written Helm charts per service |
| [0008](docs/adr/0008-ci-cd-pipeline.md) | CI/CD: test, build, sign with cosign, deploy through Git |
| [0009](docs/adr/0009-base-image-and-vulnerability-loop.md) | Ubuntu chiseled base, weekly rebuild + daily re-scan, runners without Docker |
| [0010](docs/adr/0010-rebuild-missing-images-per-machine.md) | Each machine rebuilds the deployed images its Harbor lacks |
| [0011](docs/adr/0011-rootless-buildkit-image-builder.md) | Rootless BuildKit builds images for non-.NET services |
| [0012](docs/adr/0012-data-platform-cloudnativepg-and-strimzi.md) | CloudNativePG with TimescaleDB and Strimzi Kafka run the data platform |
| [0013](docs/adr/0013-python-services-and-the-f1-dataset.md) | Python services as signed images; the F1 dataset loads through a Job |
| [0014](docs/adr/0014-csv-excel-connector.md) | The CSV/Excel connector stages rows as text through an asynchronous import |
| [0015](docs/adr/0015-rest-connector-and-mock-erp.md) | The REST connector pulls ERP sales incrementally, against a mock ERP |
| [0016](docs/adr/0016-data-quality-report.md) | The data-quality report checks each import in SQL and keeps the accepted rows typed |
| [0017](docs/adr/0017-daily-sales-and-stock-events.md) | Ingestion publishes daily sales and stock per store and SKU to Kafka through an outbox |

These decisions are open and need an ADR first:

- pgvector or Qdrant for vector search
- Kafka for domain events and NATS for agent messaging: why both
- Marten event sourcing for proposals
- React or Angular for the planner UI
- SeaweedFS or Garage for object storage

## 15. Platform walkthrough, in plain language

TraceStock runs as many small programs, called services. They live in a **Kubernetes** cluster: software that starts programs, restarts them when they crash, and connects them. Phase 1 builds the ground floor, the **platform**, so that later each service only has to say "run me".

The rule behind the whole workflow: **nothing is installed by hand.** You describe what you want in files, push them to Git, and the cluster makes itself match.

```mermaid
flowchart LR
    you["You change files<br/>and push to GitHub"] --> gh["GitHub repo<br/>(single source of truth)"]
    gh -->|Argo CD reads it| argo["Argo CD<br/>inside the cluster"]
    argo -->|installs and fixes| platform["Platform:<br/>cert-manager, Grafana stack, Harbor"]
    argo -->|later| apps["TraceStock services"]
    apps -->|telemetry| platform
```

### Step 1: a cluster on the laptop (k3d)

k3d runs a small Kubernetes, k3s, inside Docker containers: one server and one agent. You can test everything for free before anything touches a real server, and k3s is the same Kubernetes the project targets. Ingress uses ports 9080/9443 because 8080 is often taken, and the API is pinned to `127.0.0.1:6550` because the default address did not answer. An **ADR** is a short note of what was decided and why; this one is [ADR 0001](docs/adr/0001-k3d-on-docker-desktop.md).

### Step 2: Argo CD copies Git into the cluster

Argo CD runs inside the cluster and watches the repo. When the files change, it changes the cluster to match; when someone changes the cluster by hand, it puts things back. Git becomes the single source of truth, so every change is a commit you can read, review and undo. This is **GitOps**.

Argo CD cannot install itself, so **OpenTofu** (a tool that turns config files into real things) installs Argo CD once and nothing else ([ADR 0002](docs/adr/0002-argo-cd-installs-the-platform.md)). Argo CD gets one **root** app whose only job is to read `deploy/gitops/apps`; every file there is another app (the **app-of-apps** pattern). **Sync waves** set the order, wave 0 first. The repo is private, so Argo CD reads it with a read-only deploy key.

### Step 3: cert-manager makes certificates (waves 0 and 1)

HTTPS needs certificates. cert-manager creates and renews them, because Harbor (image pushes), Keycloak (logins) and Linkerd (encrypted service traffic) refuse to work without HTTPS. A **CA** (certificate authority) is the stamp that signs certificates. TraceStock has its own, `tracestock-ca`; once Windows trusts it, the browser and Docker trust every certificate it signs.

### Step 4: observability, the cluster's eyes (waves 2 and 3)

| Tool | What it keeps | Example |
|---|---|---|
| Prometheus | Numbers over time (metrics) | "200 requests per second" |
| Loki | Text lines (logs) | "Order 42 failed: timeout" |
| Tempo | One request's journey (traces) | "API → agent → database, 3 seconds" |
| Grafana | Screens for all three | Dashboards and search |

The **OTel Collector** is the single front door: every service sends all its telemetry to one address, and the Collector routes each kind to the right store. This is the base for feature C8, one trace from a stock event to the approved purchase order. A test trace, log and metric all arrived, and the log links to its trace.

### Step 5: Harbor, the private image store (wave 3)

A **container image** is a packaged program, ready to run. Harbor stores TraceStock's images, scans them for security holes with **Trivy**, and will check their signatures, so the cluster only runs images that were built, scanned and signed (supply chain security).

The hard part was the name. `harbor.localhost:9443` must work from three places: the laptop (`docker push`, which needs a hosts-file line and the trusted CA), the cluster machines (pulls, through `127.0.0.1` on each node), and pods (the CI runners, through a DNS rewrite to Traefik). Traefik listens on the same ports inside the cluster as on the laptop, and the laptop publishes them on `127.0.0.1` only, so nothing is reachable from the local network ([ADR 0006](docs/adr/0006-loopback-ports-and-in-cluster-routing.md)). The Harbor chart also makes random passwords on every render, and Argo CD renders on every sync, so OpenTofu makes the passwords once and keeps them ([ADR 0003](docs/adr/0003-harbor-in-cluster.md)).

### Step 6: the CA survives a rebuild

cert-manager used to make a new CA on every rebuild, which broke the trust on the laptop. The CA now lives encrypted in Git, in `secrets/platform.enc.yaml`, next to the Argo CD deploy key and the GitHub App key. OpenTofu decrypts them with one age key and puts them into the cluster on every rebuild. Every CLI runs in a toolbox image, so a new machine needs only Docker, PowerShell, git, the repo and the age key ([ADR 0005](docs/adr/0005-toolbox-and-sops.md)). `pwsh deploy/k3d/up.ps1 -Recreate` brings everything back in about 6 minutes, with the same CA.

That rebuild is the strongest result of Phase 1 so far. Git holds the apps, OpenTofu holds the bootstrap and secrets, and `deploy/k3d/cluster.yaml` holds the cluster. Nothing lives only in the cluster.

### Step 7: CI runners inside the cluster (ARC, wave 4)

GitHub's own runners live in GitHub's cloud and cannot reach Harbor on the laptop. **Actions Runner Controller (ARC)** runs runners inside the cluster instead. A small listener pod asks GitHub "any jobs for `tracestock-k3d`?"; when one waits, ARC starts an unprivileged runner pod, the job runs, and the pod is deleted. Jobs that need Docker run on GitHub's own runners instead ([ADR 0009](docs/adr/0009-base-image-and-vulnerability-loop.md)). The listener proves who it is with a **GitHub App** (`tracestock-arc-arashzj`): it may only see jobs and register runners on this one repo, and its tokens expire after an hour ([ADR 0004](docs/adr/0004-arc-runners-with-dind.md)). The laptop always calls GitHub; GitHub never calls the laptop.

### Step 8: same tools and secrets on every machine

Every CLI runs in one **toolbox** image with pinned, checksum-checked versions, so a new machine needs only Docker, PowerShell 7 and git. Secrets travel encrypted in Git with **SOPS + age**; the age key is committed too, so the repo must stay private ([ADR 0005](docs/adr/0005-toolbox-and-sops.md)). Two scripts do the daily work: `up.ps1` starts, repairs or rebuilds, and `sync.ps1` applies a push. Every step stops at the first error, and every wait has a time limit.

### Step 9: nothing exposed to the network

All ports listen on `127.0.0.1` only. Traefik uses the same ports inside the cluster, so one name works everywhere without exposing anything ([ADR 0006](docs/adr/0006-loopback-ports-and-in-cluster-routing.md)). The same setup fits a real server later, where only a reverse proxy faces the internet.

### What comes next

Phase 1 is complete: a push becomes a signed, scanned, traced service in about 2.5 minutes (`pwsh deploy/k3d/demo.ps1`). Phases, features and their status are tracked in [docs/ROADMAP.md](docs/ROADMAP.md).

## 16. AWS equivalents

Each self-hosted tool has an AWS service that does the same job. The difference is who runs it: on AWS, AWS keeps it running, patched and backed up, and you pay for that. TraceStock self-hosts to stay free, portable and close to how these systems work inside.

### Built so far

| TraceStock tool | Its job | AWS equivalent | What changes on AWS |
|---|---|---|---|
| k3d / k3s | The Kubernetes cluster | Amazon EKS | AWS runs the control plane; nodes are EC2 |
| Docker network, fixed subnet | Private network for the machines | VPC with subnets | You design IP ranges and routing |
| `hostAliases`, CoreDNS rewrite, hosts file | Turns `harbor.localhost` into an address | Route 53 private hosted zone | Real DNS names, no hosts-file hacks |
| Loopback-only ports | Keeps the UIs off the network | Private subnets + security groups | Network rules instead of bind addresses |
| ARC runners + GitHub App | CI jobs inside the cluster | CodeBuild-hosted GitHub Actions runners, or ARC on EKS | AWS runs the runner machines |
| SOPS + age | Secrets encrypted in Git | AWS KMS (to encrypt) + Secrets Manager | Keys never leave AWS; access is by IAM role |
| Toolbox image | Same CLIs on every machine | AWS CloudShell, or a CodeBuild image | Tools come preinstalled in the AWS console |
| Traefik | Sends web traffic to the right service | ALB + AWS Load Balancer Controller | One load balancer per ingress group |
| Argo CD | Copies Git into the cluster | EKS Capabilities: Argo CD, or Argo CD on EKS | Same GitOps idea; CodePipeline is the older non-GitOps path |
| OpenTofu | Turns config files into real things | CloudFormation / AWS CDK | Terraform and OpenTofu are also common on AWS |
| cert-manager + own CA | Makes HTTPS certificates | ACM (public), AWS Private CA (internal) | Public ACM certificates are trusted everywhere, no `certutil` |
| Prometheus | Numbers over time | Amazon Managed Service for Prometheus | Same PromQL |
| Grafana | Dashboards | Amazon Managed Grafana | Same Grafana, AWS logins |
| Loki | Log lines | CloudWatch Logs | Different query language |
| Tempo | Request journeys (traces) | AWS X-Ray / CloudWatch Application Signals | Also takes OTLP |
| OTel Collector | Front door for telemetry | ADOT (AWS Distro for OpenTelemetry) | Same Collector with AWS exporters |
| Harbor | Private image store | Amazon ECR | No pods to run, no secrets to fix |
| Trivy (in Harbor) | Scans images | ECR scanning with Amazon Inspector | Scans on push |
| Cosign (planned) | Signs images | AWS Signer (Notation) | Different tool, same idea |
| `harbor-secrets` from OpenTofu | Keeps passwords out of Git | Secrets Manager + External Secrets | Rotation built in |
| `local-path` volumes | Disk for databases and Harbor | EBS (EBS CSI driver) | Snapshots and backups built in |

### Later in the plan

| TraceStock tool | Its job | AWS equivalent |
|---|---|---|
| Keycloak | Logins and users | Amazon Cognito |
| Kafka | Event stream between services | Amazon MSK |
| NATS JetStream | Fast messages between agents | SQS / SNS or EventBridge (no exact match) |
| PostgreSQL (CloudNativePG) | Main database | RDS or Aurora PostgreSQL |
| pgvector / Qdrant | Vector search for RAG | Aurora with pgvector, or OpenSearch |
| SeaweedFS / Garage | Object storage | Amazon S3 |
| DuckDB + dbt | Analytics queries | Athena or Redshift |
| Dagster | Data pipeline scheduler | MWAA (managed Airflow) or Step Functions |
| Ollama / vLLM / LiteLLM | Runs and routes LLMs | Amazon Bedrock, or SageMaker for your own model |
| Llama Guard / NeMo Guardrails | AI safety checks | Bedrock Guardrails |
| MLflow | Tracks models and experiments | SageMaker managed MLflow |
| Langfuse | Traces LLM calls | No direct match; closest is CloudWatch generative AI observability |
| KEDA | Scales pods on queue length | KEDA on EKS, with Karpenter for nodes |
| Linkerd | Encrypts traffic between services | VPC Lattice (App Mesh is being retired) |
| OpenBao | Secrets vault | Secrets Manager + KMS |

Almost every AWS row removes a problem solved by hand here: ECR has no secrets to fix, ACM needs no `certutil`, and Route 53 needs no hosts file. That is what the managed price buys. The "later" rows map by job, not exact behavior; NATS and Langfuse have no true AWS twin.
