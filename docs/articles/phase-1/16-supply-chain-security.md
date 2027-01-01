# 16. Supply-Chain Security: Vulnerability Scans, Base Images and Privileged Containers

*Part 16 of the series "Building a Production-Grade Platform on Your Laptop". How to read a vulnerability report, choose a base image with real numbers, keep old packages from piling up with a weekly rebuild and a daily re-scan, and remove the most dangerous container in the platform.*

**Note:** this article shows the platform as it was at the end of Phase 1, at commit `010b8af`. Later work split `release.yml` into a test job and a per-service release job, added a second service (`erp-mock`), and added Docker-based integration tests that run in `dotnet.yml`, so some workflow details on `main` differ.

## A report full of findings, and none of them in our code

At the end of Article 15, the pipeline worked: a push to `main` built an image, Harbor scanned it, the pipeline signed it and Argo CD deployed it. Then we opened Harbor's scan report for the first image, and it listed **37 Medium findings**.

None of them were in our code. All 37 were in Ubuntu packages that came with the base image: `libc6`, `openssl`, `libstdc++6` and `libicu74`. We had written a service that answers `GET /hello`, and it already shipped with 37 known problems.

A **supply chain** is everything your running service is made of, and everything that touched it on the way: the base image, the packages, the build machine, the registry. **Supply-chain security** asks of each link: could something bad, or simply old, get into the image without you noticing? The project's ADR 0009 answers that for this platform: how to read the report, how to keep the base image patched, and why the build machines lost their **privileged** container. The signature from Article 15 is the last link.

## How a scanner reads an image

Article 12 showed that Harbor scans every pushed image with a scanner called **Trivy**. A vulnerability scanner **never runs** the image. It reads it, like reading an invoice:

1. It unpacks the layers (Article 1 explained layers).
2. It finds each **package database** inside them. Ubuntu keeps one for `dpkg`, Alpine for `apk`, Azure Linux for `rpm`, and a .NET application has a `.deps.json` file listing its NuGet packages.
3. It lists every package with its exact version, for example `openssl 3.0.13-0ubuntu3.17`. That list is the **SBOM**, the software bill of materials, which Harbor also stores next to the image.
4. It compares each package version with databases of known problems. Each known problem has an ID called a **CVE** (Common Vulnerabilities and Exposures), and Linux distributions publish their own **advisories** that say which of their package versions are affected.
5. It reports each match as a **finding**.

Each finding has two labels you need to read:

- A **severity**, from Low through Medium and High to Critical. It is the vendor's estimate of how bad the problem would be if someone exploited it.
- A **status**. `fixed` means a newer version of the package contains the fix. `affected` means the vendor knows about the problem, but no fixed version exists yet.

The most important thing to understand: **a finding means "this package version is present", not "someone can exploit it here"**. The scanner does not know whether our service ever calls the affected code. A Medium finding in `libicu74`, the library .NET uses for culture-aware formatting, is a fact about the image, not a proof of danger.

A second fact follows from step 4. The databases change every day, but the image does not. An image that scanned clean on Monday can have new findings on Thursday without a single byte changing. That is the reason for the daily re-scan later in this article.

## Reading our report

So how do you read 37 Medium findings? Look at three things, in this order:

- **The highest severity.** Our report had no Critical and no High findings. That matters, because Harbor's gate (below) refuses images with a Critical finding.
- **Where the findings are.** All 37 were in base-image packages. None were in the NuGet packages of our service, and none were in our own code (a scanner does not read your source code anyway).
- **How many have a fix.** Only 8 of the 37 had status `fixed`. The rest were `affected`: known, but nothing to upgrade to yet.

That last point decides what you can do. A finding with a fix disappears when you rebuild on a patched base image. A finding without a fix stays until the vendor publishes a patch, however often you rebuild.

## Five base images, one scanner

Before deciding anything, we measured. On 2026-12-08, five .NET 10 base images were scanned with Harbor's Trivy 0.76.2. These are the numbers in ADR 0009:

- **Ubuntu `noble-chiseled-extra`** (the one we used, with ICU for culture support): 0 Critical, 0 High, 37 Medium, 0 Low. 8 with a fix. 69 MB.
- **Ubuntu `noble-chiseled`** (without ICU): 0 Critical, 0 High, 36 Medium, 0 Low. 8 with a fix. 54 MB.
- **Azure Linux 3.0 distroless**: 0 Critical, 2 High, 8 Medium, 0 Low. 10 with a fix, so every one. 61 MB.
- **Alpine**: 0 Critical, 7 High, 10 Medium, 10 Low. 27 with a fix. 53 MB.
- **Chainguard `aspnet-runtime`**: no findings at all. 75 MB.

**Chiseled** is Canonical's name for Ubuntu images cut down to the files a runtime needs: no shell, no package manager, a non-root user. **Distroless** is the same idea from other vendors. Each option has a catch:

- **Chainguard**: zero findings, but its free tier ships only `latest`, which is .NET 11, so .NET 10 cannot be pinned.
- **Alpine**: the most High findings, and it adds a shell and a package manager, the tools a minimal image is meant to remove.
- **Azure Linux**: every finding has a fix, so each rebuild clears them. But 2 High findings (OpenSSL) until its next rebuild, and a less familiar distribution.
- **Ubuntu chiseled**: familiar, and the same family as the planned server. But about 28 findings had no fix, so they stay in every report.

Memory use was the same for Ubuntu and Azure Linux, about 30 MiB idle.

## The decision: keep Ubuntu chiseled, and build a loop around it

ADR 0009 wrote down two options: keep Ubuntu chiseled ("inside the box"), or move to Azure Linux distroless ("outside the box"). The decision was to keep Ubuntu, the owner's choice. The service had been on a chiseled image since its first commit, so the real question was "which minimal base, and how do we keep it patched". The answer is a loop around it:

```mermaid
flowchart LR
    ms["Microsoft republishes<br/>the base image tag<br/>with patched packages"] --> rebuild["Weekly rebuild<br/>Monday 03:00 UTC<br/>release.yml"]
    rebuild --> push["New image in Harbor<br/>scanned on push"]
    push --> sign["Signed by digest<br/>(Article 15)"]
    sign --> argo["Argo CD deploys<br/>the new tag"]
    rescan["Daily re-scan<br/>of every stored image"] --> push
    gate{"Harbor gate on pull:<br/>signed? no Critical?"} --> run["Pod runs"]
    argo --> gate
```

The base image itself is chosen by one line in `src/Ingestion.Api/Ingestion.Api.csproj`:

```xml
<!-- `dotnet publish /t:PublishContainer` builds the image; no Dockerfile. Ubuntu chiseled:
     no shell, non-root (ADR 0009). -->
<ContainerRepository>tracestock/ingestion-api</ContainerRepository>
<ContainerFamily>noble-chiseled</ContainerFamily>
```

- **The comment** points at ADR 0009, where the numbers above live.
- **`ContainerFamily`** selects the family of Microsoft's base image: `noble` is Ubuntu 24.04, `chiseled` is the cut-down variant. Because the service keeps culture support on, the .NET SDK adds `-extra` by itself and builds on `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra`.

Switching to Azure Linux later is a one-line change of `ContainerFamily`. Turning culture support off (`InvariantGlobalization`) would give plain `noble-chiseled`: one finding fewer and 15 MB smaller, but no culture-aware formatting.

## Tags, digests and base images

Article 1 explained the **tag**, a movable name like `10.0-noble-chiseled-extra`, and the **digest**, the hash of an image's exact content. A common rule says "pin everything by digest". Here is what this project pins by hash:

- **Every GitHub Action**, by commit: `actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1`. The comment names the release; the hash is what runs.
- **cosign**, checked against the publisher's checksum file before it runs, as in the toolbox (Article 3).
- **Our own images**, pushed, signed and verified by digest.

The **.NET base image** is the exception, on purpose. The SDK resolves the tag `10.0-noble-chiseled-extra` at build time, and Microsoft republishes that tag with patched packages. A digest would freeze our image on one set of packages until someone edited it by hand. The cost is that two builds of the same commit can have different base layers. That is exactly what happened: a later build, with no change to our code or to the tag, reported 29 findings instead of 37. The result stays exact anyway, because every build gets a unique tag (`sha-<commit>-r<run number>`, Article 15) and a signature on its digest. A rebuild is a new version, never the same version with different content.

## The loop, line by line

### The weekly rebuild

A patched base image only helps if you rebuild on it. If the code does not change for a month, neither does the image. So the release workflow also runs on a timer. From `.github/workflows/release.yml`:

```yaml
on:
  push:
    branches: [main]
    paths:
      - "src/**"
      - "tests/**"
      # ...
  # Weekly rebuild picks up the patched base image even when our code is unchanged (ADR 0009).
  schedule:
    - cron: "0 3 * * 1"
  workflow_dispatch:
```

- **`push`** with **`paths`** is the normal trigger from Article 15: a push to `main` that touches code.
- **`schedule`** adds a timer. Its value is a **cron expression**, five fields separated by spaces: minute, hour, day of month, month, day of week.
- **`"0 3 * * 1"`** reads as: minute 0, hour 3, any day of the month, any month, day of week 1. Day 1 is Monday, so the release runs every **Monday at 03:00**. GitHub evaluates schedules in UTC.
- **`workflow_dispatch`** lets you start it by hand (`gh workflow run release.yml`), for example right after a published fix.

A scheduled run builds the same commit as the last release, which is why the same commit also added the run number to the tag (`sha-<commit>-r<run number>`); Article 15 tells that story. And because the job runs on the in-cluster runners (`runs-on: tracestock-k3d`), the scheduled build runs only while the cluster is up.

### The daily re-scan

The rebuild handles fixes that exist. The re-scan handles the other direction: new advisories for packages that are already running. It is three lines in the second OpenTofu module, `deploy/tofu/harbor/main.tf` (Article 6 explained why that module runs after Harbor is healthy):

```hcl
# Re-scan every stored image daily: new CVEs appear for packages an image already contains (ADR 0009).
resource "harbor_interrogation_services" "trivy" {
  default_scanner           = "Trivy"
  vulnerability_scan_policy = "Daily"
}
```

- **`harbor_interrogation_services`** holds Harbor's scanner settings ("interrogation services" is Harbor's name for scanning).
- **`default_scanner = "Trivy"`** makes Trivy the scanner for every project.
- **`vulnerability_scan_policy = "Daily"`** tells Harbor to scan every stored image again once a day, not only when it is pushed.

Without it, a report shows only what was known at push time. With it, a new advisory shows up in the report of an image that has been running for weeks.

### The gate

The last part of the loop was already in place from Article 12, in the same file:

```hcl
# Public, so the nodes pull without a pull secret. Every push is scanned and gets an SBOM.
# Pulls are refused for images without a cosign signature or with a Critical vulnerability (ADR 0008).
resource "harbor_project" "tracestock" {
  name                        = "tracestock"
  public                      = true
  vulnerability_scanning      = true
  auto_sbom_generation        = true
  enable_content_trust_cosign = true
  deployment_security         = "critical"
}
```

- **`vulnerability_scanning = true`** scans every image when it is pushed.
- **`auto_sbom_generation = true`** stores the package list (the SBOM) next to each image.
- **`deployment_security = "critical"`** refuses to serve an image with a Critical finding. Set to High, it would have blocked the Alpine and Azure Linux images above.
- **`enable_content_trust_cosign = true`** refuses to serve an image without a cosign signature. We come back to it at the end.

The loop does not make the report empty. ADR 0009 says it plainly: expect a steady list of Medium findings without fixes, and review the High and Critical ones. What the loop guarantees is that fixes arrive within a week, and bad news within a day.

## Privileged containers: the runner that could own the node

The second half of ADR 0009 is what the project's learning guide calls the biggest security fix of Phase 1.

### What "privileged" means

A normal container is a process on a short leash: it sees only its own files, cannot mount disks, and many system calls are blocked. One Kubernetes setting, `privileged: true`, removes the leash. A **privileged** container has almost the same power as the machine itself: it can see the host's devices and mount its disks. A Docker engine needs that, because it creates containers itself.

### How the runners got a Docker engine

Article 13 set up the runners as pods in the cluster, managed by Actions Runner Controller (ARC). ADR 0004 chose the simplest way for them to build images: **Docker-in-Docker**. Each runner pod got a `docker:dind` sidecar container with its own Docker engine, so workflows could call `docker build` as on GitHub's runners. This was the original `deploy/gitops/platform/arc/runners.yaml`:

```yaml
# Each runner pod gets its own Docker daemon, so workflows can `docker build` and push to Harbor.
# Privileged; a move to rootless BuildKit is planned (ADR 0004).
containerMode:
  type: dind
```

- **`containerMode: type: dind`** tells ARC's chart to add the Docker-in-Docker sidecar to every runner pod. The sidecar runs privileged.
- **The comment** already names the problem. ADR 0004 accepted it because only this repository's own workflows run there. But "only our own code" includes every package our code downloads.

### What one bad package could have done

Here is the attack chain the learning guide wrote down, step by step:

1. During `dotnet restore`, a malicious NuGet package runs code inside the runner pod. NuGet packages can carry build steps, so this needs no trick at all.
2. Through the privileged Docker engine next to it, that code starts a new container that mounts the node's whole disk.
3. From the node's disk, it reads the Secrets of every pod on that machine: Harbor's admin password, Argo CD's keys, the root CA.
4. It controls the cluster.

```mermaid
sequenceDiagram
    participant Pkg as Malicious package
    participant Job as Runner pod
    participant D as Privileged Docker engine
    participant Node as Node disk
    Pkg->>Job: runs code during dotnet restore
    Job->>D: start a container that mounts /
    D->>Node: full access to the host
    Node-->>Pkg: every pod's Secrets on this node
```

Nothing in that chain needs a bug. Every step uses a feature as designed: the door is already open.

### Removing it

The fix was possible because of Article 1: the .NET SDK builds and pushes images itself (`dotnet publish /t:PublishContainer`), with no Docker engine. cosign talks to the registry directly too. The release job never called `docker` at all. So the commit "Keep Ubuntu base, add rebuild loop, drop runner Docker" removed the four lines above. Today the same place in `runners.yaml` holds only a comment:

```yaml
# No Docker-in-Docker: .NET images come from the SDK, other images from the rootless BuildKit
# service, so runner pods stay unprivileged. Jobs that need Docker run on GitHub-hosted runners
# (ADR 0009, ADR 0011).
```

- With no `containerMode`, ARC starts a single, ordinary runner container per pod. Nothing in the pod is privileged.
- **"Jobs that need Docker run on GitHub-hosted runners"**: jobs that need Docker, such as Testcontainers integration tests that start a real database, run on GitHub-hosted runners (`ubuntu-latest`). Those machines have Docker and do not need Harbor.
- **"the rootless BuildKit service"** came three days later, in ADR 0011, for services that need a Dockerfile build (Python, a TypeScript UI). It builds without privileges, so the runners never got Docker back.

Now a compromised build step is stuck inside an ordinary container.

## The last link: signature verification

Everything so far protects the image's content. The signature from Article 15 protects its identity: the image in the cluster is the one the pipeline built. The last step of `.github/actions/sign-image/action.yml` signs and then checks its own work:

```bash
"$RUNNER_TEMP/cosign" sign --yes --key env://COSIGN_PRIVATE_KEY \
  --signing-config deploy/cosign/signing-config.json \
  --registry-username "$HARBOR_USERNAME" --registry-password "$HARBOR_PASSWORD" "$REF"
"$RUNNER_TEMP/cosign" verify --key deploy/cosign/cosign.pub --insecure-ignore-tlog "$REF" > /dev/null
```

- **`cosign sign ... "$REF"`** signs the image by digest (`$REF` ends in `@sha256:...`), as Article 15 explained.
- **`cosign verify --key deploy/cosign/cosign.pub`** downloads the signature from Harbor and checks it against the **public** key committed to Git. If the signature is missing, broken, or made with another key, the command fails and the job fails.
- **`--insecure-ignore-tlog`** skips the public transparency log, which the project does not use on purpose (Article 15).

Then Harbor guards the door. With `enable_content_trust_cosign = true`, it refuses to serve an image that has no cosign signature attached. ADR 0008 records the test: an unsigned image fails with `412 Precondition Failed`. Harbor is never given our public key, so its check is that a cosign signature is present; the check that the signature was made with **our** key is the `cosign verify` above, and you can run it yourself at any time (see "Try it yourself").

## What happens, step by step

Here is one Monday, with no code change all week:

1. **At 03:00 UTC**, GitHub starts `release.yml` because of its `schedule` trigger.
2. **ARC starts an unprivileged runner pod** in the cluster. The job checks out the same commit as last week's release.
3. **The tests run**, then `dotnet publish /t:PublishContainer` resolves `10.0-noble-chiseled-extra` again. If Microsoft republished the tag with patched packages, the new image gets the new base layers.
4. **The image gets a new tag**, `sha-<commit>-r<run number>`, and is pushed to Harbor.
5. **Harbor scans it on push.** The fixed findings are gone from the new report; the `affected` ones are still there.
6. **The job waits for the scan, signs the digest and verifies the signature.**
7. **The job commits the new tag** to `deploy/helm/ingestion-api/values.yaml`. Argo CD deploys it, and Harbor checks the signature and the Critical gate when the node pulls the image.
8. **Every day after that**, Harbor re-scans the stored images, so a new advisory shows up in the report without waiting for next Monday.

## What remains

ADR 0009 also lists what is not solved:

- **The job's own credentials.** Code in a release job can still use the Harbor robot password, the cosign key (so it could sign a bad image) and the job's `GITHUB_TOKEN`. The blast radius is one job, not the cluster.
- **Planned: harden the runner pod** with the settings the service's pod already has (Article 14): non-root, no capabilities, `allowPrivilegeEscalation: false`, `seccompProfile: RuntimeDefault`.
- **Planned: keep the signing key out of jobs**, in a key service such as OpenBao's transit engine, so a job can **ask** for a signature but never **read** the key.

## What went wrong while building this project

**37 Medium findings on the first image.** The first scan of `ingestion-api` reported 37 Medium findings, all in base-image packages, none in our code, only 8 with a fix. The tempting reaction is to switch base images until the number looks good. Instead, five bases were scanned with the same scanner on the same day, the trade-offs went into ADR 0009, Ubuntu chiseled stayed, and the weekly rebuild and daily re-scan were added. A later build reported 29 findings instead of 37, with no change to our code or to the base tag.

**Privileged Docker-in-Docker runners.** In the first working pipeline, every runner pod had a privileged Docker engine, the simplest path, recorded in ADR 0004 as debt. The attack chain above showed the debt was too large. Because the SDK builds .NET images without Docker, the fix was to delete four lines from `runners.yaml`; jobs that need Docker go to GitHub-hosted runners.

## Try it yourself

With the platform running (`pwsh deploy/k3d/up.ps1`), read the scan summary of the deployed image. The `tracestock` project is public, so this read needs no password:

```bash
tag=$(sed -n 's/^  tag: //p' deploy/helm/ingestion-api/values.yaml)
curl -s --cacert ~/.tracestock/tracestock-root-ca.crt \
  --resolve harbor.localhost:9443:127.0.0.1 \
  "https://harbor.localhost:9443/api/v2.0/projects/tracestock/repositories/ingestion-api/artifacts/$tag?with_scan_overview=true&with_accessory=true" | jq
```

- `sed` reads the deployed tag; `--resolve` and `--cacert` reach Harbor on loopback and trust the root CA (Articles 9 and 10). `jq` spreads the one-line answer over many lines; install it with `sudo apt install jq` if you do not have it.
- In the JSON, `scan_overview` has one entry, named after the report format (`application/vnd.security.vulnerability.report; version=1.1`). Inside it, look at `scan_status`, `severity` (the highest one found) and `summary.total`. Under `accessories`, look for an entry of type `signature.cosign`. These are the same fields `deploy/k3d/demo.ps1` prints.
- Your numbers will differ from the ones in this article, and may include a `High`: the daily re-scan adds advisories published since the build. The image is still served, because the project blocks only `Critical`.

Then verify the signature yourself, with the toolbox's cosign and the public key from Git:

```powershell
. deploy/k3d/common.ps1
$tag = (Select-String '^\s+tag:\s*(\S+)' deploy/helm/ingestion-api/values.yaml).Matches[0].Groups[1].Value
Invoke-Tool cosign @('verify', '--key', '/work/deploy/cosign/cosign.pub', '--insecure-ignore-tlog',
    "harbor.localhost:9443/tracestock/ingestion-api:$tag") `
    -PassEnvironment @('SSL_CERT_FILE=/tb/.tracestock/tracestock-root-ca.crt')
```

- `/work` is the repository inside the toolbox container, `/tb/.tracestock` your local key folder (Article 3).
- cosign resolves the tag to its digest and prints the verified signature. The red `WARNING` about skipping the transparency log is expected (Article 15). Point `--key` at a different public key and watch it fail.

Finally, look at a runner pod while a release runs, and confirm it has one container and no privileged setting. `gh workflow run release.yml` starts a release; it ends with a bot commit on `main`, so run `git pull --rebase` afterwards (Article 15).

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('-n', 'arc-runners', 'get', 'pods', '-o',
    'jsonpath={range .items[*]}{.metadata.name}{": "}{.spec.containers[*].name}{" privileged="}{.spec.containers[*].securityContext.privileged}{"\n"}{end}')
```

Each runner pod lists only `runner`, with nothing after `privileged=`. Runner pods exist only while a job runs (`minRunners: 0`), so outside a release you see none. You also see `buildkitd`, the rootless BuildKit service from ADR 0011, which lives in the same namespace and runs as a normal user, not privileged. Before ADR 0009, each runner pod also listed the Docker-in-Docker sidecar.

## Summary

- A vulnerability scanner **reads** an image's package lists and matches them against advisories. A finding means **"present"**, not **"exploitable"**, and new findings can appear for an image that never changed.
- Read a report by **highest severity**, then **where** the findings are, then **how many have a fix**.
- Five .NET bases were measured; the project kept **Ubuntu chiseled** and accepted Medium findings without fixes.
- The base image follows its **tag** on purpose, so patches arrive; each build still gets a **unique tag** and a **signature by digest**.
- A **weekly rebuild** (`cron: "0 3 * * 1"`, Mondays 03:00 UTC), a **daily re-scan** in Harbor and a **gate** against Critical findings and unsigned images form a loop.
- **Privileged Docker-in-Docker** runners let one bad dependency reach the node. They were removed, because the .NET SDK builds images without Docker.
- The pipeline **verifies its own signature**, Harbor refuses **unsigned** images, and you can verify any deployed image with the public key in Git.

## Next

This article closes Part 4. Every piece of the platform now exists: the cluster, the secrets, GitOps, HTTPS, observability, the registry, the runners, the service, and a release pipeline that scans, signs and patches itself. In the next article, which opens Part 5, we put it all together: one command that pushes a change through the whole platform and checks every step, from the release on GitHub to the trace in Grafana, and then the lessons learned along the way.
