# gitops

Argo CD apps (app-of-apps pattern, [ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)).

- `apps/`: one Argo CD Application per platform part or service. The `root` app syncs this folder.
- `platform/`: plain manifests that a platform Application points at.

Sync waves set the order:

| Wave | Applications |
|---|---|
| 0 | `cert-manager` |
| 1 | `cert-manager-issuers` (root CA and the `tracestock-ca` ClusterIssuer) |

## Trust the local root CA

Ingress certificates are signed by `tracestock-ca`. To stop browser warnings, export the root once and trust it for the current Windows user:

```powershell
kubectl -n cert-manager get secret tracestock-root-ca -o jsonpath='{.data.ca\.crt}' |
  ForEach-Object { [IO.File]::WriteAllBytes("$env:TEMP\tracestock-root-ca.crt", [Convert]::FromBase64String($_)) }
Import-Certificate -FilePath "$env:TEMP\tracestock-root-ca.crt" -CertStoreLocation Cert:\CurrentUser\Root
```
