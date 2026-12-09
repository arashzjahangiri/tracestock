# Run TraceStock on a new machine

Everything except Docker, PowerShell 7 and git comes from the repo: the CLIs run in the toolbox image ([ADR 0005](adr/0005-toolbox-and-sops.md)), and the secrets are in `secrets/`. Run one cluster at a time across your machines: every cluster registers the same CI runner set `tracestock-k3d`.

## 1. Install the basics

| | Windows 11 | Kubuntu 24.04 |
|---|---|---|
| Docker | Docker Desktop | Docker Engine ([docs.docker.com/engine/install/ubuntu](https://docs.docker.com/engine/install/ubuntu/)), then `sudo usermod -aG docker $USER` and log in again |
| PowerShell 7 | `winget install Microsoft.PowerShell` | `sudo snap install powershell --classic` |
| git + GitHub access | `winget install Git.Git GitHub.cli`, then `gh auth login` | `sudo apt install git gh`, then `gh auth login` |

Kubuntu only: k3s needs more inotify instances than the default.

```sh
printf 'fs.inotify.max_user_instances=512\nfs.inotify.max_user_watches=524288\n' | sudo tee /etc/sysctl.d/99-k3d.conf
sudo sysctl --system
```

## 2. Clone and start

```sh
gh repo clone arashzjahangiri/tracestock
cd tracestock
pwsh deploy/k3d/up.ps1
```

The first run builds the toolbox image (about 1 minute), copies `secrets/age.key` to `~/.tracestock/age.key`, creates the cluster and bootstraps it (about 9 minutes while the image caches fill; about 6 minutes after that).

## 3. One-time steps for HTTPS and `docker push`

The UIs use certificates from the TraceStock root CA, so each machine must trust that CA once. The CA stays the same across cluster rebuilds ([ADR 0005](adr/0005-toolbox-and-sops.md)), so a rebuild needs nothing new. Argo CD uses plain HTTP on 9080, so it never shows a certificate warning.

**Linux** (Ubuntu, Kubuntu):

```sh
pwsh deploy/k3d/trust.ps1
```

Linux has no single trust store, so the script adds the CA to each one: Chrome, every Firefox profile (deb, snap or flatpak), the system store (curl, git, .NET, Python) and Docker (`/etc/docker/certs.d`, no restart needed), plus the `harbor.localhost` hosts line for `docker push`. It asks for your sudo password once, skips what is already done, and runs `certutil` in the toolbox, so nothing needs to be installed. Then quit Chrome and Firefox completely and start them again. Run it again after you create a new Firefox profile.

**Windows**: export the CA, then run two commands in an admin Command Prompt and restart Docker Desktop (`docker desktop restart`):

```powershell
. deploy/k3d/common.ps1
Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml') |
  Set-Content -NoNewline (Join-Path ([IO.Path]::GetTempPath()) 'tracestock-root-ca.crt')
```

```cmd
certutil -addstore -f Root %TEMP%\tracestock-root-ca.crt
(echo.& echo 127.0.0.1 harbor.localhost)>> C:\Windows\System32\drivers\etc\hosts
```

Chrome and Edge use the Windows store. Firefox has its own: Settings → Privacy & Security → Certificates → View Certificates → Authorities → Import.

## 4. Log in

```sh
pwsh deploy/k3d/credentials.ps1          # Argo CD, Grafana and Harbor: URL, user, password
```

| UI | URL |
|---|---|
| Argo CD | http://argocd.localhost:9080 |
| Grafana | https://grafana.localhost:9443 |
| Harbor | https://harbor.localhost:9443 |

Every port listens on `127.0.0.1` only ([ADR 0006](adr/0006-loopback-ports-and-in-cluster-routing.md)). Passwords change on every recreate.

## Status

Windows 11 + Docker Desktop is tested end to end. Ubuntu 24.04 with Docker Engine runs the cluster and the release pipeline (tested 2026-12-09). On a slow disk (a laptop HDD) the first `up.ps1` takes over 20 minutes, and a fresh cluster needs one Release run before `ingestion-api` is healthy: `gh workflow run release.yml`, then `pwsh deploy/k3d/sync.ps1`.
