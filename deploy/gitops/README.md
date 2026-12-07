# gitops

Argo CD apps (app-of-apps pattern, [ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)).

- `apps/`: one Argo CD Application per platform part or service. The `root` app syncs this folder.
- `platform/`: plain manifests that a platform Application points at.

Sync waves set the order:

| Wave | Applications |
|---|---|
| 0 | `cert-manager` |
| 1 | `cert-manager-issuers` (root CA and the `tracestock-ca` ClusterIssuer) |
| 2 | `kube-prometheus-stack` (Prometheus, Grafana), `loki`, `tempo` |
| 3 | `otel-collector` (one OTLP endpoint: `otel-collector.observability:4317` gRPC, `:4318` HTTP), `harbor` |

Platform charts take their values from `platform/<area>/<app>.yaml` through a second `ref: values` source, so the same file can be rendered locally:

```sh
helm template loki grafana-community/loki --version 21.6.6 -f deploy/gitops/platform/observability/loki.yaml
```

Harbor is at https://harbor.localhost:9443 ([ADR 0003](../../docs/adr/0003-harbor-in-cluster.md)). The user is `admin`, and the password is `tofu -chdir=deploy/tofu output -raw harbor_admin_password`.

Grafana is at https://grafana.localhost:9443. The user is `admin`, and the password is in the secret `kps-grafana` in the `observability` namespace.

## Trust the local root CA

Ingress certificates are signed by `tracestock-ca`. To stop browser warnings, export the root once and trust it for the current Windows user:

```powershell
kubectl -n cert-manager get secret tracestock-root-ca -o jsonpath='{.data.ca\.crt}' |
  ForEach-Object { [IO.File]::WriteAllBytes("$env:TEMP\tracestock-root-ca.crt", [Convert]::FromBase64String($_)) }
Import-Certificate -FilePath "$env:TEMP\tracestock-root-ca.crt" -CertStoreLocation Cert:\CurrentUser\Root
```
