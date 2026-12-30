# 12. Your Own Container Registry: Harbor, Scanning and SBOMs

*Part 12 of the series "Building a Production-Grade Platform on Your Laptop". How to run a private registry inside the cluster that scans every image, lists what is inside it, and refuses to hand out images that break the rules, with the real configuration and the real problems of a working platform.*

## What a registry does

Article 1 showed that a container image is a stack of layers plus a small file that lists them, called the **manifest**. A **registry** is a server that stores images: you **push** an image to it, and a machine that wants to run the image **pulls** it. It is a package feed, like NuGet or npm, for images.

An image name in a registry has three parts. In `harbor.localhost:9443/tracestock/ingestion-api:sha-a1d2908-r2`:

- **`harbor.localhost:9443`** is the registry's address.
- **`tracestock/ingestion-api`** is the **repository**: one image and all its versions. `tracestock` is the **project** it belongs to.
- **`sha-a1d2908-r2`** is the **tag**, which (Article 1) can be moved, unlike a **digest**.

Docker Hub and GitHub's registry are public registries that anyone can use. So why run our own?

## Why our own registry

There are three reasons, and the last one is the most important.

- **The build happens on the laptop.** Pushing every build to the internet and pulling it back would be slow, and it would put a private project's images on someone else's server.
- **The cluster needs a registry it can always reach**, even without internet, because the node pulls the image whenever a pod starts.
- **A registry is the right place for rules.** Every image that runs in the cluster passes through it. A rule checked there protects every consumer, and nobody can get around it by forgetting a step.

The project wrote this choice down in ADR 0003. It compared two options:

- **Harbor in the cluster.** A full registry with a web UI, scanning with Trivy, and a rule that blocks unsigned images; a graduated CNCF project (the foundation that also hosts Kubernetes). The costs: about 2 GB of RAM expected, 8 pods, and a chart that invents passwords.
- **Zot.** One small program, about 100 MB of RAM, with signature, SBOM and Trivy support, but less known and with no rule that enforces signatures.

The project chose Harbor. In practice it runs as 8 pods and uses about 0.3 GB of RAM while idle, much less than expected.

## What is inside Harbor

Harbor is a small team of programs, each in its own pod in the namespace `harbor`:

- **core** is the brain. It serves the API, checks logins, applies project rules, and issues the short-lived **tokens** that clients need to push or pull.
- **portal** is the web UI you open in the browser.
- **registry** stores the layers and manifests on a disk, and accepts only requests that carry a token from core.
- **jobservice** runs background work: scans, garbage collection, replication.
- **database** is a PostgreSQL database for projects, users, scan results and rules.
- **redis** is an in-memory cache and job queue (in this chart version, its image is Valkey, a compatible fork of Redis).
- **trivy** is the scanner. It reads an image and reports known vulnerabilities.
- **exporter** publishes Harbor's numbers for Prometheus (Article 11).

The chart we use is version 1.19.5, which installs Harbor v2.15.5.

```mermaid
flowchart LR
    client["docker, the .NET SDK,<br/>cosign or a node"] -->|"1. ask for a token"| core["core"]
    core -->|"checks"| db[("database")]
    client -->|"2. push or pull<br/>with the token"| registry["registry"]
    registry --> disk[("disk: layers<br/>and manifests")]
    core -->|"3. after a push:<br/>scan job"| jobservice["jobservice"]
    jobservice --> trivy["trivy"]
    trivy -->|"findings and SBOM"| core
```

## Installing Harbor through Argo CD

Harbor is installed exactly like the rest of the platform: an Argo CD application in Git (Article 8), `deploy/gitops/apps/harbor.yaml`. It has three sources: the official Harbor chart pinned to version `1.19.5`, our own repository, which supplies the values file, and a folder of plain manifests, `deploy/gitops/platform/harbor/manifests`, which holds one extra file explained below. Its annotation `sync-wave: "3"` installs Harbor after cert-manager (wave 0) and its certificate issuers (wave 1), because Harbor needs certificates from them (Article 10).

## The values file, line by line

`deploy/gitops/platform/harbor/harbor.yaml` holds every setting we change. Here it is in parts.

```yaml
externalURL: https://harbor.localhost:9443

expose:
  type: ingress
  tls:
    enabled: true
    certSource: secret
    secret:
      secretName: harbor-tls
  ingress:
    className: traefik
    hosts:
      core: harbor.localhost
    annotations:
      cert-manager.io/cluster-issuer: tracestock-ca
```

- **`externalURL`** is the address Harbor tells clients to use, for example where to fetch a login token. So this exact name and port must work for **every** client: the laptop, the nodes and the pods. Article 9 showed how: `127.0.0.1` on the laptop and on each node, and Traefik's Service in pods through a CoreDNS rewrite, with Traefik listening on 9443 inside the cluster too.
- **`expose.type: ingress`** puts Harbor behind the cluster's ingress, Traefik (Article 2), like every other UI.
- **`tls.certSource: secret`** and **`secretName: harbor-tls`** tell the chart not to make its own certificate, but to use the Secret `harbor-tls`.
- **`cert-manager.io/cluster-issuer: tracestock-ca`** is the annotation that makes that Secret exist. cert-manager sees it on the Ingress and issues a certificate for `harbor.localhost`, signed by the project's own CA (Article 10).

```yaml
existingSecretAdminPassword: harbor-secrets
existingSecretSecretKey: harbor-secrets

core:
  existingSecret: harbor-secrets
  existingXsrfSecret: harbor-secrets
  secretName: harbor-token

jobservice:
  existingSecret: harbor-secrets

registry:
  existingSecret: harbor-secrets
  credentials:
    existingSecret: harbor-secrets
```

This block looks repetitive, and it is the most important one. Harbor's components need several internal secrets: the admin password, an encryption key, shared secrets between core, jobservice and the registry, and a protection key for web forms (a **CSRF** key). Each `existingSecret...` line tells the chart "do not make this value, read it from the Secret `harbor-secrets`", under a fixed key name such as `CSRF_KEY`. The next section explains why.

- **`core.secretName: harbor-token`** is the key pair that core signs registry tokens with. It comes from `manifests/token-cert.yaml`: a cert-manager `Certificate` with a 4096-bit RSA key, valid for ten years, issued by `tracestock-ca`.

```yaml
database:
  internal:
    livenessProbe:
      timeoutSeconds: 10
      failureThreshold: 6
    readinessProbe:
      timeoutSeconds: 10

persistence:
  persistentVolumeClaim:
    registry:
      size: 20Gi

metrics:
  enabled: true
  serviceMonitor:
    enabled: true
```

- **`database.internal`** changes the health probes of Harbor's database. A **liveness probe** is a check Kubernetes runs regularly; when it fails often enough, Kubernetes kills and restarts the container. These two numbers come from a real outage, told in "What went wrong" below.
- **`persistence...registry.size: 20Gi`** is the disk for image layers.
- **`metrics`** turns on the exporter, and **`serviceMonitor`** tells Prometheus to collect from it (Article 11).

## The chart that invents secrets

Article 6 told the story of Grafana logging everyone out: its chart generated a new random password every time it was rendered, and Argo CD renders charts on every refresh. Harbor's chart has the same habit, for seven values at once. When a secret value is empty, the chart's templates fill it with a random string, and for the token key and the ingress certificate, they even generate a new certificate authority.

On a normal `helm install`, that happens once. Under Argo CD, it happens on every render. The chart also writes a **checksum** (a hash) of each secret into the pod templates, so new secrets mean new pod templates, and Kubernetes replaces the pods. Harbor would restart over and over.

You can see this without a cluster. While writing this article, I rendered the chart twice with its default settings and compared the two outputs: 17 lines differed, including `CSRF_KEY`, `JOBSERVICE_SECRET`, `REGISTRY_HTTP_SECRET`, three generated certificates and the `checksum/secret` annotations of the pods. Rendering it twice with our values file gave **0 differing lines**.

The values come from OpenTofu instead, in `deploy/tofu/secrets.tf`:

```hcl
resource "random_password" "harbor" {
  for_each = {
    admin         = 24
    core          = 16
    secret_key    = 16
    csrf          = 32
    jobservice    = 16
    registry_http = 16
    registry_user = 24
  }

  length  = each.value
  special = false
}

resource "kubernetes_secret_v1" "harbor" {
  metadata {
    name      = "harbor-secrets"
    namespace = kubernetes_namespace_v1.harbor.metadata[0].name
  }

  data = {
    HARBOR_ADMIN_PASSWORD = random_password.harbor["admin"].result
    secret                = random_password.harbor["core"].result
    secretKey             = random_password.harbor["secret_key"].result
    CSRF_KEY              = random_password.harbor["csrf"].result
    JOBSERVICE_SECRET     = random_password.harbor["jobservice"].result
    REGISTRY_HTTP_SECRET  = random_password.harbor["registry_http"].result
    REGISTRY_PASSWD       = random_password.harbor["registry_user"].result
    REGISTRY_HTPASSWD     = "harbor_registry_user:${random_password.harbor["registry_user"].bcrypt_hash}"
  }
}
```

- **`for_each`** creates one `random_password` per entry, which is why the state list in Article 6 showed `random_password.harbor["admin"]`, `random_password.harbor["core"]` and so on. The number is each password's length.
- **`kubernetes_secret_v1.harbor`** writes them all into the Secret `harbor-secrets`, under exactly the key names the chart expects.
- **`REGISTRY_PASSWD`** and **`REGISTRY_HTPASSWD`** are the same password in two forms. Core logs in to the registry with the plain password; the registry checks it against a **bcrypt hash**, a one-way scrambled form, in the classic `htpasswd` file format `user:hash`. OpenTofu's `bcrypt_hash` attribute computes the hash once and keeps it in the state, so it does not change either.

The bootstrap step (Article 6) creates this Secret before Argo CD installs Harbor, so every render gives the same result. The rule from Article 6 holds again: **anything random must be generated once and stored, never on every render**.

## Scanning with Trivy

A **vulnerability** is a known security bug in a specific version of a package, published with an ID such as a CVE number and a **severity**: Low, Medium, High or Critical. **Trivy** is an open-source scanner that finds them in images.

A scanner never runs the image. It unpacks the layers, finds the package lists (the Ubuntu package database, a .NET app's `.deps.json`), and compares every package version with vulnerability databases, which the `trivy` pod downloads. A finding means "this package version is present", not "someone can attack it here". Article 16 looks at real findings.

## The project and its rules

Harbor groups repositories into **projects**, and the rules live on the project. Our project `tracestock` is defined in code, in `deploy/tofu/harbor/main.tf`:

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

# Re-scan every stored image daily: new CVEs appear for packages an image already contains (ADR 0009).
resource "harbor_interrogation_services" "trivy" {
  default_scanner           = "Trivy"
  vulnerability_scan_policy = "Daily"
}
```

- **`public = true`** lets anyone **pull** without a password, so the nodes need no pull secret. Pushing still needs a login; the pipeline pushes only as the CI robot below. Because Harbor listens on loopback only (Article 9), "anyone" means programs on this laptop and pods in the cluster.
- **`vulnerability_scanning = true`** is **scan on push**: every new image is scanned as soon as it arrives.
- **`auto_sbom_generation = true`** creates an SBOM for every new image (next section).
- **`enable_content_trust_cosign = true`** refuses to serve an image that has no **Cosign** signature. Cosign is a tool that signs images with a private key; Article 15 does the signing. An image without a signature gets `412 Precondition Failed`. The project tested this with an unsigned image:

  ```text
  unexpected status from HEAD request to https://harbor.localhost:9443/v2/tracestock/unsigned-test/manifests/1: 412 Precondition Failed
  ```

- **`deployment_security = "critical"`** refuses to serve an image with a finding of severity Critical. An image is only cleared by this rule once it has a finished scan: while the scan is still running, Harbor refuses the image too, with the code `PROJECTPOLICYVIOLATION`. That detail caused a real failure, described below.
- **`harbor_interrogation_services`** sets Trivy as the default scanner and adds a **daily re-scan** of every stored image, because new vulnerabilities are published every day for packages that images already contain.

A side effect: a `docker push` from a recent Docker can fail with `412`. Docker's builder adds attestations by default, which turns the push into an image index, and Harbor refuses its inner manifest as unsigned. Only CI and `images.ps1` push into `tracestock`, both as the CI robot, and both sign each image right after its scan.

## SBOMs

An **SBOM**, a software bill of materials, is a list of every package inside an image, with its version. When a new vulnerability is announced, you can search your SBOMs to see which images contain the affected package, without unpacking every image again.

In this project, SBOMs go exactly as far as one setting: `auto_sbom_generation = true`. Harbor generates an SBOM for every pushed image and stores it next to the image as an **accessory**: an extra artifact linked to the image, shown in the UI as `sbom.harbor`. The Cosign signature is stored the same way, as `signature.cosign`. The architecture plan first mentioned a separate tool, Syft, for SBOMs; ADR 0008 dropped it, because Harbor already makes one on every push. Nothing in the pipeline reads or checks the SBOMs yet; they are there to look up.

## A second OpenTofu stage

The project, the scanner policy and the CI robot are created through Harbor's API, with the Harbor provider for OpenTofu. That is an ordering problem: OpenTofu installs Argo CD, Argo CD installs Harbor minutes later, and only then can anyone call Harbor's API. So these resources cannot live in the first module.

The project solves this with a second, small module, `deploy/tofu/harbor`, which the start script runs once Harbor is healthy. Article 6 already showed how it reads Harbor's admin password from the first module's state, and how its robot password uses a write-only argument. Here is the robot account and what it is for:

```hcl
resource "harbor_robot_account" "ci" {
  name        = "ci"
  description = "Pushes images, signatures and SBOMs from the ARC runners"
  level       = "project"
  secret_wo         = random_password.ci_robot.result
  secret_wo_version = 1

  permissions {
    kind      = "project"
    namespace = harbor_project.tracestock.name

    access {
      action   = "push"
      resource = "repository"
    }
    access {
      action   = "pull"
      resource = "repository"
    }
    # Lets the release ask for a scan when scan-on-push was lost (Trivy busy at push time).
    access {
      action   = "create"
      resource = "scan"
    }
  }
}

resource "kubernetes_secret_v1" "ci_robot" {
  metadata {
    name      = "harbor-robot-ci"
    namespace = "arc-runners"
  }

  data = {
    HARBOR_REGISTRY = local.registry
    HARBOR_USERNAME = harbor_robot_account.ci.full_name
    HARBOR_PASSWORD = random_password.ci_robot.result
  }
}
```

- A **robot account** is a Harbor user for machines, not people, with only the permissions listed.
- **`level = "project"`** and **`namespace = harbor_project.tracestock.name`** limit it to the project `tracestock`; the reference also makes OpenTofu create the project first.
- **`push`** and **`pull`** on **`repository`** let it store and read images. **`create`** on **`scan`** lets it ask Harbor to scan an image, for the case Article 15 tells under "What went wrong". It cannot change project rules or delete images.
- Harbor names the robot `robot$tracestock+ci`, which **`full_name`** returns.
- **`kubernetes_secret_v1.ci_robot`** puts the registry address, user name and password into a Secret in the namespace of the CI runners. Article 13 loads it into every runner pod as environment variables, so the password never becomes a GitHub secret.

One detail of the module's `provider "harbor"` block belongs to the naming problem of Article 9. The toolbox container reaches Traefik at `https://127.0.0.1:9443` on Linux and `https://host.docker.internal:9443` on Docker Desktop (`common.ps1` passes the right one as `TF_VAR_harbor_api_url`). The provider adds the header `Host: harbor.localhost` to every request, so Traefik still routes the call to Harbor.

### When the second stage runs

This is the relevant part of `deploy/k3d/up.ps1`:

```powershell
$robotSecret = try { Invoke-Tool kubectl @('-n', 'arc-runners', 'get', 'secret', 'harbor-robot-ci', '-o', 'name') } catch { $null }
$configureHarbor = -not $exists -or -not $robotSecret
# The TraceStock services wait for their images, which come from Harbor: the platform comes first.
Wait-Apps -TimeoutSeconds $appTimeout -PlatformOnly
if ($configureHarbor) {
    Write-Step 'Configuring Harbor project and CI robot'
    Invoke-Tool tofu @('init', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
    Invoke-Tool tofu @('apply', '-auto-approve', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
}

& "$PSScriptRoot/images.ps1"

Wait-Apps -TimeoutSeconds $appTimeout
```

- **`$configureHarbor`** is true on a new cluster (`-not $exists`) or when the robot's Secret is missing. Otherwise the stage is skipped, which keeps a normal start fast.
- **`Wait-Apps -PlatformOnly`** waits until every Argo CD application is synced and healthy, **except** the TraceStock services. Those cannot be healthy yet: their images come from Harbor, and a fresh Harbor is empty.
- **`tofu init`** and **`tofu apply`** then run the second module, against a Harbor that is up and answering.
- **`images.ps1`** builds any deployed image that this Harbor lacks (ADR 0010, Article 8), which fills a fresh Harbor. Only after that does the last **`Wait-Apps`** wait for everything, services included.

## What happens, step by step

Here is the path of one image, from the push in the release job to a running pod:

1. The release job on a CI runner pushes `tracestock/ingestion-api` with the robot's credentials. Core checks the robot's rights, issues a token, and the registry stores the layers and the manifest.
2. Because the project scans on push, core starts a scan job. Jobservice hands it to the Trivy pod.
3. Until the scan is finished, Harbor refuses to serve the image (`PROJECTPOLICYVIOLATION`). The release job waits.
4. Trivy reports its findings, and Harbor stores them together with the SBOM accessory `sbom.harbor`.
5. The release job signs the image with Cosign. The signature is pushed as the accessory `signature.cosign` (Article 15).
6. Argo CD deploys the new tag, and the node's container runtime, containerd, asks Harbor for the image. It needs no password, because the project is public.
7. Harbor checks its rules: is there a signature? Is there a Critical finding? Unsigned means `412`; a Critical finding means a refusal.
8. The rules pass, the registry sends the layers, and the pod starts.
9. Every day after that, Trivy scans the stored image again, so new advisories show up for images that are already running.

## What went wrong while building this project

**The chart invented secrets.** The section above tells it in full. The fix was the OpenTofu Secret `harbor-secrets`, and the proof was simple: render the chart twice and compare, 0 differing lines.

**The project and robot could not exist yet.** Harbor's project and robot can only be created after Harbor runs, so they moved into the second OpenTofu stage. On a fresh cluster, the project notes record that Harbor's API answered the stage with `401 Unauthorized`: Harbor was answering, but not ready to accept the admin login. The order had to be right, and getting it right took two attempts. The first version of `up.ps1` waited until **every** application was healthy before it configured Harbor. But `ingestion-api` cannot become healthy until its image is in Harbor, and its image cannot get there until the robot exists: the wait could never finish. Commit `0f42f79` split the wait. The script now waits for the platform only (`-PlatformOnly`), then runs the second stage, then fills Harbor, and only then waits for the services.

**Pushes failed with HTTP 500 on the slow laptop.** On the Ubuntu laptop, which has a spinning hard disk, release builds failed while pushing: Harbor answered `HTTP 500`. The cause was the database's liveness probe. The chart's default gives the check `timeoutSeconds: 1` and restarts the container after 3 failures. While a CI build loaded the disk, the database took longer than one second to answer, and Kubernetes killed it. Its crash recovery then spent about 100 seconds on `fsync` (forcing data onto the disk) and was killed again, and while the database was down, core could not serve pushes. Commit `e5fa877` gave the probes room: `timeoutSeconds: 10` for both probes, and `failureThreshold: 6` for liveness. The lesson: **default probe timeouts assume fast hardware**, and a probe that kills a busy database makes it busier.

**Signing failed while the scan was running.** On a fresh cluster, the release job failed at the signing step with `PROJECTPOLICYVIOLATION`. Cosign must read the image's manifest to sign it, and Harbor refuses to serve an image until its scan has finished. On a fresh cluster the first scan also downloads Trivy's vulnerability database, which takes minutes. Commit `96db79b` added a step to the release workflow that asks Harbor's API for the scan status and waits until it reports `Success`. Article 15 shows that step line by line, together with a second bug in it: inside a pod, `curl` sent the request to the pod itself.

## Try it yourself

The commands below are PowerShell. On Linux, start PowerShell first with `pwsh`, then paste them.

With the cluster running (`pwsh deploy/k3d/up.ps1`), print Harbor's address and admin login. It reads the password from OpenTofu in the toolbox, so on a slow disk it can take a few minutes:

```powershell
pwsh deploy/k3d/credentials.ps1 harbor
```

Open `https://harbor.localhost:9443`, log in as `admin`, and open the project `tracestock`. Its settings show the rules from `main.tf`. Open a tag of `ingestion-api`: you should see the accessories `signature.cosign` and `sbom.harbor`, and the scan result.

Check that the chart renders the same way every time. This needs no cluster, only the toolbox and internet access to download the chart:

```powershell
. deploy/k3d/common.ps1
$render = @('template', 'harbor', 'harbor', '--repo', 'https://helm.goharbor.io', '--version', '1.19.5',
    '-n', 'harbor', '-f', 'deploy/gitops/platform/harbor/harbor.yaml')
$first = Invoke-Tool helm $render
$second = Invoke-Tool helm $render
(Compare-Object $first $second).Count
```

- The last line prints `0`: nothing random is left in the render. If helm reports that `https://helm.goharbor.io` cannot be reached, it was a network hiccup: run it again.
- Remove `'-f', 'deploy/gitops/platform/harbor/harbor.yaml'` from `$render` and run it again. Now the count is not zero, and `Compare-Object $first $second` shows the generated secrets and checksums.

Ask Harbor's API for the scan result of the deployed image, the same call the demo script makes. Replace `<tag>` with the tag in `deploy/helm/ingestion-api/values.yaml`:

```powershell
$password = (& deploy/k3d/credentials.ps1 harbor).Password
curl -s -k --resolve harbor.localhost:9443:127.0.0.1 -u "admin:$password" `
  "https://harbor.localhost:9443/api/v2.0/projects/tracestock/repositories/ingestion-api/artifacts/<tag>?with_scan_overview=true&with_accessory=true"
```

- `--resolve` pins `harbor.localhost` to the laptop's loopback, and `-k` skips the certificate check for this read-only call, because certificate trust differs per operating system until Article 10's setup is done.
- In the JSON answer, `scan_overview` has one entry, named after the report format (`application/vnd.security.vulnerability.report; version=1.1`); inside it are the scan status and the highest severity. `accessories` lists the signature and the SBOM.

## Summary

- A **registry** stores images and hands them out. Running our own keeps images on the laptop, is always reachable from the cluster, and is the one place where a rule protects every consumer.
- **Harbor** is a team of components: core, portal, registry, jobservice, a PostgreSQL database, Redis, Trivy and an exporter. Argo CD installs it from the official chart, with our settings in `harbor.yaml`.
- The chart **invents internal secrets** on every render. OpenTofu generates them once into `harbor-secrets`, and two renders now differ by 0 lines.
- The project `tracestock` **scans on push**, re-scans **daily**, generates an **SBOM** for every image, and refuses images that are **unsigned**, have a **Critical** finding, or whose scan has **not finished** yet.
- Harbor's project, scanner policy and **CI robot** come from a **second OpenTofu stage**, which `up.ps1` runs only after the platform is healthy. The robot can only push, pull and request scans in one project.
- Default probe timeouts assume fast disks. Harbor's database needed `timeoutSeconds: 10` and `failureThreshold: 6` to survive a laptop hard disk.

## Next

Harbor is ready, and a robot account waits in the namespace `arc-runners` for someone to use it. That someone is a build machine, and it has to run inside the cluster, because GitHub's own build machines cannot reach a registry that listens on the laptop's loopback. In the next article, the first of Part 4, we install Actions Runner Controller: CI runners that live as pods in Kubernetes, connect to GitHub through a GitHub App, and start a fresh, unprivileged pod for every job.
