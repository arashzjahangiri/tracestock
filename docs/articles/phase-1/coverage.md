# Phase 1 series: coverage tracker

Goal: a reader with a clean machine and an empty GitHub account can rebuild Phase 1 from the articles alone. Two lists check that: every problem we hit has a home article, and every one-time creation step (keys, CA, GitHub App) is written down. Tick a row when the article that owns it is published. Article numbers follow the order in [the series introduction](00-series-introduction.md).

Sources: [learning guide](../../learning/phase-1.md) ("What went wrong" sections), the [ADRs](../../adr), and the move to the Ubuntu laptop (2026-12-09 to 12-10).

## 1. Problems we hit

| # | Problem | Fix | Article | Status |
|---|---|---|---|---|
| 1 | Registry push rejected: certificate signed by an unknown authority | Trust the root CA | 1 → 10 | ✅ teased in 1 |
| 2 | Same base-image tag, different content | Pin by digest; weekly rebuild | 1 | ✅ |
| 3 | Host installs blocked by antivirus; versions drifted between machines | Toolbox image with pinned, checksummed CLIs (ADR 0005) | 3 | ✅ |
| 4 | Toolbox build failed on flaky GitHub downloads (`curl` exit 6) | Run again; the build cache keeps finished layers | 3 | ✅ |
| 5 | Linux: toolbox files owned by root; Docker socket access | Run as the host user, add the socket's group, host network | 3 | ✅ |
| 6 | Cluster did not return after a reboot: another container took the server's fixed IP | Auto-restart off; `up.ps1` starts the server first | 4 | ✅ |
| 7 | k3s shut down after a Docker restart (network policy controller) | `--disable-network-policy` | 4 | ✅ |
| 8 | `k3d cluster start` waited forever | `--timeout` on every call, a limit on every wait | 4 | ✅ |
| 9 | Linux: k3s needs more inotify instances than the default 128 | `fs.inotify.max_user_instances=512` | 4 | ✅ |
| 10 | The age key in the repo: repo access is secret access | Keep the repo private; how to rotate | 5 | ✅ |
| 11 | OpenTofu state stores generated passwords in plain text | Write-only attributes (`secret_wo`) | 5 | ✅ |
| 12 | Grafana logged everyone out: chart invents a password on every render | OpenTofu `random_password` → Secret | 6, 7 | ✅ |
| 13 | Fresh cluster half installed on a slow machine: `root` used up its sync retries | Retry budget of ~30 min on `root` | 6, 8 | ✅ |
| 14 | A fix in creation-only code did not reach the running cluster | Apply it, and say so | 6 | ✅ |
| 15 | Git deployed a tag that only the other machine's Harbor had | `images.ps1` rebuilds missing tags (ADR 0010) | 8 | ✅ |
| 16 | `harbor.localhost:9443` must mean the same from laptop, nodes and pods | Same ports inside, CoreDNS rewrite, hostAliases (ADR 0006) | 9, 12 | ✅ |
| 17 | Ports published on `0.0.0.0`: UIs reachable from the Wi-Fi | Loopback only (ADR 0006) | 9 | ✅ |
| 18 | Docker Desktop refused to bind the gateway address | Same ports inside the cluster instead | 9 | ✅ |
| 19 | `curl` maps every `*.localhost` to 127.0.0.1, so in a pod it calls itself (hit twice) | `--resolve` with the `getent` answer | 9, 15 | ✅ |
| 20 | **A new CA on every rebuild** broke the trust you had set up | CA stored in SOPS, loaded by OpenTofu | 10 | ✅ |
| 21 | **Windows `curl`: `CRYPT_E_NO_REVOCATION_CHECK`** | Private CA has no revocation list; `--ssl-no-revoke` | 10 | ✅ |
| 22 | **Linux has no single trust store**: Chrome worked, Firefox still warned | `trust.ps1` adds the CA to every NSS store, the system store and Docker; `up.ps1` runs it | 10 | ✅ |
| 23 | **Chrome's `~/.pki/nssdb` did not exist** on a fresh machine; browsers read stores only at startup | Create the store; restart the browser | 10 | ✅ |
| 24 | **"Why does Argo CD show no warning?"** It is plain HTTP on 9080 | Explain HTTP vs HTTPS ingress | 10 | ✅ |
| 25 | **The CA private key can sign any name** your machine trusts | Key only in SOPS; how to remove the CA; optional name constraints | 10 | ✅ |
| 26 | "No data" in Grafana Explore | Every data source needs a query | 11 | ✅ |
| 27 | ~1,700 log lines/hour from health probes | `Microsoft.AspNetCore: Warning` | 11 | ✅ |
| 28 | Harbor chart invents internal secrets | `harbor-secrets` from OpenTofu; render twice, diff 0 | 12 | ✅ |
| 29 | Harbor's Postgres killed by a 1 s liveness probe on a slow disk → pushes got HTTP 500 | Probe timeout 10 s, 6 failures | 12 | ✅ |
| 30 | Signing failed: Harbor serves no image while its scan runs (`PROJECTPOLICYVIOLATION`) | Release waits for the scan | 12, 15 | ✅ |
| 31 | Harbor project and robot can only be made after Harbor runs; fresh cluster got 401 | Second OpenTofu stage after the platform is healthy | 12 | ✅ |
| 32 | Two clusters registered the same runner set; a job ran on the wrong machine | One cluster at a time; images rebuilt per machine | 13 | ✅ |
| 33 | Runner template must be live before the job starts | `sync.ps1` after such pushes | 13 | ✅ |
| 34 | YAML `: ` inside `run:` made a workflow invisible | Use `run: \|` blocks | 15 | ✅ |
| 35 | Weekly rebuild of the same commit gave "nothing to commit" | Tag `sha-<commit>-r<run>` | 15 | ✅ |
| 36 | Keyless signing would publish image names to a public log | Own key pair; empty signing config | 15 | ✅ |
| 37 | Bot deploy commit on `main`: the next push is rejected | `git pull` before pushing | 15 | ✅ |
| 38 | 37 Medium findings in the base image | Chiseled base, weekly rebuild, daily re-scan (ADR 0009) | 16 | ✅ |
| 39 | Privileged Docker-in-Docker runners | Removed; .NET builds without Docker (ADR 0009) | 16 | ✅ |
| 40 | New machine: no git identity, no PowerShell | Checklist in the final article | 17 | ✅ |
| 41 | Grafana killed by its liveness probe while starting slowly after a reboot (`CrashLoopBackOff`, `up.ps1` "Apps not ready") | `livenessProbe.failureThreshold: 30` | 11 | ✅ |
| 42 | Release waited forever: Harbor dropped scan-on-push when Trivy was busy | The wait asks for a scan after a minute with none; robot gets `scan` `create`; `curl --max-time` | 15 | ✅ |

## 2. One-time creation steps (from scratch)

These were done by hand once, and every doc assumes they exist. A clean rebuild needs each one, with exact commands.

| Step | What to record | Article | Status |
|---|---|---|---|
| Create the root CA | ECDSA P-256, 10 years, `CN=TraceStock local root CA`, `CA:TRUE`, key usage Certificate Sign; how it gets into `platform.enc.yaml` (`root_ca.crt`, `root_ca.key`) | 10 | ✅ |
| Generate the age key and `.sops.yaml` | `age-keygen`; the recipient in `.sops.yaml`; `secrets/age.key` | 5 | ✅ |
| Create `secrets/platform.enc.yaml` | Every key it holds and what reads it (`deploy/tofu/secrets.tf`) | 5 | ✅ |
| Argo CD deploy key | `ssh-keygen`, add as a read-only deploy key in GitHub | 5 | ✅ |
| GitHub App for ARC | Permissions (Actions read, Administration/runners, Metadata), install on one repo, app ID, installation ID, private key | 13 | ✅ |
| Cosign key pair | `cosign generate-key-pair`; private key + password in SOPS; `deploy/cosign/cosign.pub` committed | 15 | ✅ |
| Generated by OpenTofu, nothing to do | Grafana and Harbor admin passwords, Harbor secrets, CI robot | 6, 12 | — |
