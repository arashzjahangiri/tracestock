# Run TraceStock on a new machine

Everything except Docker, PowerShell 7, git and the GitHub CLI (`gh`, used to start and watch releases) comes from the repo: the CLIs run in the toolbox image ([ADR 0005](adr/0005-toolbox-and-sops.md)), and the secrets are in `secrets/`. Run one cluster at a time across your machines: every cluster registers the same CI runner set `tracestock-k3d`.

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

**Linux** (Ubuntu, Kubuntu): nothing to do. At the end of every run, `up.ps1` calls `deploy/k3d/trust.ps1`, which adds the CA where it is missing:

| Store | Used by | Needs sudo |
|---|---|---|
| `~/.pki/nssdb` and every Firefox profile (deb, snap, flatpak) | Chrome, Firefox | no |
| `/usr/local/share/ca-certificates` | curl, git, .NET, Python | yes |
| `/etc/docker/certs.d/harbor.localhost:9443` | `docker push` (no restart needed) | yes |
| `127.0.0.1 harbor.localhost` in `/etc/hosts` | the Docker daemon | yes |

On a new machine `up.ps1` asks for your sudo password once; after that it checks in milliseconds and starts no container, because `~/.tracestock/trusted` remembers the browser stores already done. A new Firefox profile is picked up on the next `up.ps1`. Quit Chrome and Firefox completely and start them again after the first run. Without a terminal (or if you cancel the password prompt) `up.ps1` still finishes and prints a hint; run `pwsh deploy/k3d/trust.ps1` yourself then.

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

Windows 11 + Docker Desktop is tested end to end. Ubuntu 24.04 with Docker Engine runs the cluster and the release pipeline (tested 2026-12-09). On a slow disk (a laptop HDD) the first `up.ps1` takes over 20 minutes,. A fresh cluster, or a release made on another machine, needs no extra step: `up.ps1` builds any deployed image that this Harbor lacks ([ADR 0010](adr/0010-rebuild-missing-images-per-machine.md)).
