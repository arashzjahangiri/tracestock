# 8. GitOps with Argo CD: Let Git Run Your Cluster

*Part 8 of the series "Building a Production-Grade Platform on Your Laptop". How a program inside the cluster keeps it equal to a Git repository, how a whole platform installs itself in the right order, and what happens in the minute between a commit and a running pod.*

## Two ways to deploy

Every article so far has ended in the same place: something changes in Git, and the cluster follows. This article explains the program that makes that happen, and why the project deploys this way at all.

There are two ways to get a change into a cluster.

The first is **push**. A script or a CI job runs `kubectl apply` or `helm upgrade` against the cluster. It is simple, and it is how most people start. But the job needs administrator access to the cluster, so the CI system holds the keys to production. And the cluster only matches whatever the last job ran. If someone changes something by hand afterwards, nothing notices.

The second is **pull**, better known as **GitOps**. A program runs **inside** the cluster, reads a Git repository, and applies what it finds. CI never touches the cluster; it only writes to Git. The program also keeps checking, so a change made by hand is noticed and undone.

```mermaid
flowchart LR
    subgraph push["Push"]
        ci1["CI job<br/>(holds cluster admin keys)"] -->|"kubectl apply"| k1["Cluster"]
    end
    subgraph pull["Pull (GitOps)"]
        ci2["CI job<br/>(no cluster access)"] -->|"commit"| git[("Git")]
        argo["Argo CD<br/>(inside the cluster)"] -->|"reads"| git
        argo -->|"applies, and keeps applying"| k2["Cluster"]
    end
```

The project chose pull, and the reasons are the ones that matter in real teams:

- **History and review.** The state of the cluster is a list of commits. You can read who changed what and why, review a change before it happens, and undo it with `git revert`.
- **Self-healing.** A change made by hand in the cluster is reverted automatically. Git stays the truth.
- **Security.** The CI system never holds cluster credentials. Only Argo CD, already inside the cluster, can change it.
- **Rebuild from scratch.** A new cluster becomes identical to the old one by reading the same repository. Article 4 showed that a complete rebuild takes 5 to 7 minutes.

If you are a backend developer, the closest thing you already know is a **reconciliation job**: a background worker that keeps a cache equal to a database. Here, the cluster is the cache, and Git is the database.

## What Argo CD is

**Argo CD** is the most widely used GitOps tool for Kubernetes. It runs as a few pods in the namespace `argocd`, and three of them do the main work:

- The **repo server** fetches the Git repository and **renders** it into plain Kubernetes YAML. If a folder holds a Helm chart, it runs Helm's rendering, exactly like `helm template` in Article 7.
- The **application controller** compares that rendered YAML with what is running in the cluster. Every difference makes the application **OutOfSync**, and with automatic sync turned on, the controller applies the difference.
- The **server** offers a web interface and an API. In this project it is at `http://argocd.localhost:9080`, and it shows every application, every object and every difference.

The unit Argo CD works with is the **Application**: a small Kubernetes object that says "take these files from this place, and keep them applied to that namespace".

## An Application, line by line

Here is the Application that deploys our own service, `deploy/gitops/apps/ingestion-api.yaml`:

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: ingestion-api
  namespace: argocd
  annotations:
    argocd.argoproj.io/sync-wave: "10"
  finalizers:
    - resources-finalizer.argocd.argoproj.io/background
spec:
  project: default
  source:
    repoURL: git@github.com:arashzjahangiri/tracestock.git
    targetRevision: main
    path: deploy/helm/ingestion-api
  destination:
    server: https://kubernetes.default.svc
    namespace: tracestock
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - CreateNamespace=true
```

- **`apiVersion: argoproj.io/v1alpha1`** and **`kind: Application`**: an Application is not a built-in Kubernetes type. Argo CD adds it to the cluster as a **custom resource**, and from then on it behaves like any other object: you can `kubectl get applications`.
- **`metadata.namespace: argocd`**: Applications live in Argo CD's own namespace, whatever they deploy.
- **`argocd.argoproj.io/sync-wave: "10"`** sets the order of installation. Lower waves go first. Our service is in wave 10, after the whole platform. The next sections explain waves.
- **`finalizers`** tells Kubernetes what to do when the Application is deleted: delete everything it created, too, in the background. Without it, deleting an Application would leave its pods and services behind as orphans.
- **`project: default`**: Argo CD projects can restrict what an Application may deploy, and where. A single-person platform uses the default project.
- **`source`** is where the files come from: the repository's SSH address, the branch **`main`**, and the folder **`deploy/helm/ingestion-api`**. Because that folder holds a `Chart.yaml`, Argo CD knows it is a Helm chart and renders it.
- **`destination`** is where the files go. **`https://kubernetes.default.svc`** is the address of the cluster's own API, as seen from inside the cluster: Argo CD deploys into the cluster it runs in. **`namespace: tracestock`** is the target namespace.
- **`syncPolicy.automated`** turns on automatic sync. Without it, Argo CD would only report differences and wait for someone to press "Sync".
- **`prune: true`** deletes objects that were removed from Git. Without it, deleting a file from the repository would leave the object running in the cluster.
- **`selfHeal: true`** reverts changes made directly in the cluster. Without it, Argo CD would only fix differences when Git changes.
- **`CreateNamespace=true`** creates the namespace `tracestock` if it does not exist yet.

## The app of apps

The platform has twelve parts: certificates, monitoring, logs, traces, the registry, the CI runners, the image builder, our service, and more. Each one has its own Application file. Who creates those Applications?

The answer is one more Application, named **`root`**, that points at the folder `deploy/gitops/apps`. Every file in that folder is itself an Application. Argo CD applies them, and then each of them deploys its own part. This pattern is called the **app of apps**.

```mermaid
flowchart TB
    tofu["OpenTofu<br/>(Article 6)"] -->|"creates once"| root["Application: root<br/>path: deploy/gitops/apps"]
    root --> w0["wave 0<br/>cert-manager"]
    root --> w1["wave 1<br/>cert-manager-issuers"]
    root --> w2["wave 2<br/>kube-prometheus-stack, loki, tempo"]
    root --> w3["wave 3<br/>otel-collector, harbor, arc-controller"]
    root --> w4["wave 4<br/>arc-runners, buildkit"]
    root --> w10["wave 10<br/>ingestion-api"]
```

The only Application not stored in that folder is `root` itself. OpenTofu creates it during the bootstrap, as Article 6 showed. After that, adding a new part to the platform means adding one file to `deploy/gitops/apps` and pushing. Nothing else.

Here is the real state of all of them, from `kubectl get applications -n argocd`, with the wave and the Git commit each one has applied:

```text
NAME                    WAVE     SYNC     HEALTH    REVISION
cert-manager            0        Synced   Healthy   v1.21.3
cert-manager-issuers    1        Synced   Healthy   d59caa5300a0...
kube-prometheus-stack   2        Synced   Healthy   <none>
loki                    2        Synced   Healthy   <none>
tempo                   2        Synced   Healthy   <none>
arc-controller          3        Synced   Healthy   0.15.1
harbor                  3        Synced   Healthy   <none>
otel-collector          3        Synced   Healthy   <none>
arc-runners             4        Synced   Healthy   <none>
buildkit                4        Synced   Healthy   d59caa5300a0...
ingestion-api           10       Synced   Healthy   d59caa5300a0...
root                    <none>   Synced   Healthy   d59caa5300a0...
```

- **SYNC** says whether the cluster matches Git. **HEALTH** says whether the objects work: pods running and ready, certificates issued, and so on. An application can be in sync and still unhealthy, for example while a pod is starting.
- **REVISION** shows what was applied. For apps that read our repository, it is the Git commit. For a chart from a public repository, such as cert-manager, it is the chart's version. Apps that combine a public chart with our values file (the two-source pattern from Article 7) show no single revision here.

## Sync waves: installing in the right order

The parts of a platform depend on each other, and they cannot all be installed at once. The project's `deploy/gitops/README.md` gives the order:

- **Wave 0: cert-manager.** Almost everything needs certificates.
- **Wave 1: cert-manager-issuers.** The project's certificate authority. It uses resource types that only exist once cert-manager is installed.
- **Wave 2: Prometheus with Grafana, Loki, Tempo.** The monitoring stores need certificates for their web pages.
- **Wave 3: the OpenTelemetry Collector, Harbor, the ARC controller.** The Collector sends data to the stores of wave 2.
- **Wave 4: the ARC runners and BuildKit.** The runners need the ARC controller.
- **Wave 10: our services.** They need everything above, including Harbor, which holds their images.

Within one sync, Argo CD applies wave 0 first, waits until everything in it is **healthy**, then moves to wave 1, and so on. The gap between 4 and 10 is deliberate: it leaves room for future platform parts without renumbering our services.

Wave 1 shows why the order matters. Its manifests contain a `ClusterIssuer`, a resource type that cert-manager adds to the cluster. If Argo CD tried to apply it before cert-manager was installed, Kubernetes would reply that it has never heard of that type. That Application also carries the option `SkipDryRunOnMissingResource=true`, which tells Argo CD not to fail its pre-check on a type that does not exist yet, but will by the time the wave runs.

## A hidden detail: health for Applications

There is a catch in the app of apps, and it took a setting to fix. For `root`, the "objects" it deploys are Applications. To wait between waves, Argo CD must know whether a child Application is healthy. Argo CD stopped judging the health of Applications by default some versions ago, so out of the box, every child Application counts as healthy the moment it is created. The waves would then all start almost at once.

The fix is a few lines of configuration, in `deploy/tofu/values/argo-cd.yaml`, which OpenTofu passes to the Argo CD chart:

```yaml
configs:
  params:
    server.insecure: true
  cm:
    timeout.reconciliation: 30s
    resource.customizations.health.argoproj.io_Application: |
      hs = {}
      hs.status = "Progressing"
      hs.message = ""
      if obj.status ~= nil then
        if obj.status.health ~= nil then
          hs.status = obj.status.health.status
          if obj.status.health.message ~= nil then
            hs.message = obj.status.health.message
          end
        end
      end
      return hs
```

- **`server.insecure: true`** makes the Argo CD server speak plain HTTP. That is safe here because HTTPS ends at Traefik, the ingress controller, in front of it (Article 10).
- **`timeout.reconciliation: 30s`** makes Argo CD check Git every 30 seconds instead of the default 3 minutes. On a laptop, a faster feedback loop is worth the few extra Git requests.
- **`resource.customizations.health.argoproj.io_Application`** gives Argo CD a health check for objects of kind `Application`. The check is a short script in **Lua**, a small language Argo CD embeds for this purpose.
- **`hs = {}`** creates the result, and **`hs.status = "Progressing"`** sets the default: an Application counts as still in progress until proven otherwise.
- **`if obj.status ~= nil then`** checks that the child Application has a status at all. In Lua, `~=` means "not equal" and `nil` means "nothing". A brand new Application has no status yet.
- **`hs.status = obj.status.health.status`** copies the child's own health, such as `Healthy` or `Degraded`, into the result, together with its message.
- **`return hs`** hands the result back to Argo CD.

With this, `root` waits for each wave's Applications to be genuinely healthy before starting the next wave.

## From commit to running pod

Now we can follow a release through the system. The release pipeline (Article 15) builds and signs an image, then commits one changed line to `values.yaml`, as Article 7 showed. From there:

```mermaid
sequenceDiagram
    participant CI as Release pipeline
    participant Git as GitHub
    participant Argo as Argo CD
    participant K8s as Kubernetes
    CI->>Git: commit "Deploy ingestion-api sha-19a47b2-r9"
    Argo->>Git: fetch (every 30 s)
    Argo->>Argo: render the chart with the new values
    Argo->>Argo: compare: only the image tag differs
    Argo->>K8s: apply the new Deployment
    K8s->>K8s: rolling update (Article 2)
```

1. Within 30 seconds, Argo CD fetches the repository and sees the new commit.
2. It renders the `ingestion-api` chart with the new `values.yaml`.
3. It compares the result with the cluster. Only one field differs: the image tag in the Deployment, and the version labels that come with it.
4. Because automatic sync is on, it applies that difference.
5. Kubernetes starts the rolling update from Article 2: new pod first, old pod removed once the new one is ready.

Argo CD keeps a history of what it deployed. Here are the last entries for our service, from the Application's status:

```text
4 c2a72a57fec8... 2026-12-09T11:26:08Z
5 fe938e6cf76c... 2026-12-09T11:28:37Z
6 e59209b5c643... 2026-12-09T11:31:24Z
7 a55cd28e7d15... 2026-12-10T10:57:59Z
8 f0b47a90d230... 2026-12-11T12:59:00Z
```

Each line is one deployment: a number, the Git commit, and the time. The last one, `f0b47a9`, is exactly the bot commit we read in Article 7.

## Not waiting 30 seconds

Waiting up to 30 seconds after every push is fine for a pipeline, but slow when you are working. The project's script `deploy/k3d/sync.ps1` asks Argo CD to look now, and then waits until everything has really applied the new commit. Its core is three steps:

```powershell
$since = (Get-Date).ToUniversalTime().AddSeconds(-1)
Invoke-Tool kubectl @('-n', 'argocd', 'annotate', 'applications', '--all',
    'argocd.argoproj.io/refresh=normal', '--overwrite', '--request-timeout=10s') | Out-Null
Wait-Apps -TimeoutSeconds $TimeoutSeconds -Since $since
```

- **`$since`** records the moment of the request, in UTC.
- **`kubectl annotate ... argocd.argoproj.io/refresh=normal`** puts an annotation on every Application. Argo CD watches for this annotation and treats it as "fetch Git and compare now". It removes the annotation when it is done.
- **`Wait-Apps ... -Since $since`** polls the Applications until all of them are `Synced` and `Healthy`, with a time limit.

The `-Since` part prevents a subtle mistake. Right after a push, every Application still reports `Synced` and `Healthy`, but for the **old** commit, because Argo CD has not looked yet. A naive script would see "all healthy" and report success before anything happened. So `Wait-Apps` also checks each Application's `reconciledAt` time, and only counts an Application whose last comparison started after `$since`:

```powershell
$pending = $apps | Where-Object {
    $_.status.sync.status -ne 'Synced' -or $_.status.health.status -ne 'Healthy' -or
    ($Since -and ([datetime]$_.status.reconciledAt).ToUniversalTime() -lt $Since)
}
```

- An Application is **pending** if it is not synced, or not healthy, or if its last comparison is older than the request.
- The script ends successfully only when no Application is pending. A sync error stops it immediately with Argo CD's message, and the time limit stops it if something never settles.

## Watching self-healing happen

The claim that Argo CD reverts manual changes is easy to test. Our service should run one replica, as `values.yaml` says. Let us change it by hand:

```bash
kubectl -n tracestock scale deployment/ingestion-api --replicas=2
```

Then we check the Deployment every two seconds. The real result:

```text
deployment.apps/ingestion-api scaled
reverted to 1 after 4s
```

Within four seconds, Argo CD noticed that the cluster said 2 while Git said 1, and set it back. The events show the extra pod being created and deleted again:

```text
ScalingReplicaSet   deployment/ingestion-api   Scaled down replica set ingestion-api-7499cdd99b from 2 to 1
SuccessfulDelete    replicaset/ingestion-api-7499cdd99b   Deleted pod: ingestion-api-7499cdd99b-flln9
```

The lesson for daily work: in a GitOps cluster, **you change Git, not the cluster**. A quick fix made with `kubectl` lasts only seconds. To scale the service for real, you change `replicas` in `values.yaml` and push.

## What went wrong while building this project

**Git said "deploy this image", but the image was not there.** The project runs on two machines, a Windows desktop and a Linux laptop, each with its own cluster and its own Harbor registry. Both clusters read the same Git repository. One day a release ran on the laptop: it pushed the new image to the laptop's Harbor and committed the new tag to Git. Argo CD on the desktop dutifully applied the new tag, but the desktop's Harbor had never received that image. The pod stayed in `ImagePullBackOff`, and the start script failed after 300 seconds.

This is a real limit of GitOps worth understanding: Git describes **what** should run, but everything that description refers to, such as images and external secrets, must also exist wherever it is applied. The project weighed two fixes in ADR 0010: a single shared registry for all machines, or letting each machine rebuild any deployed image its own Harbor lacks. A shared registry was ruled out by the storage and transfer limits of a free GitHub plan, so `up.ps1` now checks the local Harbor for every tag Git deploys and rebuilds a missing one from its commit. It measured 80 seconds for the build, push, scan and signature.

**A wave that took too long.** Article 6 told the story of a fresh cluster stuck half installed: on a 4-CPU machine, the monitoring stack of wave 2 took over 20 minutes to become healthy, Argo CD gave up on the root application, and it never retries a failed automatic sync of the same commit. The `retry` block in the root Application, with 12 attempts over about 30 minutes, is the GitOps side of that fix.

## Try it yourself

On the `lab` cluster from Article 4, you can install Argo CD and point it at a public example repository maintained by the Argo project. Use the lab, never the project's own cluster: that one already runs Argo CD, and these commands would overwrite its installation with a different version. Run them in the toolbox shell from Article 4, unless you have installed `kubectl` yourself; check first that `kubectl config current-context` prints `k3d-lab`.

```bash
kubectl create namespace argocd
kubectl apply -n argocd --server-side --force-conflicts -f https://raw.githubusercontent.com/argoproj/argo-cd/stable/manifests/install.yaml
kubectl -n argocd rollout status deployment/argocd-server
```

Then create an Application, saved as `guestbook.yaml`:

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: guestbook
  namespace: argocd
spec:
  project: default
  source:
    repoURL: https://github.com/argoproj/argocd-example-apps.git
    targetRevision: HEAD
    path: guestbook
  destination:
    server: https://kubernetes.default.svc
    namespace: guestbook
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - CreateNamespace=true
```

```bash
kubectl apply -f guestbook.yaml
kubectl -n argocd get applications
kubectl -n guestbook scale deployment/guestbook-ui --replicas=3
kubectl -n guestbook get deployment guestbook-ui
```

- The first commands install Argo CD from its official manifests and wait for its server. The Argo CD documentation asks for `--server-side`, because some of its type definitions are too large for a normal `kubectl apply`, and for `--force-conflicts`, so the install can take over fields another tool set earlier.
- `kubectl apply -f guestbook.yaml` creates the Application. Within a minute or two, `get applications` shows it `Synced` and `Healthy`; until the image is pulled, the health is `Progressing`. On the project's machine with a slow disk, the Argo CD rollout took about six minutes and the guestbook about two.
- The `scale` command changes the cluster by hand. Run the last command a few times: the first may still show `1/3`, and within seconds the replicas return to the number in Git, `1/1`.
- Remove the lab with `k3d cluster delete lab` when you are done.

## Summary

- **GitOps** means a program inside the cluster pulls the desired state from Git and keeps applying it. CI writes only to Git and never holds cluster credentials.
- **Argo CD** renders the repository, compares it with the cluster, and applies the differences. Its unit is the **Application**: files from one place, applied to one namespace.
- **`prune`** removes what was deleted from Git, and **`selfHeal`** reverts manual changes. In this cluster, a manual change lasted **four seconds**.
- The **app of apps** pattern lets one `root` Application create all others. A new platform part is one new file.
- **Sync waves** install parts in order, and a small **Lua health check** makes the root application wait for each wave.
- After a push, `sync.ps1` triggers a refresh and waits until every Application has **reconciled the new commit**, not just reported healthy.
- Git describes what should run; everything it refers to, such as **images**, must exist wherever it is applied.

## Next

Part 2 of the series is complete: we can describe a cluster in Git and let it build itself. Part 3 adds the platform services that every serious system needs. They all start with one question: how does a name like `harbor.localhost` reach the right program, from the laptop, from the cluster's machines and from inside a pod, without exposing anything to the network? The next article answers it, and the one after it adds HTTPS with our own certificate authority.
