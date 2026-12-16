# Phase 2 task 2: handoff note

Written on 2026-12-16 to resume Phase 2 task 2 ([phase-2.md](phase-2.md), "CloudNativePG + TimescaleDB, Strimzi Kafka") on another machine. Delete this file in the task's final commit.

## Rules for the agent resuming this

- Before every commit, show the user what changed and a proposed commit title, and wait for a yes. One approval covers one commit. Then commit and push.
- Commit titles only, no body, under 10 words. Commit as `Arash <1642826+arashzjahangiri@users.noreply.github.com>` (check `git config user.email`). Never add Claude co-author or "Generated with" lines.
- Release runs add bot commits to `main`: `git pull --rebase` before pushing.
- Every design choice inside a task gets an inside-the-box and an outside-the-box proposal, and the user approves before code.
- Never print secret values (age key, decrypted SOPS values, CA key, cosign keys, Harbor or Grafana passwords).

## Where the work is

- Branch `phase-2-task-2`, not merged. Main has none of it yet.
- Design and decisions: [ADR 0012](../adr/0012-data-platform-cloudnativepg-and-strimzi.md) (status Proposed). Option A was chosen: the official CloudNativePG PostgreSQL 18 image plus the `timescaledb-oss` extension image (image volume), both pinned by digest. Option C (our own image built with BuildKit) is the fallback and is not needed: option A works on k3d.
- Files: `deploy/gitops/apps/{cloudnative-pg,strimzi,data}.yaml`, `deploy/gitops/platform/{cloudnative-pg,strimzi,data}/`, the wave table in `deploy/gitops/README.md`.

## How it was tested (Ubuntu laptop, slow HDD, 16 GB)

The root app follows `main`, so the three apps were created by hand, pointing at the branch:

```sh
for a in cloudnative-pg strimzi data; do
  sed 's/targetRevision: main/targetRevision: phase-2-task-2/' deploy/gitops/apps/$a.yaml | kubectl apply -f -
done   # create data only after cloudnative-pg and strimzi are Synced/Healthy (it needs their CRDs)
```

Each machine has its own cluster, so on a new machine repeat this. When the branch is merged, the root app adopts the three apps; set nothing by hand then.

Results:

| Check | Result |
|---|---|
| Operators Healthy | about 7 min (image pulls) |
| `data` Healthy | about 5 min more |
| TimescaleDB | PostgreSQL 18.7, `shared_preload_libraries = timescaledb`, extension 2.32.0 in `app` |
| Hypertable | 300 hourly rows → 2 chunks of 7 days; `time_bucket` works (temporary table, dropped) |
| Kafka | 3 keyed messages produced and consumed in order on a temporary topic (deleted); clients use `kafka-kafka-bootstrap.tracestock-data:9092` |
| Metrics | `cnpg_collector_up{pod="pg-1"} = 1` in Prometheus (`kps-prometheus`) |

The smoke-test commands are in the next section.

Memory (`kubectl top`), before 2738 Mi for all pods, after 3607 Mi:

| Pod | Used | Limit |
|---|---|---|
| CloudNativePG operator | 31 Mi | 256 Mi |
| Strimzi operator | 247 Mi | 384 Mi |
| Kafka broker | 518 Mi | 1 Gi |
| Topic Operator | 150 Mi | 256 Mi |
| PostgreSQL `pg-1` | 80 Mi | 512 Mi |
| Total | ≈ 1.0 Gi | ≈ 2.4 Gi (requests ≈ 2.3 Gi, the number for the 8 GB server) |

`up.ps1` after `k3d cluster stop`:

- The restart path reached "All 14 apps are Synced and Healthy" in 3 min 18 s (limit 300 s).
- Then `images.ps1` failed: `curl` to `https://harbor.localhost:9443` exited 35 (TLS not answering yet right after the restart). This is an existing weakness, not caused by task 2; it needs a retry in `images.ps1`, as a separate change.
- The cluster took about 15 min to settle. After that the two new operators kept restarting.

## Open problem: operators lose their leader lease

On the slow disk the API server sometimes answers too late, and both operators exit on purpose:

- CloudNativePG (4 restarts): `Failed to renew lease … context deadline exceeded`, then `leader election lost`.
- Strimzi (2 restarts): same cause; its lease is 15 s with a 10 s renew deadline.
- `cert-manager-cainjector` already had 5 restarts before task 2, so the problem existed; more pods make it happen more often.
- PostgreSQL's primary has the same kind of lease (`spec.primaryLease`), which probably caused the `pg-1` restart after the reboot.

Proposed fix, waiting for the user's approval (not written yet). Inside the box, recommended: longer leases.

- CloudNativePG values: `additionalArgs: ["--leader-lease-duration=60", "--leader-renew-deadline=45"]` (flags from the operator's source, defaults 15 and 10).
- Strimzi values: `extraEnvs` with `STRIMZI_LEADER_ELECTION_LEASE_DURATION_MS=60000` and `STRIMZI_LEADER_ELECTION_RENEW_DEADLINE_MS=45000`.
- `pg` Cluster: `spec.primaryLease` with `leaseDurationSeconds: 60`, `renewDeadlineSeconds: 45`, `retryPeriodSeconds: 5` (the webhook checks lease > renew > 1.2 × retry). It applies after the primary pod restarts.
- Outside the box, not recommended: turn leader election off (one replica each), which risks two active operators during an upgrade.
- Proposed commit title: "Give data operators longer leader leases".

A fast disk (the Windows machine) may not show the problem. The fix is still wanted for the Ubuntu laptop and the 8 GB server.

## Smoke tests

```sh
kubectl -n tracestock-data exec -i pg-1 -c postgres -- psql -X -v ON_ERROR_STOP=1 -d app <<'EOF'
SHOW shared_preload_libraries;
SELECT extversion FROM pg_extension WHERE extname='timescaledb';
CREATE TABLE smoke_sales (time timestamptz NOT NULL, sku text NOT NULL, qty int NOT NULL);
SELECT create_hypertable('smoke_sales', by_range('time', INTERVAL '7 days'));
INSERT INTO smoke_sales SELECT now() - g * INTERVAL '1 hour', 'SKU-' || (g % 3), (g % 5) + 1 FROM generate_series(1, 300) g;
SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name='smoke_sales';
DROP TABLE smoke_sales;
EOF

X="kubectl -n tracestock-data exec -i kafka-dual-role-0 -c kafka --"
$X bin/kafka-topics.sh --bootstrap-server localhost:9092 --create --topic smoke-test --partitions 1 --replication-factor 1
printf 'store-1:SKU-1|sale qty=2\nstore-2:SKU-9|stock -1\n' | $X bin/kafka-console-producer.sh --bootstrap-server localhost:9092 --topic smoke-test --property parse.key=true --property key.separator='|'
$X bin/kafka-console-consumer.sh --bootstrap-server localhost:9092 --topic smoke-test --from-beginning --max-messages 2 --timeout-ms 20000 --property print.key=true
$X bin/kafka-topics.sh --bootstrap-server localhost:9092 --delete --topic smoke-test
```

Prometheus has no `wget`; query it through the API proxy: `kubectl get --raw "/api/v1/namespaces/observability/services/kps-prometheus:9090/proxy/api/v1/query?query=cnpg_collector_up"`.

## Remaining steps

1. Get approval for the lease fix, commit it to the branch, re-test a restart (operators should stop restarting).
2. Write the measured numbers into ADR 0012 and set it to Accepted; update the open risks in `phase-2.md` (memory on the 8 GB server, the restart time, the `images.ps1` Harbor retry), the task 2 row in `docs/ROADMAP.md`, and `docs/articles/phase-1/coverage.md` if a problem is worth an article.
3. Merge to `main` as one commit (proposed title "Add CloudNativePG with TimescaleDB and Strimzi Kafka"), delete this file and the branch, and let the root app adopt the three apps.

The Ubuntu laptop's cluster still runs the three apps from the branch.
