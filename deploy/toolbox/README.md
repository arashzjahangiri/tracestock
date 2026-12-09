# toolbox

One image with every CLI the platform scripts use: OpenTofu, kubectl, Helm, k3d, sops, age, cosign and certutil ([ADR 0005](../../docs/adr/0005-toolbox-and-sops.md)). Versions are pinned in the `Dockerfile`, and each download is checked against the publisher's checksum. `deploy/k3d/common.ps1` builds it on first use and runs every tool through it.

## New machine

See [docs/new-machine.md](../../docs/new-machine.md) (Windows 11 and Kubuntu 24.04). In short: install Docker, PowerShell 7 and git, clone, run `pwsh deploy/k3d/up.ps1`. The age key is committed as `secrets/age.key`, so the repo must stay private.

## Run a tool by hand

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('get', 'nodes')
Invoke-Tool sops @('edit', '/work/secrets/platform.enc.yaml')
```

## Secrets

`secrets/platform.enc.yaml` holds the Argo CD deploy key, the GitHub App key and the root CA. Only values are encrypted, so key names stay readable in diffs. To change one, run `sops edit`, commit, then `up.ps1` or `tofu apply`.
