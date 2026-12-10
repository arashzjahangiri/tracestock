# k3d

The local cluster `tracestock` (ADR 0001, ADR 0003). The scripts below cover every day-to-day action, and each stops at the first error. They run every CLI in the toolbox image, so the host needs only Docker, PowerShell 7, git and `~/.tracestock/age.key` ([deploy/toolbox](../toolbox/README.md)).

| When | Run | Typical time |
|---|---|---|
| Any time, or after a reboot / Docker restart | `pwsh deploy/k3d/up.ps1` | about 8 s if healthy, about 1 min after a Docker restart |
| Start from scratch | `pwsh deploy/k3d/up.ps1 -Recreate` | 5–7 min with warm caches, about 9 min cold |
| After `git push` | `pwsh deploy/k3d/sync.ps1` | under 1 min when nothing fails |
| Demo and end-to-end check: release → Harbor → Argo CD → trace | `pwsh deploy/k3d/demo.ps1` ([guide](../../docs/demos/p1-platform.md)) | about 2.5 min |
| Log in to a UI | `pwsh deploy/k3d/credentials.ps1 argocd` (or `grafana`, `harbor`; no name = all) | a few seconds |
| Trust the root CA in the browsers, the system and Docker (Linux; `up.ps1` already runs it) | `pwsh deploy/k3d/trust.ps1` ([guide](../../docs/new-machine.md#3-one-time-steps-for-https-and-docker-push)) | instant when done; under 1 min on a new machine |
| Build the deployed images this Harbor lacks, for example after a release on another machine (`up.ps1` already runs it) | `pwsh deploy/k3d/images.ps1` ([ADR 0010](../../docs/adr/0010-rebuild-missing-images-per-machine.md)) | instant when nothing is missing; about 80 s per image

## Why the scripts exist

- **Restart order.** Docker restarts containers in random order, and another container can take the server's fixed IP `172.28.0.3`. `up.ps1` turns Docker's auto-restart off for the cluster and starts the server first.
- **No waiting forever.** `k3d cluster start` waits forever by default; the scripts pass `--timeout` and cap every wait.
- **Faster rebuilds.** Four pull-through caches (`docker.io`, `quay.io`, `ghcr.io`, `registry.k8s.io`) run outside the cluster on ports 5101–5104, with their data in the Docker volumes `tracestock-*-cache`. A recreate pulls images from local disk.
- **Faster GitOps.** Argo CD checks Git every 30 s, and `sync.ps1` forces an immediate check, then waits until every app has reconciled the pushed commit.

k3s runs with `--disable-network-policy`: its network policy controller hit a netlink race after a Docker restart and shut k3s down. NetworkPolicies are not enforced on the local cluster.
