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

## 3. One-time admin steps for HTTPS and `docker push`

Export the root CA from the encrypted secrets (no cluster needed):

```powershell
. deploy/k3d/common.ps1
Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml') |
  Set-Content -NoNewline (Join-Path ([IO.Path]::GetTempPath()) 'tracestock-root-ca.crt')
```

**Windows**, in an admin Command Prompt, then restart Docker Desktop (`docker desktop restart`):

```cmd
certutil -addstore -f Root %TEMP%\tracestock-root-ca.crt
(echo.& echo 127.0.0.1 harbor.localhost)>> C:\Windows\System32\drivers\etc\hosts
```

**Kubuntu** (Docker picks up `certs.d` without a restart):

```sh
ca=/tmp/tracestock-root-ca.crt
echo "127.0.0.1 harbor.localhost" | sudo tee -a /etc/hosts
sudo mkdir -p /etc/docker/certs.d/harbor.localhost:9443 && sudo cp $ca /etc/docker/certs.d/harbor.localhost:9443/ca.crt
sudo cp $ca /usr/local/share/ca-certificates/tracestock-root-ca.crt && sudo update-ca-certificates
# Chrome/Chromium use their own store in ~/.pki/nssdb, which may not exist yet:
sudo apt install libnss3-tools
mkdir -p ~/.pki/nssdb && [ -f ~/.pki/nssdb/cert9.db ] || certutil -d sql:$HOME/.pki/nssdb -N --empty-password
certutil -d sql:$HOME/.pki/nssdb -A -t "C,," -n tracestock -i $ca
```

Then quit Chrome completely (every window) and start it again; until then it shows "Your connection is not private". Argo CD uses plain HTTP on 9080, so it never shows the warning.

Firefox has its own store too: Settings → Privacy & Security → Certificates → View Certificates → Authorities → Import.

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
