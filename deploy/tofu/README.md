# tofu

Bootstraps a cluster with Argo CD and the `root` Application ([ADR 0002](../../docs/adr/0002-argo-cd-installs-the-platform.md)). Everything else is synced by Argo CD from `deploy/gitops/apps`.

## Before the first run

Argo CD reads this private repo with a read-only deploy key:

```sh
ssh-keygen -t ed25519 -N "" -C argocd@tracestock-k3d -f ~/.ssh/tracestock_argocd
gh repo deploy-key add ~/.ssh/tracestock_argocd.pub --repo arashzjahangiri/tracestock --title "argocd k3d (read-only)"
```

The local root CA lives in `~/.tracestock/ca` (`ca.crt`, `ca.key`), outside the repo, so it survives a cluster recreate. On a new machine, create it once and trust it (see `deploy/gitops/README.md`):

```sh
mkdir -p ~/.tracestock/ca && cd ~/.tracestock/ca
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 3650 \
  -subj "/CN=TraceStock local root CA" -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" -keyout ca.key -out ca.crt
```

## Run

```sh
tofu init
tofu apply
```

The UI is at http://argocd.localhost:9080. The user is `admin`, and the password is in the secret `argocd-initial-admin-secret` in the `argocd` namespace.
