# tofu

Bootstraps a cluster with Argo CD and the `root` Application ([ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)). Everything else is synced by Argo CD from `deploy/gitops/apps`.

## Before the first run

Argo CD reads this private repo with a read-only deploy key:

```sh
ssh-keygen -t ed25519 -N "" -C argocd@tracestock-k3d -f ~/.ssh/tracestock_argocd
gh repo deploy-key add ~/.ssh/tracestock_argocd.pub --repo arashzjahangiri/tracestock --title "argocd k3d (read-only)"
```

## Run

```sh
tofu init
tofu apply
```

The UI is at http://argocd.localhost:9080. The user is `admin`, and the password is in the secret `argocd-initial-admin-secret` in the `argocd` namespace.
