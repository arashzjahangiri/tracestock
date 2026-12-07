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
    pr --> arc["Self-hosted runner in k3s (ARC)<br/>eval suite, guardrail tests, GPU jobs"]
    hosted & arc --> merge["Merge to main"]
    merge --> img["Build images<br/>Syft SBOM, Cosign sign"]
    img --> harbor[("Harbor")]
    merge --> rel["Release workflow<br/>updates image tags in deploy/gitops"]
    rel --> argo["Argo CD<br/>app-of-apps"]
    harbor --> argo
    argo --> k3s["k3s cluster"]
    k3s --> smoke["k6 smoke test,<br/>shadow / canary for models"]
```

OpenTofu installs only Argo CD. Argo CD then installs everything else from `deploy/gitops` with the app-of-apps pattern, the platform parts included, so Git is the single source of truth ([ADR 0002](docs/adr/0002-argo-cd-installs-the-platform.md)). The cluster layout below is _proposed_.

```mermaid
flowchart TB
    tofu["OpenTofu<br/>deploy/tofu"] -->|installs| argocd
    subgraph cluster["k3s / k3d cluster"]
        argocd["argocd"]
        subgraph platform["Platform, synced by Argo CD"]
            harborns["harbor"]
            kcns["keycloak"]
            bao["openbao + external-secrets"]
            obs["observability<br/>Prometheus, Grafana, Tempo, Loki"]
            mesh["linkerd, cert-manager, traefik"]
            keda["keda"]
            cnpg["cnpg-system"]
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
| k3d | `k3d cluster create --config deploy/k3d/cluster.yaml` | Testing Helm charts and Argo CD before deploying to k3s |

### Decision: k3d runs on Docker Desktop (Option 1)

Decided on 2026-12-07 in [ADR 0001](docs/adr/0001-k3d-on-docker-desktop.md). The cluster is defined in `deploy/k3d/cluster.yaml`: 1 server, 1 agent, k3s `v1.35.5-k3s1`, Traefik as ingress, and a local registry `registry.localhost:5000` until Harbor runs. Ingress is on host ports 9080/9443 because 8080 is often taken by other local containers. The API server is pinned to `127.0.0.1:6550`, because on Windows `host.docker.internal` can resolve to an address that does not answer. Option 2 stays below for reference; switching later only means running the same config inside WSL.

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
| CI/CD | GitHub Actions, ARC, Harbor, Trivy, Cosign, Syft, Helm, Argo CD, OpenTofu |
| Observability | OpenTelemetry, Prometheus, Grafana, Tempo, Loki |
| Testing | xUnit, Testcontainers, pytest, k6, JMeter |

## 14. Architecture decisions

Each tool choice gets an ADR in `docs/adr/`. These decisions are open and need an ADR first:

- pgvector or Qdrant for vector search
- Kafka for domain events and NATS for agent messaging: why both
- Marten event sourcing for proposals
- Aspire-generated Helm charts or hand-written charts
- React or Angular for the planner UI
- SeaweedFS or Garage for object storage
