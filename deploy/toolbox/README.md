# toolbox

One image with every CLI the platform scripts use: OpenTofu, kubectl, Helm, k3d, sops and age ([ADR 0005](../../docs/adr/0005-toolbox-and-sops.md)). Versions are pinned in the `Dockerfile`, and each download is checked against the publisher's checksum. `deploy/k3d/common.ps1` builds it on first use and runs every tool through it.

## New machine

You need Docker, PowerShell 7, git, this repo and the age key.

1. Put the age key at `~/.tracestock/age.key` (from your password manager).
2. Run `pwsh deploy/k3d/up.ps1`. It builds the toolbox, creates the cluster, and OpenTofu decrypts `secrets/platform.enc.yaml`.
3. One-time admin steps for HTTPS and `docker push`: see `deploy/gitops/README.md`.

## Run a tool by hand

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('get', 'nodes')
Invoke-Tool sops @('edit', '/work/secrets/platform.enc.yaml')
```

## Secrets

`secrets/platform.enc.yaml` holds the Argo CD deploy key, the GitHub App key and the root CA. Only values are encrypted, so key names stay readable in diffs. To change one, run `sops edit`, commit, then `up.ps1` or `tofu apply`.
