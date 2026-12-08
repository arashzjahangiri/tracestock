# tofu

Bootstraps a cluster with Argo CD and the `root` Application ([ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)), plus the secrets Argo CD cannot take from Git: the root CA, Harbor's generated passwords and the ARC GitHub App key. Everything else is synced by Argo CD from `deploy/gitops/apps`.

`deploy/k3d/up.ps1` runs it in the toolbox image ([ADR 0005](../../docs/adr/0005-toolbox-and-sops.md)), so OpenTofu needs no host install. The secrets come from `secrets/platform.enc.yaml`, decrypted with `~/.tracestock/age.key`:

| Secret | Used for |
|---|---|
| `argocd.repo_ssh_private_key` | Argo CD reads this private repo (read-only deploy key "argocd k3d (read-only)") |
| `github_app.private_key` | ARC registers runners as the App `tracestock-arc-arashzj` |
| `root_ca.crt`, `root_ca.key` | `tracestock-ca` signs every ingress certificate |

## Run by hand

```powershell
. deploy/k3d/common.ps1
Invoke-Tool tofu @('apply') -WorkDir 'deploy/tofu'
```

The Argo CD UI is at http://argocd.localhost:9080. The user is `admin`, and the password is in the secret `argocd-initial-admin-secret` in the `argocd` namespace. The Harbor admin password is `Invoke-Tool tofu @('output', '-raw', 'harbor_admin_password') -WorkDir 'deploy/tofu'`.
