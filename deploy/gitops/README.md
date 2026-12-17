# gitops

Argo CD apps (app-of-apps pattern, [ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)).

- `apps/`: one Argo CD Application per platform part or service. The `root` app syncs this folder.
- `platform/`: plain manifests that a platform Application points at.

Sync waves set the order:

| Wave | Applications |
|---|---|
| 0 | `cert-manager` |
| 1 | `cert-manager-issuers` (root CA and the `tracestock-ca` ClusterIssuer) |
| 2 | `kube-prometheus-stack` (Prometheus, Grafana), `loki`, `tempo`, `cloudnative-pg` and `strimzi` (data operators; `strimzi` also creates the `tracestock-data` namespace, [ADR 0012](../../docs/adr/0012-data-platform-cloudnativepg-and-strimzi.md)) |
| 3 | `data` (PostgreSQL 18 with TimescaleDB as `pg`, Kafka as `kafka`, in `tracestock-data`), `otel-collector` (one OTLP endpoint: `otel-collector.observability:4317` gRPC, `:4318` HTTP), `harbor`, `arc-controller` |
| 4 | `arc-runners` (runner scale set `tracestock-k3d`, [ADR 0004](../../docs/adr/0004-arc-runners-with-dind.md)), `buildkit` (rootless image builder, [ADR 0011](../../docs/adr/0011-rootless-buildkit-image-builder.md)) |
| 10 | TraceStock services: `ingestion-api` and `erp-mock` (charts in `deploy/helm`, [ADR 0007](../../docs/adr/0007-hand-written-helm-charts.md)), `datasets` (the F1 load Job in `tracestock-data`, [ADR 0013](../../docs/adr/0013-python-services-and-the-f1-dataset.md)). Apps that run our own images carry `tracestock.io/our-images: "true"`, so `up.ps1` waits for them only after `images.ps1` |

Platform charts take their values from `platform/<area>/<app>.yaml` through a second `ref: values` source, so the same file can be rendered locally:

```sh
helm template loki grafana-community/loki --version 21.6.6 -f deploy/gitops/platform/observability/loki.yaml
```

Harbor is at https://harbor.localhost:9443 ([ADR 0003](../../docs/adr/0003-harbor-in-cluster.md)). The user is `admin`, and the password is `Invoke-Tool tofu @('output', '-raw', 'harbor_admin_password') -WorkDir 'deploy/tofu'` (after `. deploy/k3d/common.ps1`).

Grafana is at https://grafana.localhost:9443. The user is `admin`, and the password is in the secret `grafana-admin` in the `observability` namespace (made by OpenTofu, `deploy/tofu/grafana.tf`). Or run `pwsh deploy/k3d/credentials.ps1 grafana`.

## Trust the local root CA and reach Harbor from Windows

Ingress certificates are signed by `tracestock-ca`. Browsers and `docker push` need the root CA in the Windows Trusted Root store, and Docker Desktop needs a hosts entry for `harbor.localhost`. Export the root:

```powershell
kubectl -n cert-manager get secret tracestock-root-ca -o jsonpath='{.data.ca\.crt}' |
  ForEach-Object { [IO.File]::WriteAllBytes("C:\Users\Public\tracestock-root-ca.crt", [Convert]::FromBase64String($_)) }
```

Then, in an admin shell:

```cmd
certutil -addstore -f Root C:\Users\Public\tracestock-root-ca.crt
(echo.& echo 127.0.0.1 harbor.localhost)>> C:\Windows\System32\drivers\etc\hosts
```

Restart Docker Desktop (`docker desktop restart`) so it loads the CA.
