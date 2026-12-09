# Phase 1 explained: the platform, step by step

This guide explains everything Phase 1 built, in the order it was built. It is written for an experienced backend engineer who has not worked much with Kubernetes and cloud-native tools.

Every chapter follows the same pattern:

1. **Background**: the concepts you need first.
2. **What we built**: with real snippets from this repo.
3. **What happens, step by step**: a trace of the moving parts.
4. **Why this way**: the reasoning, and the alternatives we did not choose.
5. **What went wrong**: real problems we hit, with the real error messages.
6. **Consequences**: what it costs, and what it means for you.

When a cloud-native idea has a familiar backend twin, the twin is named. Decisions are recorded in the [ADRs](../adr). Progress is tracked in the [roadmap](../ROADMAP.md).

---

## 0. The whole picture

```mermaid
flowchart TB
    dev["You: git push"] --> gh["GitHub repo<br/>(source of truth)"]
    gh -->|"job"| ci["CI runners in the cluster (ARC)<br/>test, build, sign"]
    ci -->|"push image"| harbor[("Harbor<br/>registry + scanner")]
    ci -->|"commit new tag"| gh
    gh -->|"watched by"| argo["Argo CD"]
    argo -->|"applies"| k8s["Kubernetes (k3s in k3d)"]
    harbor -->|"pull signed image"| k8s
    k8s --> app["ingestion-api"]
    app -->|"traces, logs, metrics"| obs["OTel Collector → Tempo, Loki, Prometheus → Grafana"]
    tofu["OpenTofu + SOPS secrets"] -->|"bootstraps"| argo
```

The single idea behind everything: **you change Git, and machines make the cluster match Git.** No person, and no CI job, logs into the cluster to change it by hand.

Here is what happens when you change one line in `src/Ingestion.Api` and push it. This is the full trace; each step is explained in a later chapter.

1. GitHub sees a push to `main` that touched `src/**`, so it queues the `Release` workflow (chapter 9).
2. A small "listener" pod inside the cluster, which keeps asking GitHub for work, sees the job. It starts a fresh runner pod (chapter 9).
3. The runner checks out the code, runs the tests, builds a container image with the .NET SDK, and pushes it to Harbor (chapters 5 and 9).
4. Harbor scans the new image for known vulnerabilities and records its list of contents (chapters 5 and 10).
5. The runner signs the image with our private key (chapter 9).
6. The runner commits one line to Git: the new image tag in `deploy/helm/ingestion-api/values.yaml`.
7. Argo CD, which compares Git with the cluster every 30 seconds, sees the new tag. It updates the Kubernetes Deployment (chapter 2).
8. Kubernetes starts a new pod. The node asks Harbor for the image. Harbor checks the signature first, and only then sends the image (chapter 5).
9. Kubernetes asks the new pod "are you ready?" until it answers yes. Only then does it send traffic to it and stop the old pod (chapter 11).
10. You call `/hello`. The response contains the new build tag and a trace ID. The trace of that call is in Grafana (chapter 4).

`pwsh deploy/k3d/demo.ps1` runs and checks this whole loop in about 2.5 minutes.

---

## 1. Kubernetes on a laptop (k3d)

### Background: what Kubernetes is

If you have run services on a server, you already know the four jobs Kubernetes does. It just does them together, and it does them from a description instead of from commands.

| Kubernetes does | You may know it as | Example in this project |
|---|---|---|
| Starts programs and restarts them when they crash | systemd, Windows Services, IIS app pools | The `ingestion-api` pod restarts if it crashes |
| Gives each service a stable name and spreads traffic | Service discovery, a load balancer | `otel-collector.observability` resolves to the Collector, wherever it runs |
| Stores configuration and passwords | `appsettings.json`, a secret store | Secrets such as `grafana-admin` |
| Keeps reality equal to a description | A background job that fixes drift | "I want 1 copy of `ingestion-api`, version X" |

That last row is the most important idea. In Kubernetes you do not say "start a container". You write the **desired state**, and Kubernetes works until the **actual state** matches it. If a pod dies, the actual state (0 copies) no longer matches the desired state (1 copy), so Kubernetes starts a new one.

A few words you will meet everywhere:

- **Pod**: one running instance of a program (one or more containers that live and die together). Like one process.
- **Deployment**: the description "run N copies of this image". It creates and replaces pods for you.
- **Service**: a stable name and address in front of a set of pods. Like a load balancer entry.
- **Ingress**: the rule that sends web traffic from outside to a Service, by host name. Like a reverse-proxy route.
- **Namespace**: a folder for resources, such as `observability` or `harbor`.
- **Node**: a machine that runs pods. Here, a node is a Docker container.

### What we built

**k3s** is a small, complete Kubernetes in one program. **k3d** runs k3s inside Docker containers, so a "cluster" is just a few containers on your laptop. The cluster is described in one file, `deploy/k3d/cluster.yaml`:

```yaml
servers: 1          # the control plane: the "brain" that stores desired state
agents: 1           # a worker node that runs pods
image: rancher/k3s:v1.35.5-k3s1
kubeAPI:
  host: "127.0.0.1"
  hostPort: "6550"  # kubectl talks to the cluster here
ports:
  - port: 127.0.0.1:9080:9080   # web traffic (HTTP) into the cluster
  - port: 127.0.0.1:9443:9443   # web traffic (HTTPS) into the cluster
```

After creation, `docker ps` shows the cluster as ordinary containers:

```text
k3d-tracestock-server-0    the control plane
k3d-tracestock-agent-0     a worker node
k3d-tracestock-serverlb    a small load balancer in front of the nodes
```

You never call k3d yourself. `pwsh deploy/k3d/up.ps1` decides what is needed:

| Situation | What `up.ps1` does | Measured time |
|---|---|---|
| Cluster healthy | Only checks | about 8 s |
| Cluster stopped (after a reboot) | Stops and starts it, server first | about 55 s |
| No cluster, or `-Recreate` | Creates it and installs everything | about 5–7 min |

### Why this way

The same Kubernetes as a real server, for free, and disposable: when something is confusing, you delete the cluster and rebuild it from Git. Docker Desktop was already installed, so k3d needed nothing new ([ADR 0001](../adr/0001-k3d-on-docker-desktop.md)). The alternative was Docker Engine inside WSL: less overhead, but about an hour more setup and two Docker daemons on one machine.

### What went wrong

**Problem 1: the cluster did not come back after a reboot.** The server container exited, and `k3d cluster start` failed with:

```text
docker failed to start container for node 'k3d-tracestock-server-0': Address already in use
```

The cause: the server always gets the fixed address `172.28.0.3`. After the reboot, Docker restarted the containers in random order, and the agent started first and took `172.28.0.3`. The fix in `up.ps1`: turn off Docker's automatic restart for the cluster's containers (`docker update --restart=no`), then always start the cluster with `k3d cluster start`, which starts the server first.

**Problem 2: k3s shut itself down after a Docker restart.** The server log said:

```text
Shutdown request received: "failed to start networking: unable to initialize network policy controller:
error getting node subnet: failed to get list of addrs: results may be incomplete or inconsistent"
```

k3s has a component that enforces network firewall rules between pods (NetworkPolicies). When Docker had just restarted, the network was still settling, that component read it at the wrong moment, and k3s stopped. The fix: start k3s with `--disable-network-policy`. The consequence: NetworkPolicies are not enforced on the local cluster. Nothing uses them yet.

**Problem 3: a wait that never ended.** `k3d cluster start` waits until the server is ready, and by default it waits forever. When the server was broken, my script hung for 10 minutes. Every k3d call now passes `--timeout`.

### Consequences

- About 3.5 GB of RAM while idle (measured).
- The lesson from all three problems: every wait needs a time limit, and every script must stop at the first error and say what failed. That is the same "fail fast" rule as in a backend service.

---

## 2. GitOps with Argo CD

### Background: push versus pull deployment

There are two ways to deploy to a cluster:

- **Push**: a script or CI job runs `kubectl apply` or `helm install` against the cluster. The job needs admin access to the cluster. Whatever the job ran is what you have, and nobody notices if someone changes the cluster by hand later.
- **Pull (GitOps)**: a program **inside** the cluster reads Git and applies it. CI only writes to Git. The cluster pulls.

**Argo CD** is that program. Every 30 seconds it renders what Git describes, compares it with what runs in the cluster, and fixes any difference. The backend twin is a **reconcile job**: a background worker that keeps a cache equal to a database. Here the cluster is the cache, and Git is the database.

### What we built

An Argo CD **Application** says "take these files from this place, and keep them applied to this namespace". Here is the one for cert-manager, `deploy/gitops/apps/cert-manager.yaml`:

```yaml
kind: Application
metadata:
  name: cert-manager
  annotations:
    argocd.argoproj.io/sync-wave: "0"     # install early: others depend on it
spec:
  source:
    repoURL: https://charts.jetstack.io   # a public Helm chart
    chart: cert-manager
    targetRevision: v1.21.3                # pinned version
  destination:
    namespace: cert-manager
  syncPolicy:
    automated:
      prune: true      # delete resources that were removed from Git
      selfHeal: true   # undo changes made by hand in the cluster
```

**App-of-apps.** One Application, named `root`, points at the folder `deploy/gitops/apps`. Every file in that folder is another Application. Adding a platform part means adding one file to that folder.

**Sync waves** set the order, the way a DI container builds dependencies before the classes that need them:

| Wave | Apps | Why this order |
|---|---|---|
| 0 | cert-manager | Others need certificates |
| 1 | cert-manager-issuers | Needs cert-manager's types to exist |
| 2 | Prometheus/Grafana, Loki, Tempo | Need certificates for HTTPS |
| 3 | OTel Collector, Harbor, ARC controller | The Collector sends to wave 2 |
| 4 | ARC runners | Need the ARC controller |
| 10 | Our services (`ingestion-api`) | Need everything above |

**Bootstrap.** Argo CD cannot install itself, so OpenTofu (a Terraform-compatible "infrastructure as code" tool) installs Argo CD once, together with the secrets that must not be in Git as plain text. After that, OpenTofu's job is done ([ADR 0002](../adr/0002-argo-cd-installs-the-platform.md)).

### What happens, step by step

When the release job commits a new image tag:

1. Within 30 seconds, Argo CD fetches Git and sees a new commit.
2. It renders the `ingestion-api` Helm chart with the new `values.yaml`.
3. It compares the result with the cluster. Only one field differs: the image tag in the Deployment.
4. Because `automated` is on, it applies that change.
5. Kubernetes sees that the Deployment's desired state changed, and starts a rolling update (chapter 11).

`pwsh deploy/k3d/sync.ps1` skips the 30-second wait: it asks Argo CD to check Git now, then waits until every app has applied the new commit.

### Why this way

- **History and review**: the cluster's state is a list of commits you can read, review and revert with `git revert`.
- **Self-healing**: if someone changes the cluster by hand, Argo CD changes it back.
- **Security**: CI never holds cluster admin credentials. Only Argo CD, already inside, applies changes.
- **Rebuild from scratch**: a new cluster becomes identical to the old one by reading the same Git.

The alternative in the plan was for OpenTofu to install the whole platform. We rejected it because the platform would then be described in two places, OpenTofu state and Git, and drift in the first would be invisible in Argo CD.

### What went wrong: random values in templates

A **Helm chart** is a set of templates for Kubernetes YAML, filled from a `values.yaml` file. Think of Razor views that produce YAML instead of HTML. Some charts fill a missing password with a random value each time they render. Argo CD renders charts often. So the trace was:

1. Argo CD renders the Grafana chart. The chart invents password A and writes it into a Secret.
2. Later, Argo CD renders again. The chart invents password B.
3. Argo CD sees that the Secret differs from Git's rendering, and applies password B.
4. The pod template carries a checksum of that Secret. It changed, so Kubernetes replaces the pod.
5. Grafana kept its login sessions inside the pod. The new pod has none, so you are logged out.

We measured this: Grafana's Deployment reached **revision 17 in one day**. The same trap had already hit Harbor. The fix in both cases: OpenTofu creates the passwords once (`random_password`) and stores them in a Secret, and the chart is told to use that Secret. Since the fix, a forced full refresh leaves Grafana on the same revision.

The rule we learned: **every render must give the same result.** Secrets come from OpenTofu, never from the chart.

### Consequences

- A change takes about one minute longer to reach the cluster (the Git round trip).
- Debugging changes from "what did I run?" to "what does Argo CD see, and why does it differ?". The Argo CD UI at `http://argocd.localhost:9080` shows each app's difference.

---

## 3. Certificates and our own certificate authority

### Background: how HTTPS trust works

When your browser opens `https://grafana.localhost:9443`, the server shows a **certificate** that says "I am grafana.localhost". The certificate is signed by a **certificate authority (CA)**. Your machine has a list of CAs it trusts. If the signer is on that list, the browser shows the page. If not, it shows a warning.

Public websites use public CAs such as Let's Encrypt. For names like `grafana.localhost`, which only exist on your laptop, no public CA will sign anything. So we run our own CA, and we add it to your machine's list once.

### What we built

**cert-manager** runs in the cluster and issues certificates on request. We gave it our CA, named `tracestock-ca` (`deploy/gitops/platform/cert-manager-issuers/issuers.yaml`):

```yaml
kind: ClusterIssuer
metadata:
  name: tracestock-ca
spec:
  ca:
    secretName: tracestock-root-ca   # the CA's certificate and private key
```

Any Ingress that wants HTTPS asks for a certificate with one annotation. Grafana's chart values contain:

```yaml
ingress:
  annotations:
    cert-manager.io/cluster-issuer: tracestock-ca
  tls:
    - secretName: grafana-tls
      hosts: [grafana.localhost]
```

### What happens, step by step

1. Argo CD creates Grafana's Ingress, with the annotation.
2. cert-manager sees the annotation and creates a private key and a certificate for `grafana.localhost`, signed by `tracestock-ca`.
3. It stores them in the Secret `grafana-tls`.
4. Traefik, the ingress controller (chapter 8), uses that Secret to serve HTTPS.
5. Your browser receives the certificate, sees it is signed by "TraceStock local root CA", finds that CA in the Windows trust store, and shows the page.
6. Before the certificate expires, cert-manager renews it. Nobody has to remember.

### What went wrong

**Problem 1: a new CA on every rebuild.** At first, cert-manager generated the CA itself. Every `-Recreate` produced a new CA, and the one you had trusted no longer matched. The fix: the CA's certificate and key now live encrypted in Git (chapter 6). OpenTofu loads the **same** CA into every new cluster. We proved it by rebuilding and checking the CA's fingerprint: `FA19941F…3905` before and after.

**Problem 2: Windows `curl` refused the certificate**, with `CRYPT_E_NO_REVOCATION_CHECK`. Windows' own HTTPS library also checks whether a certificate was revoked, and our private CA publishes no revocation list. Browsers do not require this for a private CA. For scripts, `curl --ssl-no-revoke` works.

### Security notes

The CA's **private key** is very sensitive. Anyone who has it can create a certificate for **any** name (even a real bank's) that **your machine** will trust. That is why it lives only inside the SOPS-encrypted file. If it ever leaks, remove "TraceStock local root CA" from the Windows trust store (`certmgr.msc`, Trusted Root Certification Authorities) and make a new CA.

---

## 4. Observability: metrics, logs and traces

### Background: three questions, three signals

| Signal | Store | Question it answers | Example |
|---|---|---|---|
| **Metrics**: numbers over time | Prometheus | How many? How fast? How often? | Requests per second to `/hello` |
| **Logs**: text events | Loki | What exactly happened? | `Application started` |
| **Traces**: one request's journey | Tempo | Where did this request spend its time? | `GET /hello` took 172 µs |

A **trace** is a tree of **spans**. A span is one step with a start time and a duration, such as "HTTP call", "database query" or "LLM call". Spans nest, like a call stack. Each trace has a **trace ID**, a 32-character hex string such as `d43825179e22b21bedebbe0540ba2d53`.

**OpenTelemetry (OTel)** is an open standard and set of libraries for producing all three signals. A service that speaks OTel is not tied to any vendor.

### What we built

```mermaid
flowchart LR
    api["ingestion-api<br/>(OTel SDK)"] -->|"OTLP"| col["OTel Collector<br/>otel-collector.observability:4318"]
    col -->|traces| tempo["Tempo"]
    col -->|logs| loki["Loki"]
    col -->|metrics| prom["Prometheus"]
    tempo & loki & prom --> graf["Grafana"]
```

The service only knows **one** address, the Collector's. The Helm chart sets it:

```yaml
env:
  - name: OTEL_EXPORTER_OTLP_ENDPOINT
    value: http://otel-collector.observability:4318
  - name: OTEL_SERVICE_NAME
    value: ingestion-api
```

The Collector routes each signal to its store. Its configuration (`deploy/gitops/platform/observability/otel-collector.yaml`) is a set of pipelines:

```yaml
service:
  pipelines:
    traces:  { receivers: [otlp], exporters: [otlp_grpc/tempo] }
    logs:    { receivers: [otlp], exporters: [otlp_http/loki] }
    metrics: { receivers: [otlp], exporters: [prometheusremotewrite] }
```

### What happens, step by step, for one `/hello` call

1. ASP.NET receives the request. The OTel library starts a span named `GET /hello` and creates a new trace ID.
2. Our code reads that trace ID (`Activity.Current.TraceId`) and puts it in the JSON response.
3. When the request ends, the span is closed with its duration and attributes: method, route, status code.
4. The OTel library sends the span to the Collector in the background, in batches.
5. The Collector forwards it to Tempo.
6. In Grafana, **Explore → Tempo**, you search for the trace ID and see the span.
7. Any log line written during that request carries the same `trace_id`, so Loki can show "logs for this trace".

### Why this way

- **One front door**: every service sends everything to the Collector. To add a store, or switch to a cloud vendor, you change the Collector, not the services.
- **An open standard**: the same code would send to AWS X-Ray or Jaeger.
- **Correlation**: one trace ID links the response, the trace and the logs. This is the base of feature C8: one trace from a stock event to an approved purchase order.

### What went wrong

**"No data" in Grafana.** Explore opened with an empty query. Every data source needs a query, for example `{service_name="ingestion-api"}` in Loki. Nothing was broken.

**Log noise.** Kubernetes calls `/health` and `/alive` every 10 seconds (chapter 11). ASP.NET wrote four log lines per call ("Request starting", "Executing endpoint", "Executed endpoint", "Request finished"). That is about **1,700 useless lines per hour** from one idle service. The fix was one setting in `src/Ingestion.Api/appsettings.json`:

```json
"Logging": {
  "LogLevel": {
    "Default": "Information",
    "Microsoft.AspNetCore": "Warning"
  }
}
```

After the next deploy, Loki received **0 lines per minute** from the probes. Request timing is not lost: traces still record every request. Logs now carry only real events.

### Consequences

- The observability stack is the biggest RAM user: about 1.4 GB of the 2.4 GB that pods use.
- Retention is short on purpose: 3 days of metrics, 72 hours of logs and traces.

---

## 5. Harbor, the private registry

### Background: what a registry is

A **container image** is a packaged program plus everything it needs to run: a minimal operating system, a runtime, our code. An image is made of **layers**, stacked on top of each other. A **registry** stores images, as a NuGet feed stores packages.

Images have two kinds of names:

- A **tag**, such as `ingestion-api:sha-a1d2908-r2`. A tag can be moved to another image later.
- A **digest**, such as `ingestion-api@sha256:66a6306d…`. It is a hash of the content, so it can never point to anything else.

### What we built

**Harbor** is a registry that runs in our cluster, at `https://harbor.localhost:9443`. On top of storage, it adds:

- **Scanning with Trivy**: every pushed image is checked for known vulnerabilities (chapter 10).
- **An SBOM** (software bill of materials): the list of every package inside the image.
- **Rules** on the project `tracestock`: refuse to serve an image that is **not signed**, or that has a **Critical** vulnerability.

The project and its rules are code, in `deploy/tofu/harbor/main.tf`:

```hcl
resource "harbor_project" "tracestock" {
  name                        = "tracestock"
  public                      = true      # nodes pull without a password
  vulnerability_scanning      = true      # scan every push
  auto_sbom_generation        = true      # build the package list
  enable_content_trust_cosign = true      # refuse unsigned images
  deployment_security         = "critical"  # refuse images with Critical findings
}
```

The project is public for **reading**, because the cluster's nodes pull without credentials. **Pushing** needs the robot account `robot$tracestock+ci`, which can only push and pull in this one project.

### What happens, step by step, when a node pulls

1. Kubernetes tells the node: run `harbor.localhost:9443/tracestock/ingestion-api:sha-…`.
2. The node's container runtime (containerd) asks Harbor for that image.
3. Harbor checks its rules: is there a Cosign signature? Is there a Critical finding?
4. If the image is unsigned, Harbor answers `412 Precondition Failed`, and the pod cannot start. We tested this with an unsigned image:

   ```text
   unexpected status from HEAD request to https://harbor.localhost:9443/v2/tracestock/unsigned-test/manifests/1: 412 Precondition Failed
   ```

5. If the rules pass, Harbor sends the layers, and the pod starts.

### Why this way

- A private registry keeps our images on our own infrastructure.
- Scanning and signing at the registry protect **every** consumer, not only the pipeline: even someone who pushes an image directly cannot get it to run unsigned.
- The alternative, Zot, is lighter (about 100 MB instead of 2 GB) but less known and has no signature rule ([ADR 0003](../adr/0003-harbor-in-cluster.md)).

### What went wrong

**The Harbor chart invents random secrets** (chapter 2). Its internal passwords had to come from OpenTofu, through the Secret `harbor-secrets`. We proved the fix by rendering the chart twice and comparing: 0 differing lines.

**The name problem.** `harbor.localhost:9443` had to mean the same thing from three places: your laptop, the cluster's nodes, and pods. This was the hardest problem in Phase 1. The final design is in chapter 8. The lesson: a registry's name is written into image names and into signatures, so choose one that works everywhere, early.

### Consequences

- Harbor uses about 0.3 GB of RAM and 8 pods.
- A plain `docker push` from your laptop into the `tracestock` project now fails with `412`, because Docker checks the manifest before pushing. Only CI pushes there.
- A full rebuild of the cluster empties Harbor. CI refills it on the next release.

---

## 6. Secrets: from loose files to encrypted Git

### Background: the bootstrap problem

The platform needs a few secrets that cannot be generated by the cluster, because the cluster needs them in order to start:

| Secret | Used for |
|---|---|
| Argo CD's deploy key | Argo CD reads this private repo |
| The GitHub App's private key | The CI runners prove who they are to GitHub |
| The CA's certificate and key | All HTTPS (chapter 3) |
| The Cosign signing key | Signing images (chapter 9) |

They must survive a rebuild and reach a new machine, but must never be readable in Git.

### What we built

**SOPS** encrypts the **values** of a YAML file and leaves the **keys** readable. **age** is a small modern encryption tool that SOPS uses. The file `secrets/platform.enc.yaml` looks like this in Git:

```yaml
argocd:
    repo_ssh_private_key: ENC[AES256_GCM,data:kArtdKUb8f…,type:str]
github_app:
    private_key: ENC[AES256_GCM,data:gnEOtt41Gw…,type:str]
root_ca:
    crt: ENC[AES256_GCM,data:…]
    key: ENC[AES256_GCM,data:…]
```

A diff therefore shows **which** secret changed, but never its value. One **age key** decrypts the whole file. OpenTofu reads it directly (`deploy/tofu/secrets.tf`):

```hcl
data "sops_file" "platform" {
  source_file = "${path.module}/../../secrets/platform.enc.yaml"
}
# later: local.secrets["root_ca.key"]
```

### What happens, step by step, on a fresh machine

1. You clone the repo. `secrets/age.key` comes with it.
2. `up.ps1` copies it to `~/.tracestock/age.key`.
3. OpenTofu decrypts `platform.enc.yaml` with that key.
4. OpenTofu writes each secret into the cluster as a Kubernetes Secret (for example `tracestock-root-ca`).
5. Argo CD and the platform read those Secrets.

### Why this way

We moved through three stages:

1. **Files on disk** (`~/.ssh`, `~/.tracestock`): simple, but a new machine could not rebuild without copying files by hand.
2. **SOPS + age**: every secret is versioned in Git, and one key unlocks them ([ADR 0005](../adr/0005-toolbox-and-sops.md)).
3. **The age key committed as well**: your decision, so a fresh clone works with nothing else.

The alternative is a vault such as OpenBao, which is in the plan. A vault still needs its own "unseal" keys at start, so the bootstrap problem never fully disappears.

### Security notes

- With the age key in the repo, **read access to the repo is read access to every secret**. The repo being private is the only lock. Before you ever share the repo or make it public: remove `secrets/age.key`, create a new age key, re-encrypt the file, and replace every secret in it (the steps are in ADR 0005).
- OpenTofu's **state file** (`deploy/tofu/terraform.tfstate`) stores generated passwords as plain text. It stays on your machine and is ignored by Git. Where the provider supports it, a **write-only** attribute keeps a value out of the state completely. The Harbor robot's password uses one:

  ```hcl
  secret_wo         = random_password.ci_robot.result   # sent to Harbor, never stored in state
  secret_wo_version = 1                                 # bump to rotate
  ```

---

## 7. The toolbox image

### Background

The platform scripts need seven command-line tools: k3d, OpenTofu, kubectl, Helm, sops, age and cosign. Installing them on every machine causes three problems: versions differ between machines, installs differ between Windows and Linux, and on this laptop antivirus blocked two of them (`kubectl.exe` and `sops.exe` failed with "Access is denied").

### What we built

One Docker image, `deploy/toolbox/Dockerfile`, contains every tool at a pinned version. Each download is checked against the publisher's checksum, so a tampered download fails the build:

```dockerfile
ARG TOFU_VERSION=1.13.11
RUN f="tofu_${TOFU_VERSION}_linux_${TARGETARCH}.zip"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/tofu_${TOFU_VERSION}_SHA256SUMS" | grep " $f\$" | sha256sum -c -
```

The scripts never call a tool directly. They call `Invoke-Tool` (in `deploy/k3d/common.ps1`), which runs it in the toolbox:

```powershell
Invoke-Tool kubectl @('get', 'nodes')
# runs: docker run --rm -v <repo>:/work -v ~/.tracestock:/tb/.tracestock ... tracestock-toolbox:<hash> kubectl get nodes
```

### What happens, step by step

1. `common.ps1` hashes the Dockerfile, for example `6d76dbcaa41a`.
2. If the image `tracestock-toolbox:6d76dbcaa41a` does not exist yet, it builds it (about 35 s, once).
3. Each tool call starts a short-lived container from that image, with the repo and `~/.tracestock` mounted.
4. On Linux, the container runs as your own user, so files it writes (such as `~/.kube/config`) stay yours.

### Consequences

- A machine needs only Docker, PowerShell 7 and git ([docs/new-machine.md](../new-machine.md)).
- Every tool call costs about 2 seconds more than a native call.
- The backend twin is `global.json` plus a lock file, but for the whole toolchain.

---

## 8. Networking: nothing exposed, one name everywhere

### Background: how a request reaches a pod

From your browser to Grafana's pod, a request passes four hops:

1. **Your browser** connects to `127.0.0.1:9443`.
2. **Docker** forwards that port into the cluster's load-balancer container.
3. **Traefik**, the **ingress controller** (a reverse proxy, like nginx or YARP), reads the `Host` header `grafana.localhost` and picks the matching Ingress rule.
4. The rule names a **Service**, which sends the request to a Grafana **pod**.

**Binding**: a program that listens on `0.0.0.0` accepts connections on every network interface, including Wi-Fi. A program that listens on `127.0.0.1` accepts only connections from the same machine.

### What went wrong: exposed to the Wi-Fi

Docker first published ports 9080 and 9443 on `0.0.0.0`. Anyone on the same network could have reached the login pages of Argo CD, Grafana and Harbor. Windows Firewall might have blocked them, but we could not prove it.

We tried to bind to `127.0.0.1` plus the cluster's network gateway, and Docker Desktop refused:

```text
listen tcp4 172.28.0.1:19999: can't bind on the specified endpoint
```

### What we built instead

Every port now listens on `127.0.0.1` only. The difficulty: the name `harbor.localhost:9443` must still work from three different places, and each place looks names up differently.

| From | Looks the name up in | Gets | Then reaches Traefik through |
|---|---|---|---|
| Your laptop (browser, `docker push`) | Windows hosts file | `127.0.0.1` | Docker's published port 9443 |
| A cluster node (containerd pulling an image) | The node's hosts file, written by k3d | `127.0.0.1` | The node itself: k3s serves Traefik's port 9443 on every node |
| A pod (a CI runner) | The cluster's DNS server, CoreDNS | Traefik's internal address | Directly |

Two settings make this work. In `deploy/k3d/cluster.yaml`, Traefik is told to use the same ports inside the cluster as on the laptop:

```yaml
ports:
  web:       { exposedPort: 9080 }
  websecure: { exposedPort: 9443 }
```

And CoreDNS rewrites the name for pods:

```text
rewrite stop {
  name exact harbor.localhost traefik.kube-system.svc.cluster.local
  answer auto
}
```

We tested each path: a push from the laptop, a pull by a node, and a call from a pod (`401 Unauthorized`, which means Harbor answered and wants a login). Then we checked the bindings:

```text
6443/tcp -> 127.0.0.1:6550, 9080/tcp -> 127.0.0.1:9080, 9443/tcp -> 127.0.0.1:9443
```

### A gotcha worth remembering

`curl` treats **every** name ending in `.localhost` as `127.0.0.1`, without asking DNS. Inside a pod, `127.0.0.1` is the pod itself, so a curl test said "unreachable" while Harbor worked fine for every other tool. Our test gives curl the DNS answer explicitly:

```sh
curl --resolve "harbor.localhost:9443:$(getent hosts harbor.localhost | cut -d' ' -f1)" https://harbor.localhost:9443/v2/
```

### Consequences

- Nothing is reachable from the network ([ADR 0006](../adr/0006-loopback-ports-and-in-cluster-routing.md)).
- The same pattern fits a real server: only a reverse proxy faces the internet, and everything else stays internal.

---

## 9. CI/CD: from push to production

### Background

- **CI (continuous integration)**: every change is built and tested automatically.
- **CD (continuous delivery)**: every passing change is released automatically.
- A **runner** is the machine that runs a CI job. GitHub offers its own runners in its cloud.

GitHub's runners cannot reach Harbor, because Harbor lives on your laptop behind `127.0.0.1`. So the build must run **inside** the cluster.

### What we built: the runners

**Actions Runner Controller (ARC)** runs GitHub runners as pods in our cluster:

```mermaid
sequenceDiagram
    participant GH as GitHub
    participant L as Listener pod (in the cluster)
    participant R as Runner pod (in the cluster)
    L->>GH: Any jobs for tracestock-k3d? (outgoing call)
    GH-->>L: Yes, one job
    L->>R: Start a runner pod
    R->>GH: Register, take the job
    R->>GH: Send logs and the result
    Note over R: Job done, pod deleted
```

The direction matters: **the cluster always calls GitHub, and GitHub never calls the cluster.** So no port is opened to the internet.

The listener proves who it is with a **GitHub App** named `tracestock-arc-arashzj`. An App is a robot identity, better than a personal token for three reasons:

- **Scope**: it may only touch this one repo, with three permissions (read Actions, manage runners, read metadata).
- **Short-lived tokens**: its private key is used to request a token that expires after one hour.
- **Not a person**: it keeps working if your own account changes, and GitHub's audit log shows the App.

A workflow picks these runners with `runs-on: tracestock-k3d`.

### What we built: the pipeline

`.github/workflows/release.yml` runs on every push to `main` that touches code, every Monday at 03:00 UTC, and on demand. Its steps:

```yaml
- name: Build and test
  run: dotnet test --solution TraceStock.slnx

- name: Build and push the image
  run: |
    tag="sha-${GITHUB_SHA::7}-r${GITHUB_RUN_NUMBER}"
    digest=$(dotnet publish "$PROJECT" -c Release /t:PublishContainer \
      -p:ContainerRegistry="$HARBOR_REGISTRY" -p:ContainerImageTags="$tag" \
      -getProperty:GeneratedContainerDigest)

- name: Sign the image
  run: cosign sign --yes --key env://COSIGN_PRIVATE_KEY ... "$HARBOR_REGISTRY/tracestock/$SERVICE@$digest"

- name: Deploy through Git
  run: |
    sed -i "s/^  tag: .*/  tag: $tag/" "$CHART_VALUES"
    git commit -am "Deploy $SERVICE $tag"
    git push origin HEAD:main
```

### What happens, step by step

1. **Tests run first.** If they fail, nothing is built.
2. **The .NET SDK builds the image itself.** It compiles the app, downloads the base image layers from Microsoft, adds a layer with our app, and pushes the result to Harbor. **No Docker and no Dockerfile are involved.** It prints the **digest** of what it pushed, for example `sha256:f711b777…`.
3. **Cosign signs by digest, not by tag.** A tag can be moved to another image later; a digest is the content's hash, so the signature can only ever match that exact image.
4. **The job commits the new tag.** The commit appears on `main`, for example `Deploy ingestion-api sha-a1d2908-r2`. Argo CD deploys it (chapter 2).

### Why this way

- **Our own signing key, not "keyless" signing.** Keyless signing writes every image name to a **public** log (Sigstore's Rekor). For a private project that leaks names. Our key pair is generated once: the private key is in SOPS, and the public key is committed at `deploy/cosign/cosign.pub`.
- **Signing without the public log.** Cosign v3 uploads to that log by default. The file `deploy/cosign/signing-config.json` lists no log servers, so Cosign signs privately.
- **A unique tag per build** (`sha-<commit>-r<run number>`). The weekly rebuild of the same commit must produce a new tag. Otherwise Argo CD would see no change, and `git commit` would fail with "nothing to commit".
- **No endless loop.** The deploy commit is a push to `main`, which could start the workflow again. GitHub does not start workflows from commits made with the job's own `GITHUB_TOKEN`, so the loop cannot happen.
- **Credentials stay in the cluster.** The Harbor robot password and the signing key reach the runner pod as environment variables from Kubernetes Secrets, set in `deploy/gitops/platform/arc/runners.yaml`:

  ```yaml
  envFrom:
    - secretRef: { name: harbor-robot-ci }   # HARBOR_REGISTRY, HARBOR_USERNAME, HARBOR_PASSWORD
    - secretRef: { name: ci-signing }        # COSIGN_PRIVATE_KEY, COSIGN_PASSWORD, TRACESTOCK_ROOT_CA
  ```

  They are never stored as GitHub secrets ([ADR 0008](../adr/0008-ci-cd-pipeline.md)).

### What went wrong

- **A YAML mistake made a workflow invisible.** A line like `run: curl ... "Harbor /v2/: HTTP ..."` contained `: `, which YAML reads as a key. The whole file failed to parse, and GitHub reported "Workflow does not have 'workflow_dispatch' trigger". Using a block (`run: |`) fixed it.
- **The runner template must be live before the job starts.** When a commit changes the runner settings and the code together, Argo CD must apply the new runner template before the job's pod starts. That is why `sync.ps1` runs right after such pushes.

### Consequences

- About 1.5 minutes per release, plus about 12 seconds for Argo CD's rollout.
- After every push that touches code, `main` gets an extra commit from the bot. Run `git pull` before your next push.

---

## 10. Vulnerabilities and the supply chain

### Background: how a scan works

A vulnerability scanner **never runs** the image. It reads it, like reading an invoice:

1. It unpacks the layers.
2. It finds each package database: `dpkg` for Ubuntu, `rpm` for Azure Linux, `apk` for Alpine, and `.deps.json` for NuGet packages.
3. It lists every package with its version, for example `openssl 3.0.13-0ubuntu3.17`. That list is the SBOM.
4. It compares each package with vulnerability databases: the public CVE list, each Linux distribution's own advisories, and GitHub's advisories.
5. It reports each match with a **severity** (Low to Critical) and a **status**:
   - `fixed`: a newer package version contains the fix.
   - `affected`: the vendor knows about it, but no fix exists yet.

A finding means "**this package version is present**". It does **not** mean "someone can exploit it here", because our app may never call the affected code.

### What we found and measured

Our first image showed **37 Medium findings**, and **none in our code**. All were in Ubuntu packages of the base image: `libc6`, `openssl`, `libstdc++6`, `libicu74`. We then scanned five possible base images with the same scanner:

| Base image | Critical | High | Medium | With a fix | Size |
|---|---|---|---|---|---|
| Ubuntu `noble-chiseled-extra` (ours) | 0 | 0 | 37 | 8 | 69 MB |
| Ubuntu `noble-chiseled` | 0 | 0 | 36 | 8 | 54 MB |
| Azure Linux 3.0 distroless | 0 | 2 | 8 | 10 of 10 | 61 MB |
| Alpine | 0 | 7 | 10 | 27 | 53 MB |
| Chainguard (only .NET 11 on its free tier) | 0 | 0 | 0 | 0 | 75 MB |

The important column is "**with a fix**". On Ubuntu, most findings had no fix yet, so rebuilding does not remove them. On Azure Linux, every finding had a fix. You chose to keep Ubuntu, which is familiar and matches the planned server OS ([ADR 0009](../adr/0009-base-image-and-vulnerability-loop.md)).

### What we built: a loop

The base-image choice matters less than this loop:

- **A weekly rebuild** (Mondays 03:00 UTC): picks up the base image Microsoft republishes with patches, even when our code did not change.
- **A daily re-scan** in Harbor: new vulnerabilities are published every day for packages that are already in running images.
- **A gate**: Harbor refuses images with a Critical finding.

The loop already worked once: the next build had **29** findings instead of 37, without any change to our code.

### The biggest security fix of the phase: no more privileged runners

At first, each runner pod contained a **privileged Docker engine** (Docker-in-Docker). "Privileged" means the container has almost the same power as the machine itself. Here is what one compromised build dependency could have done:

1. During `dotnet restore`, a malicious package runs code inside the runner.
2. Through the privileged Docker engine, it starts a container that mounts the node's whole disk.
3. From the node, it reads every pod's Secrets on that machine: Harbor's admin password, Argo CD's keys, the CA.
4. It controls the cluster.

Our .NET build does not use Docker, so we removed it. Now a compromised step is stuck inside an ordinary container. Jobs that really need Docker (for example Testcontainers integration tests) will run on GitHub's own runners, which have Docker and do not need Harbor.

The cost: images for Python services and the TypeScript UI need a `Dockerfile` build, and that builder must run in the cluster without privileges. **Rootless BuildKit** is planned for that.

### What risk remains

A malicious step inside a release job can still use what **that job** is given: the robot password, the signing key (so it could sign a bad image) and the job's `GITHUB_TOKEN`. That is the normal level for CI, the same as on GitHub's runners. Two improvements are planned in ADR 0009: harden the runner pod's settings, and move the signing key into OpenBao, so a job can **ask** for a signature but never **read** the key.

---

## 11. The service itself

### What we built

```text
src/ServiceDefaults        shared setup for every .NET service
src/Ingestion.Api          the first service (feature F2, a skeleton for now)
tests/Ingestion.Api.Tests  xUnit tests
deploy/helm/ingestion-api  its Helm chart
```

**`ServiceDefaults`** comes from the Aspire template. Every service calls `builder.AddServiceDefaults()` and gets the same OpenTelemetry setup, health endpoints and HTTP resilience (retries and timeouts for outgoing calls).

**Configuration, not code.** Settings live in `appsettings.json` and are read through an options class:

```json
"Build": { "Version": "local" }
```

```csharp
internal sealed class BuildOptions
{
    public const string SectionName = "Build";
    public string Version { get; init; } = "unknown";
}
```

In the cluster, Helm overrides it with an environment variable. .NET maps `Build__Version` to the key `Build:Version` (a double underscore means "go one level deeper"):

```yaml
- name: Build__Version
  value: {{ .Values.image.tag | quote }}
```

So `/hello` answers:

```json
{ "message": "Hello from TraceStock ingestion", "version": "sha-fe938e6-r5", "traceId": "f257a017…" }
```

### Probes: how Kubernetes knows a pod is healthy

```yaml
readinessProbe:
  httpGet: { path: /health, port: http }   # "may I send you traffic?"
livenessProbe:
  httpGet: { path: /alive, port: http }    # "are you stuck? if so, I restart you"
```

During a rollout, the trace is:

1. Kubernetes starts the new pod and keeps the old one.
2. It calls `/health` on the new pod until it answers `Healthy`.
3. Only then does it send traffic to the new pod, and stop the old one.
4. For a moment, the ingress can still route to the old pod. That once caused a `Bad Gateway` in the demo, so `demo.ps1` retries `/hello` for up to 30 seconds.

### Hardening: the pod's security settings

The image is **Ubuntu chiseled**: no shell, no package manager, and it runs as a non-root user (UID 1654). If an attacker got code execution inside it, they would find almost no tools. The pod adds more limits (`templates/deployment.yaml`):

```yaml
automountServiceAccountToken: false   # the pod cannot talk to the Kubernetes API
securityContext:
  runAsNonRoot: true
  seccompProfile: { type: RuntimeDefault }   # block unusual system calls
containers:
  - securityContext:
      allowPrivilegeEscalation: false
      readOnlyRootFilesystem: true           # only /tmp is writable
      capabilities: { drop: ["ALL"] }        # no special Linux powers
```

### Why a hand-written Helm chart

The chart is written by hand, so every field above is visible and reviewed. The alternative, generating charts from the Aspire AppHost, would hide these settings in generated output ([ADR 0007](../adr/0007-hand-written-helm-charts.md)). Helm "helpers" (`templates/_helpers.tpl`) keep the shared labels in one place.

---

## 12. Security summary

| Threat | What protects against it now | What remains |
|---|---|---|
| Someone on your Wi-Fi opens the UIs | Every port bound to `127.0.0.1` | A real server needs a firewall and a public TLS front door |
| A bad image runs in the cluster | Harbor serves only signed images without Critical findings | A stolen signing key could sign a bad image |
| A compromised build step takes over the node | Runner pods are unprivileged | The step can still use the job's own credentials |
| The signing key leaks from a job | It exists only as an env var in runner pods, inside the cluster | Planned: OpenBao signs on request |
| Repo read access exposes secrets | The repo is private | The age key is committed: rotate everything before sharing |
| Old packages in images | Weekly rebuild, daily re-scan, Critical gate | Medium findings without fixes stay on Ubuntu |
| Hand-made changes to the cluster | Argo CD changes them back | NetworkPolicies are off locally (chapter 1) |
| A pod attacks the Kubernetes API | No service-account token mounted | — |

## 13. DevOps lessons

1. **Every render must give the same result.** Random values in templates cause endless restarts (Grafana, Harbor).
2. **Fail fast, with a time limit on every wait.** One missing timeout hung for 10 minutes.
3. **Measure, do not guess.** RAM, scan counts and timings were measured. Two of my guesses were wrong: a "3-minute rebuild" (it was 5–6 minutes) and "Docker trusts loopback registries" (it did not, for the token call).
4. **Keep the fast paths fast.** `up.ps1` takes about 8 seconds when healthy, because each step is skipped when its result already exists.
5. **One name everywhere** for anything written into references or signatures, such as the registry name.
6. **Pull, do not push, to production.** CI writes Git, and the cluster pulls.
7. **Least privilege everywhere:** a scoped GitHub App, a project-only robot account, unprivileged pods, a read-only deploy key.
8. **Decide on paper.** Each ADR records two options, the reason for the choice, and its consequences, so any decision can be revisited later.

## 14. Was it worth it?

The simpler alternative is Docker Compose on one server: `docker compose pull && docker compose up -d`. It takes about a day to set up and has far fewer moving parts.

| | Docker Compose | Phase 1 platform |
|---|---|---|
| Setup effort | About a day | Three weeks of evenings |
| Rebuild from scratch | Manual steps | One command, about 6 minutes, from Git |
| Deploy | Someone runs a command | A push; nobody touches the server |
| Image trust | Whatever was pushed | Signed, scanned, refused if unsafe |
| Seeing problems | Logs per container | Metrics, logs and traces linked by trace ID |
| RAM when idle | Under 1 GB | About 3.5 GB |
| Things to keep updated | Few | Many platform parts |

For a portfolio aimed at Lead and AI-platform roles, the depth is the point: each row on the right is something an interviewer can ask about, and the ADRs show the reasoning. For a small production app, Compose is often enough.
