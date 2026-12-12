# 17. End to End: A One-Command Demo and the Lessons Learned

*Part 17 of the series "Building a Production-Grade Platform on Your Laptop". How a clean machine becomes the whole platform with one command, how one changed line travels from your editor to a signed, running pod, and what building all of it taught us.*

## Where we are

Sixteen articles built the platform one part at a time. A platform is only useful when its parts work together and someone else can start it. This last article starts from a **clean machine**, follows **one command** through every part the series built, runs a **demo** from a code change to a signed, traced pod, and ends with **the lessons**: every real problem we hit, one line each, with the article that tells the full story.

## A clean-machine checklist

The project's guide for this is `docs/new-machine.md`, and everything below comes from it. The idea from Article 3 holds: a machine needs only **Docker, PowerShell 7, git and the GitHub CLI (`gh`)**, because every other tool runs in the toolbox image. `gh` is needed only to start and watch releases from the terminal, as `demo.ps1` does.

### 1. Install the three basics

On **Windows 11**:

- **Docker**: Docker Desktop.
- **PowerShell 7**: `winget install Microsoft.PowerShell`.
- **git and the GitHub CLI**: `winget install Git.Git GitHub.cli`, then `gh auth login`.

On **Ubuntu or Kubuntu 24.04**:

- **Docker**: Docker Engine, from docs.docker.com/engine/install/ubuntu, then `sudo usermod -aG docker $USER` and log in again. This adds you to the `docker` group, which owns the Docker socket, so you can use Docker without `sudo`.
- **PowerShell 7**: `sudo snap install powershell --classic`.
- **git and the GitHub CLI**: `sudo apt install git gh`, then `gh auth login`.

The **GitHub CLI** (`gh`) is GitHub's command-line tool. `gh auth login` connects it to your account once, and git uses the same login for `clone` and `push`. The demo script uses `gh` to start and watch workflow runs.

On Linux, also raise one kernel limit. k3s (Article 4) watches many files, and the default of 128 "inotify instances" is too low:

```sh
printf 'fs.inotify.max_user_instances=512\nfs.inotify.max_user_watches=524288\n' | sudo tee /etc/sysctl.d/99-k3d.conf
sudo sysctl --system
```

The file in `/etc/sysctl.d` is read at every boot, and `sysctl --system` loads it now.

### 2. The two things a new machine was missing

When the project moved to a new Linux laptop, two basics were missing, and both stop you before any platform code runs.

**No PowerShell.** Every script starts with `pwsh`, so the first command fails with `pwsh: command not found`. Nothing in the repository can fix that, because the helpers are themselves PowerShell scripts. That is why PowerShell is on the short list of host installs.

**No git identity.** git writes an author name and email into every commit. A fresh machine has neither, and the first `git commit` stops with this message (from git 2.43):

```text
Author identity unknown

*** Please tell me who you are.

Run

  git config --global user.email "you@example.com"
  git config --global user.name "Your Name"

to set your account's default identity.
Omit --global to set the identity only in this repository.
```

Set it with the email GitHub knows for you, so your commits link to your account. On the project's laptop it is set without `--global`, so it lives only in the repository's `.git/config`; either works. You need it because the platform is driven by commits: the demo starts with one, and `deploy/k3d/sync.ps1` refuses to run until your `HEAD` equals `origin/main`.

Check all three before you clone:

```sh
docker version
pwsh --version
git config user.email
```

### 3. Clone, and know where the key comes from

```sh
gh repo clone <your-account>/tracestock
cd tracestock
```

The repository holds one file that must never leave a private repository: `secrets/age.key`. As Article 5 explained, `secrets/platform.enc.yaml` is encrypted with SOPS for the age public key in `.sops.yaml`, and the matching private key is committed, so a fresh clone can decrypt everything. The cost: read access to the repository is read access to every secret.

If you build your own copy instead of cloning this one, you create the key material once yourself: the age key and secrets file (Article 5), the root CA (Article 10), the GitHub App for the runners (Article 13) and the signing key pair (Article 15).

## The one command

```sh
pwsh deploy/k3d/up.ps1
```

On a fresh clone, this builds the toolbox, creates the cluster, installs the platform, configures the registry, fills it with the deployed images and sets up certificate trust. The guide measures about 1 minute for the toolbox and about 9 minutes for the first cluster while the image caches fill, then about 6 minutes for later rebuilds. On the Linux laptop with its spinning hard disk, the first run took over 20 minutes.

```mermaid
flowchart TB
    tb["Toolbox image<br/>(Article 3)"] --> key["age key to ~/.tracestock<br/>(Article 5)"]
    key --> k3d["k3d cluster from cluster.yaml<br/>(Article 4)"]
    k3d --> tofu["OpenTofu: secrets, CA, Argo CD, root app<br/>(Articles 6, 10)"]
    tofu --> argo["Argo CD sync waves:<br/>cert-manager, observability, Harbor, ARC<br/>(Articles 8 to 13)"]
    argo --> harbor["Second OpenTofu stage:<br/>Harbor project and CI robot (Article 12)"]
    harbor --> images["images.ps1: build any deployed<br/>image Harbor lacks (ADR 0010)"]
    images --> svc["Wave 10: ingestion-api<br/>(Article 14)"]
    svc --> trust["trust.ps1: trust the root CA<br/>(Article 10)"]
```

Here is the same run in the words of `deploy/k3d/up.ps1`.

### Toolbox, key and cluster

```powershell
. "$PSScriptRoot/common.ps1"

$ageKey = Join-Path $TraceStockHome 'age.key'
if (-not (Test-Path $ageKey)) {
    New-Item -ItemType Directory -Force $TraceStockHome | Out-Null
    Copy-Item (Join-Path $RepoRoot 'secrets/age.key') $ageKey
    Write-Step "Copied secrets/age.key to $ageKey"
}

New-MissingCaches
# ...
    Invoke-Tool k3d @('cluster', 'create', '--config', '/work/deploy/k3d/cluster.yaml', '--timeout', '180s') | Out-Null
    Update-ToolboxKubeconfig
    Disable-AutoRestart
    Wait-Nodes
    Write-Step 'Bootstrapping Argo CD with OpenTofu'
    Invoke-Tool tofu @('init', '-input=false', '-no-color') -WorkDir 'deploy/tofu' | Out-Null
    Invoke-Tool tofu @('apply', '-auto-approve', '-input=false', '-no-color') -WorkDir 'deploy/tofu' | Out-Null
    $appTimeout = 900
```

- **`. "$PSScriptRoot/common.ps1"`** loads the helpers. Loading it runs `Get-ToolboxImage` (Article 3), which builds the toolbox image if no image matches the Dockerfile's hash.
- **`Copy-Item ... age.key`** puts the committed key in `~/.tracestock`, where `Invoke-Tool` mounts it and points `SOPS_AGE_KEY_FILE` at it.
- **`New-MissingCaches`** creates the four pull-through image caches (Article 4).
- **`k3d cluster create ... --timeout 180s`** builds the cluster from `cluster.yaml`, with a limit on the wait. **`Disable-AutoRestart`** keeps Docker from restarting the nodes in random order after a reboot.
- **`tofu apply`** in `deploy/tofu` is the first OpenTofu stage (Article 6). It decrypts the secrets through SOPS (Article 5) and creates the Kubernetes Secrets the platform needs: the root CA (Article 10), Grafana's and Harbor's generated passwords, the GitHub App key and the signing key. Then it installs Argo CD and the `root` application, and its job is done (ADR 0002).
- **`$appTimeout = 900`** gives a new cluster 15 minutes to become healthy.

On an existing cluster, the other branch of the same `if` checks the node containers and the API's `/readyz`, and restarts the cluster, server first, only when something is wrong (Article 4).

### Argo CD installs the platform in waves

From here, the script installs nothing. Argo CD reads `deploy/gitops/apps` and applies each Application in the order of its `sync-wave` annotation (Article 8):

- **Wave 0**: cert-manager. **Wave 1**: the issuers that turn the root CA into HTTPS certificates (Article 10).
- **Wave 2**: Prometheus and Grafana, Loki and Tempo (Article 11).
- **Wave 3**: the OpenTelemetry Collector, Harbor and the ARC controller (Articles 11 to 13).
- **Wave 4**: the runner scale set `tracestock-k3d` and the rootless BuildKit daemon.
- **Wave 10**: `ingestion-api`, the service (Article 14).

The script waits, in a specific order:

```powershell
$robotSecret = try { Invoke-Tool kubectl @('-n', 'arc-runners', 'get', 'secret', 'harbor-robot-ci', '-o', 'name') } catch { $null }
$configureHarbor = -not $exists -or -not $robotSecret
Wait-Apps -TimeoutSeconds $appTimeout -PlatformOnly
if ($configureHarbor) {
    Write-Step 'Configuring Harbor project and CI robot'
    Invoke-Tool tofu @('init', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
    Invoke-Tool tofu @('apply', '-auto-approve', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
}

& "$PSScriptRoot/images.ps1"

Wait-Apps -TimeoutSeconds $appTimeout

try { & "$PSScriptRoot/trust.ps1" -Auto }
catch { Write-Step "Could not trust the root CA ($($_.Exception.Message)); run pwsh deploy/k3d/trust.ps1" }
```

- **`$robotSecret`** looks for the CI robot's Secret. If it exists, the second stage already ran, and the healthy path skips it.
- **`Wait-Apps -PlatformOnly`** waits until every application is `Synced` and `Healthy`, **except** those in the `tracestock` namespace. Their images come from Harbor, which is empty on a fresh cluster, so waiting for them here would never end. That exact bug was fixed in commit `0f42f79`.
- **`deploy/tofu/harbor`** is the second OpenTofu stage (Article 12). Harbor's project and robot account can only be created through Harbor's own API, which exists only after Argo CD has started Harbor.
- **`images.ps1`** (ADR 0010) asks this Harbor whether each deployed tag exists **and** carries a cosign signature. A missing one is built from its commit in a .NET SDK container, pushed with the CI robot, scanned and signed with the same key and settings as the release pipeline (Article 15). When nothing is missing, it costs one anonymous Harbor call per chart.
- **The second `Wait-Apps`** now includes the service: wave 10 pulls the signed image, Harbor checks the signature, and Kubernetes waits for the readiness probe (Article 14).
- **`trust.ps1 -Auto`** adds the root CA to every Linux trust store: the browsers, the system, Docker, plus an `/etc/hosts` line for `harbor.localhost` (Article 10). It asks for sudo once on a new machine. On Windows it returns quietly; `docs/new-machine.md` lists the manual steps. A trust failure never fails the cluster start.

The script ends with `Done in mm:ss`. The project's notes measured about 8 seconds for a healthy cluster on the Windows desktop; Article 4 showed a real healthy run ending `Done in 00:15`.

To log in, run `pwsh deploy/k3d/credentials.ps1`. It prints the URL, user and password for Argo CD (http://argocd.localhost:9080), Grafana (https://grafana.localhost:9443) and Harbor (https://harbor.localhost:9443). Every port listens on `127.0.0.1` only (Article 9).

## The demo: one change, all the way through

Now the part the series was for. The service's endpoint is in `src/Ingestion.Api/Program.cs`:

```csharp
app.MapGet("/hello", (IOptions<BuildOptions> build) => new HelloResponse(
    "Hello from TraceStock ingestion",
    build.Value.Version,
    Activity.Current?.TraceId.ToString()));
```

- **`"Hello from TraceStock ingestion"`** is the message. Change it.
- **`build.Value.Version`** comes from the variable `Build__Version`, which the chart fills from `image.tag` in `deploy/helm/ingestion-api/values.yaml`, so the answer names the build that serves it.
- **`Activity.Current?.TraceId`** is the request's trace ID (Article 11).

### Push and watch the release

```sh
git commit -am "Change the hello message"
git push
gh run watch
```

The push touched `src/**`, which is in the `paths` filter of `.github/workflows/release.yml`, so GitHub queues the Release workflow, and `gh run watch` lets you pick the run and follow it. Its steps, each from an earlier article:

1. **The job lands on `tracestock-k3d`.** The ARC listener in your cluster, which keeps asking GitHub for work, starts an unprivileged runner pod (Article 13).
2. **Build and test**: `dotnet test` runs first; a failing test stops everything.
3. **Build and push the image**: `dotnet publish /t:PublishContainer` builds without Docker and pushes to Harbor with the tag `sha-<commit>-r<run number>` (Article 15).
4. **Sign**: the `sign-image` action waits for Harbor's scan, then signs the image by digest with cosign and verifies it (Articles 12 and 15).
5. **Deploy through Git**: the job rewrites the `tag:` line in `values.yaml` and commits `Deploy ingestion-api sha-…` to `main`.

The project's notes put a release at about 1.5 minutes.

### Signature, rollout, answer

```sh
git pull
grep 'tag:' deploy/helm/ingestion-api/values.yaml
curl -s -k --resolve harbor.localhost:9443:127.0.0.1 \
  "https://harbor.localhost:9443/api/v2.0/projects/tracestock/repositories/ingestion-api/artifacts/<tag>?with_accessory=true"
pwsh deploy/k3d/sync.ps1
curl -s --resolve ingestion.localhost:9080:127.0.0.1 http://ingestion.localhost:9080/hello
```

- **`git pull`** fetches the bot's deploy commit. Without it, your next push is rejected (Article 15).
- **The Harbor call** needs no password, because the `tracestock` project allows anonymous pulls; `images.ps1` makes the same call. In the answer, `accessories` lists `signature.cosign` and `sbom.harbor`.
- **`sync.ps1`** (Article 8) asks Argo CD to read Git now instead of within 30 seconds, then waits until every application has reconciled the commit. On a slow disk the wait can take a few minutes, and a line such as `Unable to connect to the server ... Client.Timeout exceeded` may appear: that is one poll that timed out and is retried, not a failure. The run ends with `All 12 apps are Synced and Healthy`. Argo CD changes one field, the image tag; Kubernetes starts the new pod, Harbor checks the signature before the node gets the image, the readiness probe passes and the old pod stops. The notes measured about 12 seconds for this rollout.
- **`/hello`** answers with your new message, a `version` equal to the new tag and a `traceId`. Paste the ID into Grafana, Explore, Tempo to see the request; "Logs for this trace" shows its lines in Loki (Article 11).

### The same loop, checked by one script

```sh
pwsh deploy/k3d/demo.ps1
```

`demo.ps1` starts the Release workflow on demand with `gh workflow run release.yml`, so no code change is needed. It checks each stage and stops at the first failure, naming it. Its headings:

```powershell
Write-Step '1/7 Platform'
Write-Step '2/7 Start a release on GitHub (release.yml, workflow_dispatch)'
Write-Step "3/7 CI on the in-cluster runner: test, build, push, sign (run $runId)"
Write-Step '4/7 The release committed the new tag to Git'
Write-Step '5/7 Harbor: signed, scanned, SBOM'
Write-Step '6/7 Argo CD rolls out the new build'
Write-Step '7/7 The request trace in Tempo (through Grafana)'
```

- **Stage 5** throws `Image ... has no cosign signature` when the signature is missing, so an unsigned release can never pass.
- **Stage 6** waits for the Deployment to use the new tag and for `kubectl rollout status`, then retries `/hello` for up to 30 seconds, because Traefik can still route to the old pod for a moment.
- **Stage 7** fetches the trace from Tempo through Grafana's API and prints a link to it.

The run ends with its time and the old and new tag. The presenter's guide, `docs/demos/p1-platform.md`, gives about 2.5 minutes. Run `git pull` afterwards.

## Moving between machines

The project lives on a Windows desktop and a Linux laptop, each with its own cluster, Harbor and runners. Two rules make that work.

**One cluster at a time.** Every cluster registers the same runner scale set, `tracestock-k3d`. With two running, GitHub gives a job to whichever listener asks first, so a release can run on the machine you are not watching. Stop the cluster on the machine you leave:

```powershell
. deploy/k3d/common.ps1
Invoke-Tool k3d @('cluster', 'stop', 'tracestock')
```

A stopped cluster's listener asks GitHub for nothing, because the cluster always calls GitHub, never the other way round (Article 13).

**Images follow Git, per machine.** A release pushes its image only to the Harbor of the machine that ran it, but the tag reaches every machine through Git. On the other machine, `git pull` and `pwsh deploy/k3d/up.ps1` are enough: `images.ps1` rebuilds the missing tag. ADR 0010 measured 80 seconds on Windows for build, push, scan and signature, and notes two limits: the rebuilt image has a different digest, and the path was not yet tested on Linux or with `-Recreate` when it was written.

## The lessons learned

Every problem below happened while building this project. The article in brackets has the full story and the real error message.

**Machines and tools**

- Host installs drifted, and antivirus blocked two tools: one pinned, checksummed toolbox image (Article 3).
- The toolbox build failed on a flaky download, `curl` exit code 6: run it again; the cache keeps finished layers (Article 3).
- On Linux, toolbox files were owned by root: run as your own user, with the socket's group (Article 3).
- A new machine had no git identity and no PowerShell: the checklist above (Article 17).

**The cluster**

- After a reboot, another container took the server's fixed IP: auto-restart off, server first (Article 4).
- k3s shut down after a Docker restart: `--disable-network-policy` (Article 4).
- `k3d cluster start` waited forever: a timeout on every call (Article 4).
- Linux k3s needs more than 128 inotify instances: one sysctl file (Article 4).

**Secrets and state**

- The age key in the repository makes repository access secret access: keep it private, know how to rotate (Article 5).
- OpenTofu state stored generated passwords in plain text: write-only attributes (Article 5).
- A fix in creation-only code never reached the running cluster: apply it, and say so (Article 6).
- Grafana logged everyone out because its chart invented a password on every render: OpenTofu creates it once (Articles 6 and 7).

**GitOps**

- A fresh cluster on a slow machine stayed half installed when `root` ran out of retries: a 30-minute retry budget (Articles 6 and 8).
- Git deployed a tag only the other machine's Harbor had: `images.ps1` (Article 8, ADR 0010).

**Networking and certificates**

- `harbor.localhost:9443` had to mean the same on the laptop, the nodes and in pods: same ports inside, a CoreDNS rewrite, host aliases (Articles 9 and 12).
- Ports on `0.0.0.0` exposed the UIs to the Wi-Fi: loopback only (Article 9).
- `curl` maps every `*.localhost` to 127.0.0.1, so in a pod it called itself: `--resolve` (Articles 9 and 15).
- Every rebuild made a new CA and broke trust: the CA lives in SOPS (Article 10).
- Windows `curl` failed with `CRYPT_E_NO_REVOCATION_CHECK`: a private CA has no revocation list (Article 10).
- Linux has no single trust store, so Firefox warned while Chrome worked: `trust.ps1` (Article 10).
- The CA key can sign any name your machine trusts: keep it in SOPS, know how to remove the CA (Article 10).

**Observability and the registry**

- Grafana Explore showed "No data": every data source needs a query (Article 11).
- Health probes wrote about 1,700 log lines an hour: raise the framework's log level (Article 11).
- Harbor's chart invented its internal secrets: OpenTofu creates them (Article 12).
- A 1-second liveness probe killed Harbor's database on a slow disk, and pushes got HTTP 500: 10 seconds, 6 failures (Article 12).
- Signing failed while Harbor's scan ran: the release waits for the scan (Articles 12 and 15).
- Harbor's project and robot need a running Harbor: a second OpenTofu stage (Article 12).

**CI/CD and the supply chain**

- Two clusters shared one runner set, and a job ran on the wrong machine: one cluster at a time (Article 13).
- The runner template must be live before the job starts: `sync.ps1` after such pushes (Article 13).
- A `: ` inside a `run:` line made a workflow invisible: `run: |` blocks (Article 15).
- A weekly rebuild of the same commit had "nothing to commit": tags carry the run number (Article 15).
- Keyless signing would publish image names to a public log: our own key pair (Article 15).
- The bot's deploy commit rejected the next push: `git pull` first (Article 15).
- The base image had 37 Medium findings: chiseled base, weekly rebuild, daily re-scan (Article 16, ADR 0009).
- The runners were privileged Docker-in-Docker pods: removed (Article 16, ADR 0009).

Read together, the list repeats a few rules: every wait needs a limit, every render must give the same result, anything Git refers to must exist wherever Git is applied, one name must mean the same thing everywhere, and the fast path must stay fast, so people keep running the command that checks everything.

## What happens, step by step

1. You install Docker, PowerShell 7 and git, log in with `gh`, set your git identity and, on Linux, the inotify limit.
2. You clone and run `pwsh deploy/k3d/up.ps1`, which builds the toolbox and copies the age key.
3. k3d creates the cluster; OpenTofu decrypts the secrets and installs Argo CD.
4. Argo CD installs the platform wave by wave.
5. The second OpenTofu stage creates Harbor's project and the CI robot.
6. `images.ps1` builds, scans and signs any deployed image this Harbor lacks; Argo CD deploys the service.
7. `trust.ps1` makes the machine trust the root CA.
8. You change `/hello` and push. The in-cluster runner tests, builds, pushes, waits for the scan, signs and commits the new tag.
9. Argo CD rolls out the new pod after Harbor checks the signature.
10. `/hello` answers with the new version and a trace ID that opens the request in Grafana.

## Try it yourself

On a machine with the platform running:

```sh
pwsh deploy/k3d/up.ps1
curl -s --resolve ingestion.localhost:9080:127.0.0.1 http://ingestion.localhost:9080/hello
pwsh deploy/k3d/demo.ps1
git pull
```

- `up.ps1` on a running cluster prints `All N apps are Synced and Healthy` twice, first for the platform and then with the service, and ends with `Done in`. It takes seconds on a fast disk and a few minutes on a slow one.
- `curl` shows the version running now; `demo.ps1` ends with the old and new version. Call `/hello` again to see the new one.

To prove the platform rebuilds from Git alone, recreate the cluster. This deletes everything stored in it, including Harbor's images:

```sh
pwsh deploy/k3d/up.ps1 -Recreate
```

The notes measured 5 to 7 minutes with warm caches, before `images.ps1` existed; rebuilding the deployed image adds about 80 seconds. Afterwards `/hello` answers with the same version, because the tag in Git did not change. ADR 0010 lists this path as not yet tested, so it is a good first test of your own setup.

## Summary

- A clean machine needs **Docker, PowerShell 7, git, the GitHub CLI and a git identity**, plus one inotify setting on Linux. Everything else comes from the repository.
- The **age key** comes from the private repository, and `up.ps1` copies it to `~/.tracestock`. Your own copy of the platform needs its own keys, created once.
- **`up.ps1`** ties the series together: toolbox, k3d, SOPS, OpenTofu, Argo CD's waves, cert-manager and trust, Harbor's second stage, `images.ps1` and the runners. It does only the missing work.
- One **push** runs the release in the cluster: test, build, push, scan, sign, deploy commit. **Argo CD** rolls it out, and **`/hello`** names the new build and its trace.
- **`demo.ps1`** checks the whole loop in seven stages and stops at the first failure.
- Run **one cluster at a time**; the other machine's `up.ps1` rebuilds any image its Harbor lacks.
- The lessons come down to: **limit every wait, render the same every time, make everything Git refers to exist where it is applied, and keep one name for each thing**.

## The end of the series

This is where the series ends. We started with a single container image and finished with a platform where nobody touches the cluster by hand: you change Git, and machines make the running system match it, with signed images, encrypted secrets and a trace for every request. Every important choice has an ADR in `docs/adr`, so you can choose differently for your own project. For TraceStock, the platform is only the first phase. The plan in `docs/plans/phase-2.md` adds the data side of the product on top of it: PostgreSQL with TimescaleDB, one small Kafka broker, connectors that load a public retail dataset with its errors kept, a data-quality report, a Python forecast service and a backtest that replays the events. Its first task, a rootless BuildKit builder for images that are not .NET (ADR 0011), is already done. Everything it adds will reach the cluster the same way as everything here: through Git.
