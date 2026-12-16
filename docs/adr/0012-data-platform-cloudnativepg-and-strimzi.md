# 12. CloudNativePG with TimescaleDB and Strimzi Kafka run the data platform

- Status: Accepted (2026-12-16; the restart test with the longer leases is still to repeat on the Ubuntu laptop)
- Date: 2026-12-15
- Related: [ADR 0002](0002-argo-cd-installs-the-platform.md), [ADR 0007](0007-hand-written-helm-charts.md), [ADR 0010](0010-rebuild-missing-images-per-machine.md), [ADR 0011](0011-rootless-buildkit-image-builder.md), [Phase 2 plan](../plans/phase-2.md)

## Context

Phase 1 left the cluster without anything that stores data. Phase 2 needs two kinds of storage:

- **Current state** ("what is the stock of this SKU now?"): PostgreSQL with TimescaleDB, where sales and stock are partitioned by time ([ARCHITECTURE.md](../../ARCHITECTURE.md), section 5). The connectors (tasks 4–5) write to it, and the data-quality report (task 6) and the forecast (task 8) read it.
- **History in order** ("what happened to this SKU, in what order?"): Kafka, keyed by store + SKU. Principle 5 says every state change is an event. The backtest (task 9) replays it, and the Phase 3 agents react to it. The Phase 2 plan (decision 1) chose one broker in KRaft mode with a 512 MB heap.

Both need care beyond a plain container: users and passwords, volumes, restarts, upgrades and, later, a read replica for the UI. An operator does that work in the cluster from a short description in Git, the same way Argo CD installs the rest of the platform (ADR 0002).

Facts checked on 2026-12-15:

- The cluster runs Kubernetes v1.35.5 (k3s) with containerd v2.2.3. Storage is `local-path` only. All pods together use about 2.6 GB.
- The CloudNativePG operator chart is 0.30.0 (operator 1.31.0). The Strimzi chart is 1.4.0, which supports KRaft only.
- CloudNativePG publishes TimescaleDB as an extension image, `ghcr.io/cloudnative-pg/timescaledb-oss`, maintained in its `postgres-extensions-containers` repository. The extension is mounted into the PostgreSQL pod at start ("image volume extensions"). This needs PostgreSQL 18 or later, Kubernetes 1.35 or later and containerd 2.1 or later, so this cluster meets every requirement.
- The `type: timescaledb` option of the CloudNativePG `cluster` chart uses `timescale/timescaledb-ha`. Its default is PostgreSQL 16 with TimescaleDB 2.15, and the current PostgreSQL 18 image is 842 MB compressed.

## Options for the TimescaleDB image

### Option A: CloudNativePG base image + TimescaleDB extension image (inside the box)

`ghcr.io/cloudnative-pg/postgresql:18-minimal-trixie` (93 MB compressed) plus `ghcr.io/cloudnative-pg/timescaledb-oss:2.32.0-18-trixie` (4 MB), mounted as an image volume.

- Pros: official images from the CloudNativePG project, both signed with Sigstore. About 97 MB in total. PostgreSQL and TimescaleDB are upgraded separately. Nothing for us to build or rebuild per machine.
- Cons: the Apache-2 edition of TimescaleDB only. It has hypertables, `time_bucket()` and fast time-range queries, but not compression, continuous aggregates or retention policies, which are under the Timescale License. Image volumes have never run on k3d (containerd inside a Docker container) and must be proven.

### Option B: Timescale's all-in-one image

`timescale/timescaledb-ha:pg18.7-ts2.32.3`, the image the `cluster` chart's `timescaledb` type uses.

- Pros: the full Community edition. One image.
- Cons: 842 MB compressed, slow to pull on a slow disk and on the 8 GB server. Many extensions we do not use. It needs `postgresUID`/`postgresGID` set to 1000.

### Option C: our own image (outside the box)

The CloudNativePG base image plus Timescale's `timescaledb-2-postgresql-18` package, built by the rootless BuildKit from ADR 0011, then scanned and signed in Harbor like our services.

- Pros: the full Community edition. About 110 MB. It is built, scanned and signed by our own pipeline.
- Cons: one more image to build, to patch and to rebuild on each machine (ADR 0010). A Dockerfile to maintain.

## Decision

**Option A, with option C as the fallback.** The data in Phase 2 (about a million sales rows) does not need compression or continuous aggregates, and analytics later goes through dbt and DuckDB. If image volumes fail on k3d, or if a Timescale License feature is needed later, option C changes only the image, not the data model.

The rest of the data platform:

- **Operators from their upstream charts, pinned.** Argo CD app `cloudnative-pg` (chart `cloudnative-pg` 0.30.0, namespace `cnpg-system`) and app `strimzi` (chart `strimzi-kafka-operator` 1.4.0, namespace `strimzi`), both in wave 2, because they bring the CRDs. CloudNativePG's CRDs are too large for a normal apply, so both apps use `ServerSideApply`. Strimzi watches `tracestock-data` (and its own namespace, which the chart always adds).
- **The data itself as plain YAML**, not the `cluster` chart, in line with ADR 0007: Argo CD app `data` (wave 3, `SkipDryRunOnMissingResource`) syncs `deploy/gitops/platform/data/` into the namespace `tracestock-data`, the name ARCHITECTURE.md gives it. The `strimzi` app creates that namespace (wave 2), because the Strimzi chart puts the operator's RoleBindings in it before the data app runs. The namespace is marked `Prune=false`, so removing an app never deletes the volumes in it.
- **PostgreSQL**: a `Cluster` with 1 instance, PostgreSQL 18, a 5 GiB volume, a memory request and limit of 512 MiB, `shared_preload_libraries: [timescaledb]` and `timescaledb.telemetry_level: off`. A `Database` resource creates the `app` database and runs `CREATE EXTENSION timescaledb`. The images are pinned by digest:
  - `ghcr.io/cloudnative-pg/postgresql:18-minimal-trixie@sha256:219bfbb7aba55a5bb19af7e4969aed6c8c88d1b6e86439a38df66ff3ce84fdcd`
  - `ghcr.io/cloudnative-pg/timescaledb-oss:2.32.0-18-trixie@sha256:076935eb556c7f8346d77f028e98beb4fc9000bd2698fb134a54e2a0714ae125`
- **Credentials**: the operator creates the `app` user's password in a Secret (`<cluster>-app`). No SOPS secret is needed, and services read that Secret.
- **Kafka**: a `Kafka` resource with one `KafkaNodePool` (1 replica, roles controller and broker), `-Xms512m -Xmx512m`, a pod memory limit of about 1 GiB and a persistent 5 GiB volume, because the backtest replays history that must survive a restart. Topic replication factor and `min.insync.replicas` are 1. Only the Topic Operator runs (no User Operator). Topics are `KafkaTopic` resources added in task 7.
- **Monitoring**: CloudNativePG's PodMonitor is on, so database metrics reach the existing Prometheus and Grafana. Kafka's JMX exporter is off to save memory, and task 7 revisits it.
- **Install order**: operators (wave 2) → data (wave 3) → TraceStock services (wave 10).
- **Leader leases of 60 s** (renew deadline 45 s) for both operators and for the PostgreSQL primary (`spec.primaryLease`, retry 5 s), instead of the defaults of 15 s and 10 s. On the Ubuntu laptop's slow disk the API server sometimes answered too late, both operators failed to renew their lease and exited on purpose (CloudNativePG 4 restarts, Strimzi 2). The primary-lease values keep renew + retry + the 1 s isolation timeout below the lease duration, as CloudNativePG's webhook requires. The cost is slower failover, which does not matter with one instance. Turning leader election off was rejected: two operators could run at once during an upgrade.

## Measured (2026-12-16)

The same checks ran on both machines: the Ubuntu laptop (slow HDD, 16 GB) and the Windows desktop (SSD).

| Check | Ubuntu laptop | Windows desktop |
|---|---|---|
| Operators Healthy | about 7 min (image pulls) | 1 min 42 s |
| `data` Healthy | about 5 min more | 2 min 14 s more |
| TimescaleDB | PostgreSQL 18.7, extension 2.32.0, `shared_preload_libraries = timescaledb` | same |
| Hypertable | 300 hourly rows → 2 chunks of 7 days, `time_bucket` works | same |
| Kafka | 3 keyed messages produced and consumed in order | same |
| Metrics | `cnpg_collector_up{pod="pg-1"} = 1` | same |
| All pods, memory before → after | 2,738 → 3,607 MiB | → 3,589 MiB |
| Restart (`k3d cluster stop`, `up.ps1`) | apps Healthy in 3 min 18 s; operators kept losing their lease (fixed above) | apps Healthy in 45 s; no restart in the 10 min after |

Memory of the new pods on the desktop: CloudNativePG operator 36 Mi (limit 256 Mi), Strimzi operator 237 Mi (384 Mi), Kafka broker 536 Mi (1 Gi), Topic Operator 134 Mi (256 Mi), PostgreSQL 67 Mi (512 Mi). That is about 1.0 GiB used, while their memory requests add up to about 2.3 GiB, the number that counts on the 8 GB server.

Image volume extensions work on k3d, so option C was not needed. The longer leases were checked live on the desktop (the webhook accepted them, both operators run with them); the laptop still has to repeat its restart test with them.

## Consequences

- **Memory**: measured on the laptop about 0.9 GiB more in use (2.7 → 3.6 GiB for all pods; the desktop also ends at 3.6 GiB), less than the 1.7–2.2 GB estimate. The new pods' memory requests add up to about 2.3 GiB, which is what the scheduler reserves: fine on a 16 GB laptop, tight on the 8 GB server (see the Phase 2 risks).
- **`up.ps1`**: it waits until every Argo CD app is Healthy, so a slow disk makes every start slower. Measured after a restart: 3 min 18 s on the laptop (limit 300 s), 45 s on the desktop. If the laptop comes close to the limit again, a separate proposal can make `up.ps1` wait only for the operators.
- **No high availability**: one PostgreSQL instance and one Kafka broker. A node restart means a short outage, and a lost volume means lost data. This is acceptable for a laptop and a demo server. The read replica from ARCHITECTURE.md comes when the planner UI needs it (Phase 4).
- **No backups yet**: CloudNativePG supports backups through its Barman Cloud plugin, but there is no object storage in the cluster yet. The data can be rebuilt from the dataset (task 3), so backups wait.
- **Upgrades**: PostgreSQL and TimescaleDB move by changing their digests. The `Database` resource's extension version must match the TimescaleDB image. A PostgreSQL major upgrade needs a CloudNativePG major-version upgrade procedure, not just a new image.
- **Licensing**: everything in option A is Apache-2.0 or the PostgreSQL License. Moving to option C brings in the Timescale License, which is free for self-hosted use but not OSI open source.
