# Phase 2 plan: data and backtest

Phase 2 covers weeks 4–6 and delivers five features: F1 (Customer A dataset), F2 (connectors), F4 (data-quality report), S6 (Python AI layer) and C7 (backtest). The plan below was approved on 2026-12-10, before any Phase 2 code was written. Work had not started when this file was written; progress is tracked in [ROADMAP.md](../ROADMAP.md).

## Starting point

Phase 1 is complete. The platform runs on k3d with Argo CD, Harbor, ARC runners and the observability stack, and `Ingestion.Api` is deployed through the signed release pipeline. On a new machine, `pwsh deploy/k3d/up.ps1` builds the cluster and rebuilds any deployed image the local Harbor lacks ([ADR 0010](../adr/0010-rebuild-missing-images-per-machine.md)), so no Release run is needed first. The machine setup is in [new-machine.md](../new-machine.md).

## Decision 1: keep Kafka in Phase 2 (inside the box)

Two designs were compared.

**Inside the box** follows ARCHITECTURE.md as written. Ingestion publishes `sales.recorded` and `stock.changed` to Kafka, keyed by store and SKU, and the backtest replays that Kafka history. This keeps principle 5 ("every state change is an event, which is how backtesting works") and builds the same replay path the Phase 3 agents will use. The cost is memory and time: Kafka and the Strimzi operator add roughly 1–1.5 GB to a cluster that already idles near 3.5 GB, and the 8 GB one.com server is the deploy target.

**Outside the box** would skip Kafka until Phase 3. Ingestion writes to PostgreSQL/TimescaleDB and exports Parquet, and the backtest is a deterministic DuckDB replay. This saves about a week and about 1 GB of RAM, and the backtest becomes faster and easier to reproduce. It breaks principle 5, though, so Phase 3 would need a second replay path or a later Kafka-based backtest.

**Chosen: inside the box.** Event replay is one of the project's selling points, and Phase 3 needs Kafka anyway. To limit the memory cost, Kafka runs as **one broker in KRaft mode with a 512 MB heap**.

## Decision 2: generate stock and lead times

The UCI Online Retail II dataset contains only sales: invoices, SKUs, quantities, prices, customers and cancellations. It has no stock levels and no supplier lead times. The backtest cannot measure stock-outs or inventory cost without them. So task 3 adds a **seeded, repeatable generator** for opening stock, receipts and lead times per SKU. The seed is fixed so every run and every machine gets the same data, and the generator's rules are documented next to it.

## Decision 3: keep the dataset's errors

F1 says the raw data loads "with its errors kept". The known problems (cancelled invoices whose number starts with `C`, negative quantities, missing customer IDs, duplicate rows) are not cleaned away at load time. They are the test input for the data-quality report (F4), which must find and list them.

## Decision 4: acceptance rate waits for Phase 3

C7's report shows stock-out rate, inventory cost and acceptance rate. Acceptance rate needs proposals that a planner approved or rejected, and those only exist once the Phase 3 agents and the Phase 4 approval flow exist. So the Phase 2 report shows the first two KPIs for real and marks acceptance rate as "available after P3". It is never filled with a made-up number.

## Tasks

The tasks run in this order, because each one needs the one before it. Every task ends with an update of ROADMAP.md, and every design choice inside a task gets an inside/outside-the-box proposal and approval before code.

| # | Task | Feature | Done when |
|---|---|---|---|
| 1 | ADR 0011: image builder for non-.NET services. Preferred: rootless BuildKit called with `buildctl` from the ARC runner; alternative: Buildah ([ADR 0009](../adr/0009-base-image-and-vulnerability-loop.md), planned item) | prerequisite | ADR approved; a sample Python image is built, scanned and signed in Harbor without privileges |
| 2 | Data platform through Argo CD: CloudNativePG with TimescaleDB, Strimzi Kafka (KRaft, 1 broker, 512 MB heap) | base | Both are Healthy in Argo; `up.ps1` stays fast; memory use measured and written down |
| 3 | F1 dataset: fetch script and raw tables, errors kept; seeded stock and lead-time generator | F1 | Raw data loads; same seed gives the same data on every machine |
| 4 | CSV/Excel connector in `src/Ingestion.Api` | F2 | Integration tests with Testcontainers pass |
| 5 | REST connector and mock ERP (Dynamics OData and SAP formats) | F2 | Integration tests with Testcontainers pass |
| 6 | Data-quality report at import | F4 | Report lists missing, wrong and duplicate values from the real dataset |
| 7 | Publish `sales.recorded` and `stock.changed` to Kafka, keyed by store + SKU | base for C7 | Events land in order per SKU; a trace covers import → Kafka |
| 8 | Python workspace (uv): `python/forecast` (FastAPI + statsforecast), `python/evals` and `python/finetune` skeletons, pytest in CI (the workspace, `python.yml` and the image/release path already came with task 3, ADR 0013) (fine-tune research: [finetune-on-rented-gpus.md](finetune-on-rented-gpus.md)) | S6 | All three are Python packages whose pytest runs in CI; forecast is deployed |
| 9 | `python/backtest`: replay Kafka, compare a simple reorder rule with a forecast-based rule | C7 | Report shows stock-out rate and inventory cost; acceptance rate marked "available after P3" |
| 10 | Close the phase: `deploy/k3d/demo.ps1` stages, `docs/demos/p2-data.md`, `docs/learning/phase-2.md` (same depth as phase-1.md), ROADMAP | close | Demo passes end to end |

## Working agreements

- After each task's code, stop with the work uncommitted, show the files, the test evidence and a commit title, and wait for approval.
- Commits have a title only, under 10 words.
- Release and demo runs add bot commits to `main`, so always `git pull --rebase` before pushing, then run `pwsh deploy/k3d/sync.ps1`.

## Open risks

- Partly resolved 2026-12-16: `up.ps1` healed a missing image on the MacBook Pro 2011 with Kubuntu: `datasets:sha-43d6a93-r2`, released on the Windows desktop, was built, pushed, scanned and signed by `images.ps1` (about 4 min). It took three runs: the first build failed in `uv sync` (see the `docker build -q` risk below), and the second stopped at the 60 s app wait while Strimzi and Loki recovered from the build's load. Still open: `-Recreate` on an empty Harbor (ADR 0010).
- Memory on the 8 GB server: after task 2 all pods use about 3.6 GiB, and the new data pods alone request about 2.3 GiB (ADR 0012). Re-measure requests, not only usage, before the server move.
- ✅ Resolved 2026-12-16: the longer leader leases (ADR 0012) hold on the MacBook Pro 2011 with Kubuntu (slow HDD), where the operators had lost their leases. After `k3d cluster stop` and `up.ps1` (5 min 21 s), the CloudNativePG and Strimzi operators, `pg-1` and the Kafka broker did not restart once in 15 minutes. The Topic Operator restarts while the broker starts (it exits when Kafka is not reachable yet), then stays up; Argo CD shows `data` as Progressing for those few minutes.
- ✅ Resolved 2026-12-16: `images.ps1` failed right after a restart because Harbor was not ready yet (MacBook Pro 2011 with Kubuntu: `curl` exit 35, desktop: HTTP 503). Its Harbor check now retries for up to 3 minutes; a restart on the desktop finished in 1 min 31 s in one run. The TLS case (exit 35) is confirmed fixed on the MacBook Pro 2011: its restart passed on the first run.
- Partly resolved 2026-12-16: after a restart, `root` kept reporting `buildkit` as Progressing for over 10 minutes although `buildkit` was Healthy; only restarting the Argo CD application controller cleared it. `Wait-Apps` now ignores `root`'s health (it still checks its sync) and checks the children directly, so the scripts no longer depend on it. Still open: the stall itself. Two later restarts did not reproduce it, but one showed `root` lagging 23 s behind `harbor`. Likely cause, unproven: Argo CD 3's default `ignoreResourceUpdates.all: /status` hides child status changes from `root`. Try `resource.ignoreResourceUpdatesEnabled: "false"` only if a fresh install stalls on its sync waves.
- ✅ Resolved 2026-12-16: the `datasets` Job did not run again for a new image tag: as an Argo CD Sync hook it is left out of Argo CD's comparison, so the first release commit (`sha-dc3b8b0-r1`) left the app "Synced" and no sync started. The Job's name now carries the tag (ADR 0013, decision 5). Proven by release run 49784323181: its commit `sha-43d6a93-r2` made Argo CD create and run `f1-load-sha-43d6a93-r2` (21 s, tables current) and prune `f1-load-sha-dc3b8b0-r1`. The untracked hook Job `f1-load` was deleted by hand.
- The `python:3.13-slim` base carries 63 High findings (no Critical) in the `datasets` image (ADR 0013). Choose a hardened Python base in task 8.
- ✅ Resolved 2026-12-16: `up.ps1` could not heal a missing image by itself: `root` stayed Degraded while `ingestion-api` could not pull, and `Wait-Apps -PlatformOnly` did not skip `root`, so `images.ps1` was never reached. With `root`'s health ignored, a test with the image removed from Harbor and both nodes healed in one `up.ps1` run (51 s).
- ✅ Resolved 2026-12-16: on a cluster where the F1 Job had never run, the `datasets` app waited forever: the Job was in sync wave 1, and Argo CD waited for the `f1-cache` claim (wave 0) to become healthy, but `local-path` binds a claim only when a pod uses it (`WaitForFirstConsumer`), and the only such pod was the Job's. The Windows desktop never showed it, because its claim was bound when the Job still ran as a Sync hook. The Job now has no sync wave and is applied with its claim (`a392bd0`). On the MacBook Pro 2011 the claim bound and the Job started at once; the stuck sync operation had to be terminated once by hand.
- ✅ Resolved 2026-12-16: the F1 Job crashed on the MacBook Pro 2011 with SIGILL (exit 132) at its first Polars call: the default Polars runtime needs AVX2, FMA and BMI, which its Intel Core i5-2435M (Sandy Bridge) lacks. `python/datasets` now depends on `polars[rtcompat]`, whose runtime Polars picks by itself (`742d5ab`, lock written with the Dockerfile's uv 0.9.30). The 7 tests, including the pinned tables hash, passed on that CPU; release run 49835055475 (9 min 27 s, on the MacBook's runner) made `sha-742d5ab-r3`, and its Job loaded the same 1,067,371 rows and the same tables hash `0c515905…a641` in 4 min 5 s (raw `COPY` 112 s of it).
- `images.ps1` builds Dockerfile images with `docker build -q`, so a failed build shows only the step and its exit code. On the MacBook Pro 2011 `uv sync` failed once with exit code 2 and no message; a rebuild with full output passed (the dependency step took 133 s), so a download timeout on the slow machine is likely but unproven. Show the build output on failure, and consider a longer `UV_HTTP_TIMEOUT`.
- Harbor dropped `release.yml`'s image push twice on the MacBook Pro 2011 with Kubuntu on 2026-12-16 (`503 Service Unavailable`, then `CONTAINER1013`), while the release build itself loaded the machine (load average 22, swap full); Traefik answered "no available server", so Harbor's pods had failed their probes. Both times Harbor recovered within minutes and a rerun or the next push succeeded. Consider a retry around the push in `release.yml`, as `images.ps1` already has (`fac6826`), and longer probe timeouts for Harbor.
- ✅ Resolved 2026-12-17: after the MacBook Pro 2011 with Kubuntu rebooted (its first reboot since the cluster was created on 2026-12-09), Services inside the cluster stopped working: the host kernel's `br_netfilter` module was not loaded, so a pod calling a pod on the same node through a Service got no answer. DNS lookups timed out, harbor-core could not reach Redis and Harbor answered 503, and the ARC controller could not reach GitHub. On the boot before, the module had been loaded 84 s after start; what loaded it is not proven, and the k3d nodes cannot load modules themselves. The module now loads at boot from `/etc/modules-load.d/br_netfilter.conf`, which survived the next reboot, and `up.ps1` stops with the fix when it is missing (`fa9f9d7`).
- Jobs queued while the cluster is down are never handed to the runner once it is back: on 2026-12-17 two release runs stayed queued for over two hours after `up.ps1`, while the ARC listener reported no jobs; cancelling and rerunning them started a runner at once. The ARC controller pod, which had lived through the outage, also timed out reaching GitHub until it was recreated (the `br_netfilter` fault above). Consider letting `up.ps1` rerun runs queued before the listener started.
- On the MacBook Pro 2011, Traefik was restarted 9 times by its liveness probe (timeout 2 s) while a release built under load, and every call to `harbor.localhost` was refused while it restarted; the release's scan wait failed after 15 minutes. Consider longer probe timeouts for Traefik through its `HelmChartConfig`.
- On the MacBook Pro 2011, while `images.ps1` built an image, the Strimzi operator was restarted 9 times by its liveness probe (timeout 1 s), not by its leader lease, and Loki's `loki-sc-rules` sidecar 19 times; swap was full (510 of 511 MB). Both recovered within minutes once the build ended. Consider longer liveness timeouts for both.
