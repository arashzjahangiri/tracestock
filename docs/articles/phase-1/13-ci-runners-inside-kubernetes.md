# 13. CI Runners Inside Kubernetes: Actions Runner Controller and GitHub Apps

*Part 13 of the series "Building a Production-Grade Platform on Your Laptop". How to run GitHub Actions jobs as short-lived pods inside your own cluster, how those pods prove who they are with a GitHub App, and how to create that App from scratch.*

## Where does a CI job actually run?

When you push code to GitHub and a workflow starts, the steps in the workflow file run on some computer. That computer is called a **runner**. A runner is an ordinary machine with one extra program on it, the **runner application**: a small agent from GitHub that asks GitHub for jobs, runs their steps, and sends back the logs and the result.

There are two kinds of runners.

- **GitHub-hosted runners** live in GitHub's cloud. You write `runs-on: ubuntu-latest`, and GitHub gives you a fresh virtual machine for the job and throws it away afterwards. You maintain nothing.
- **Self-hosted runners** are machines you provide. You install the runner application, register it with your repository, and give it a **label**, a name that workflows use to pick it. A workflow that says `runs-on: my-label` runs only on runners with that label.

This project uses both. The pull request workflow `ci.yml` runs on `ubuntu-latest`: it only builds and tests, and GitHub's machines are fine for that. The release workflows run on `tracestock-k3d`, a set of self-hosted runners inside our cluster.

## Why the build must run inside the cluster

The release job has to push images to Harbor, the registry from Article 12. Harbor lives at `harbor.localhost:9443`, and Article 9 made sure that address listens on `127.0.0.1` only. A GitHub-hosted runner in a data centre cannot reach your laptop's loopback address. That is the point of loopback: nothing on any network can reach it.

There are two ways out: expose Harbor to the internet, with a public address and an open port to defend, or move the build to where Harbor already is, into the cluster. ADR 0004 chose the second. The cluster can reach `harbor.localhost` through the CoreDNS rewrite from Article 9, so a runner pod can push to it like any other pod.

The important detail is the **direction of the connections**. A self-hosted runner never waits for GitHub to call it. It calls GitHub, over ordinary outgoing HTTPS, and asks "is there a job for me?". GitHub never opens a connection to the laptop. So no port is opened, no router is changed, and the laptop stays invisible from the outside.

## Actions Runner Controller

You could start one runner application in one pod and leave it running. That has two problems. A long-lived runner keeps files from one job to the next, so a job can see what the previous one left behind. And it holds memory all day on a laptop that has little to spare.

**Actions Runner Controller** (ARC) is GitHub's own Kubernetes operator for runners. An **operator** is a program that runs in the cluster and manages one kind of thing for you, using custom resource types that it adds to Kubernetes. ARC manages **runner scale sets**: a group of runners registered with GitHub under one name, which grows when jobs wait and shrinks to zero when there are none. Each runner is **ephemeral**: it takes exactly one job, and then its pod is deleted.

ARC has three moving parts:

- **The controller**, a Deployment in the namespace `arc-systems`. It watches ARC's custom resources and creates the other parts.
- **The listener**, one small pod per scale set, also in `arc-systems`. It keeps an open, long-running request to GitHub asking for jobs for its scale set.
- **The runner pods**, in the namespace `arc-runners`. They exist only while a job runs.

Here is what happens when a job is queued:

```mermaid
sequenceDiagram
    participant GH as GitHub
    participant L as Listener pod (arc-systems)
    participant C as ARC controller
    participant R as Runner pod (arc-runners)
    L->>GH: Any jobs for tracestock-k3d? (outgoing HTTPS)
    GH-->>L: Yes, one job
    L->>C: Scale the runner set to 1
    C->>R: Create a runner pod from the template
    R->>GH: Register, take the job
    R->>GH: Send logs and the result
    Note over R: Job done, pod deleted
    L->>C: Scale back to 0
```

Every connection to GitHub starts inside the cluster.

## Installing ARC with Argo CD

ARC is two Helm charts, one for the controller and one per scale set, installed by Argo CD as two Applications in `deploy/gitops/apps` (Article 8).

### The controller

`deploy/gitops/apps/arc-controller.yaml`:

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: arc-controller
  namespace: argocd
  annotations:
    argocd.argoproj.io/sync-wave: "3"
  finalizers:
    - resources-finalizer.argocd.argoproj.io/background
spec:
  project: default
  source:
    repoURL: ghcr.io/actions/actions-runner-controller-charts
    chart: gha-runner-scale-set-controller
    targetRevision: 0.15.1
    helm:
      releaseName: arc
  destination:
    server: https://kubernetes.default.svc
    namespace: arc-systems
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - CreateNamespace=true
      - ServerSideApply=true
```

- **`sync-wave: "3"`** installs the controller in wave 3. The runners come one wave later, because they need the controller's resource types.
- **`repoURL: ghcr.io/actions/actions-runner-controller-charts`** is not a Git repository and not a classic Helm repository. It is an **OCI registry**: GitHub's container registry, which can store Helm charts the same way it stores images.
- **`chart: gha-runner-scale-set-controller`** and **`targetRevision: 0.15.1`** pick the controller chart at a pinned version.
- **`releaseName: arc`** names the Helm release. This short name matters later: the chart names the controller's service account after it, `arc-gha-rs-controller`.
- **`namespace: arc-systems`** with **`CreateNamespace=true`** puts the controller and all listeners in their own namespace, which Argo CD creates.
- **`ServerSideApply=true`** lets Kubernetes itself merge the objects. ARC's custom resource definitions are very large, and classic client-side apply stores a copy of each object in an annotation with a size limit.

### The runner scale set

`deploy/gitops/apps/arc-runners.yaml`:

```yaml
metadata:
  name: arc-runners
  namespace: argocd
  annotations:
    argocd.argoproj.io/sync-wave: "4"
  # ...
spec:
  project: default
  sources:
    - repoURL: ghcr.io/actions/actions-runner-controller-charts
      chart: gha-runner-scale-set
      targetRevision: 0.15.1
      helm:
        releaseName: tracestock-k3d
        valueFiles:
          - $values/deploy/gitops/platform/arc/runners.yaml
    - repoURL: git@github.com:arashzjahangiri/tracestock.git
      targetRevision: main
      ref: values
  destination:
    server: https://kubernetes.default.svc
    namespace: arc-runners
  syncPolicy:
    # ... automated, prune, selfHeal, ServerSideApply as above
```

- **`sync-wave: "4"`** runs after the controller is healthy.
- **`chart: gha-runner-scale-set`** is the second chart: one installation of it is one scale set.
- **`releaseName: tracestock-k3d`** is the most important line in this file. The chart registers the scale set with GitHub under the release name, unless the values set another one. So this line defines the label that workflows use: `runs-on: tracestock-k3d`.
- **`sources`** is the two-source pattern from Article 7: the chart from the registry, and our settings file through **`$values`** from our own repository.
- **`namespace: arc-runners`** is where the runner pods will live. Notice that there is **no** `CreateNamespace=true` here. This namespace is created by OpenTofu, because the GitHub App's Secret must already be in it before the scale set starts. We come to that below.

## The scale set settings, line by line

All of our settings for the runners are in one file, `deploy/gitops/platform/arc/runners.yaml`:

```yaml
# Runner scale set for this repo. Workflows pick it with `runs-on: tracestock-k3d`
# (the release name). Pods start per job and stop after it, from 0 up to 2 at a time.
githubConfigUrl: https://github.com/arashzjahangiri/tracestock
# Created by OpenTofu (deploy/tofu/arc.tf) from the GitHub App key.
githubConfigSecret: arc-github-app

minRunners: 0
maxRunners: 2

# No Docker-in-Docker: .NET images come from the SDK, other images from the rootless BuildKit
# service, so runner pods stay unprivileged. Jobs that need Docker run on GitHub-hosted runners
# (ADR 0009, ADR 0011).
```

- **`githubConfigUrl`** says where the runners register: this one repository only. An organisation URL would share them with every repository in it.
- **`githubConfigSecret: arc-github-app`** names a Kubernetes Secret that holds the credentials ARC uses to talk to GitHub. The chart could also create that Secret from values, but then the private key would have to be in a values file in Git. Instead, it names a Secret that already exists in the same namespace, created by OpenTofu.
- **`minRunners: 0`** means no runner pod exists while nothing is queued.
- **`maxRunners: 2`** allows at most two jobs at the same time. A third job waits in GitHub's queue. On a laptop, this limit protects the memory.
- **The comment about Docker-in-Docker** records history. The first version of this file had `containerMode: type: dind`, which gave every runner pod its own privileged Docker engine. Article 16 tells why it was removed. Today the runner pods are ordinary, unprivileged pods.

### The runner pod template

The rest of the file describes the runner pod itself:

```yaml
template:
  spec:
    containers:
      - name: runner
        image: ghcr.io/actions/actions-runner:2.338.2
        command: ["/home/runner/run.sh"]
        envFrom:
          - secretRef:
              name: harbor-robot-ci
          - secretRef:
              name: ci-signing
        volumeMounts:
          - name: buildkit-client
            mountPath: /etc/buildkit-client
            readOnly: true
    volumes:
      - name: buildkit-client
        secret:
          secretName: buildkit-client-tls

controllerServiceAccount:
  namespace: arc-systems
  name: arc-gha-rs-controller
```

- **`template.spec`** is an ordinary pod spec, the same shape as the pod template in a Deployment (Article 2). ARC copies it into every runner pod it creates.
- **`name: runner`** must be exactly `runner`: that is how ARC finds the container in which to start the runner application.
- **`image: ghcr.io/actions/actions-runner:2.338.2`** is GitHub's official runner image, pinned to one version of the runner application.
- **`command: ["/home/runner/run.sh"]`** starts the runner application. When you write your own template, the chart uses your container as it is, so the command must be given.
- **`envFrom`** turns every key of a Secret into an environment variable in the container. **`harbor-robot-ci`** holds the Harbor robot account's login (Article 12), and **`ci-signing`** holds the image signing key, its password and the root CA certificate. Both Secrets are created by OpenTofu in `arc-runners`, so they never become GitHub secrets. Article 15 shows how the release job uses them.
- **`volumeMounts`** and **`volumes`** mount the Secret `buildkit-client-tls` as files under `/etc/buildkit-client`, read-only. It is a client certificate, issued by cert-manager, that lets jobs talk to the cluster's rootless image builder (ADR 0011).
- **`controllerServiceAccount`** tells the chart which service account the controller runs as, so it can give that account permission to manage pods and Secrets in `arc-runners`. The chart normally finds it by looking up the controller in the cluster. Argo CD renders charts without asking the cluster, so that lookup finds nothing, and we name it explicitly: namespace `arc-systems`, name `arc-gha-rs-controller`, the release name `arc` plus the chart's suffix.

## Authentication: why a GitHub App

ARC must prove to GitHub that it may register runners for this repository. There are two ways, and ADR 0004 compared them.

- **A personal access token**: one step to create, but it belongs to a person, it acts with that person's rights, and it lives for a long time.
- **A GitHub App**: a robot identity that you create once. It gets only the permissions you tick, only on the repositories you install it on. Its private key is the only long-lived secret. ARC uses that key to sign a short request that GitHub exchanges for an **installation token**, which expires after one hour.

The project chose the App: it does not depend on your own account, GitHub's audit log shows the App instead of you, and a leaked token is worthless an hour later.

An App needs three values, and ARC expects them under three fixed key names in the Secret:

- **`github_app_id`**: the App's number.
- **`github_app_installation_id`**: the number of one installation of the App, on one account or repository.
- **`github_app_private_key`**: the private key, in PEM format.

## How the credentials reach the cluster

Only one of the three values is secret: the private key. It lives encrypted in `secrets/platform.enc.yaml` under `github_app.private_key` (Article 5). The two numbers are not secret, and they sit in plain text in `deploy/tofu/variables.tf`:

```hcl
variable "arc_github_app_id" {
  description = "App ID of the GitHub App `tracestock-arc-arashzj` that registers ARC runners."
  type        = string
  default     = "6115654"
}

variable "arc_github_app_installation_id" {
  description = "Installation ID of that App on the tracestock repo."
  type        = string
  default     = "190448104"
}
```

OpenTofu joins them in `deploy/tofu/arc.tf`:

```hcl
# GitHub App credentials for the ARC runner scale set (deploy/gitops/apps/arc-runners.yaml).
# The private key comes from secrets/platform.enc.yaml.

resource "kubernetes_namespace_v1" "arc_runners" {
  metadata {
    name = "arc-runners"
  }
}

resource "kubernetes_secret_v1" "arc_github_app" {
  metadata {
    name      = "arc-github-app"
    namespace = kubernetes_namespace_v1.arc_runners.metadata[0].name
  }

  data = {
    github_app_id              = var.arc_github_app_id
    github_app_installation_id = var.arc_github_app_installation_id
    github_app_private_key     = local.secrets["github_app.private_key"]
  }
}
```

- **`kubernetes_namespace_v1.arc_runners`** creates the namespace `arc-runners`. This is why the Argo CD Application does not create it: OpenTofu runs before Argo CD installs anything.
- **`kubernetes_secret_v1.arc_github_app`** creates the Secret named in `githubConfigSecret`. ARC reads a pre-made Secret only from the scale set's own namespace, so it goes into `arc-runners`, through the reference to the namespace resource.
- **`data`** uses exactly ARC's three key names. The two numbers come from the variables, and the key from **`local.secrets["github_app.private_key"]`**: the SOPS data source of Article 6 turns the nested YAML keys into one name joined with a dot.

The same file also creates the Secret `ci-signing` that the runner template loads. Article 15 covers it.

```mermaid
flowchart LR
    sops["secrets/platform.enc.yaml<br/>github_app.private_key<br/>(encrypted in Git)"] --> tofu["OpenTofu<br/>deploy/tofu/arc.tf"]
    vars["variables.tf<br/>App ID, installation ID"] --> tofu
    tofu --> secret["Secret arc-github-app<br/>namespace arc-runners"]
    secret --> arc["ARC controller and listener"]
    arc -->|"installation token,<br/>valid 1 hour"| gh["GitHub"]
```

## Creating the GitHub App from scratch

This is a one-time step. If you build your own copy of the platform, you need your own App, because an App belongs to one GitHub account and is installed on that account's repositories.

### 1. Create the App

In GitHub, open your profile menu, then **Settings**, **Developer settings**, **GitHub Apps**, and **New GitHub App**. Fill in:

- **GitHub App name**: App names are unique across all of GitHub, so add something of your own. The project's App is `tracestock-arc-arashzj`.
- **Homepage URL**: required but unused; your repository's URL is fine.
- **Webhook**: untick **Active**. ARC's listener asks GitHub for jobs itself, so it needs no webhook, and the laptop could not receive one anyway.
- **Repository permissions**, exactly these three, as in ADR 0004:
  - **Actions: Read-only**, so ARC can see queued jobs.
  - **Administration: Read and write**, which is the permission that allows registering and removing self-hosted runners on a repository.
  - **Metadata: Read-only**. GitHub selects this one for every App.
- Leave every other permission at **No access**.
- **Where can this GitHub App be installed?**: **Only on this account**.

Click **Create GitHub App**.

### 2. Note the App ID

The App's settings page opens. Near the top, under **About**, it shows the **App ID**, a number. That is `github_app_id`. For the project it is `6115654`.

### 3. Generate the private key

Further down the same page, under **Private keys**, click **Generate a private key**. Your browser downloads the private key as a `.pem` file. GitHub keeps no copy you can download again; if you lose it, generate a new one and delete the old one.

Keep the file private until step 5.

### 4. Install the App on one repository

In the App's settings, open **Install App** in the left menu and click **Install** next to your account. Choose **Only select repositories** and pick the one repository. Confirm.

After the installation, the browser shows a URL like `https://github.com/settings/installations/190448104`. The number at the end is the **installation ID**, `github_app_installation_id`. You can find this page again later under your account's **Settings**, **Applications**, **Installed GitHub Apps**, then **Configure** next to the App.

### 5. Put the values into the project

The two numbers go into the `default` lines of the two variables in `deploy/tofu/variables.tf`. Also change `githubConfigUrl` in `runners.yaml` and the `repoURL` lines to your own repository.

The private key goes into the encrypted file. With the `$tb` arguments from Article 5's setup section:

```powershell
docker @tb $ToolboxImage sops edit secrets/platform.enc.yaml
```

Add a block with YAML's `|` for the multi-line key, and paste the content of the `.pem` file:

```yaml
github_app:
    private_key: |
        -----BEGIN RSA PRIVATE KEY-----
        # ... the content of the downloaded .pem file
        -----END RSA PRIVATE KEY-----
```

Save and close the editor. Then delete the downloaded `.pem` file, whose key now lives only in the encrypted file, and commit `secrets/platform.enc.yaml` and `variables.tf`.

One more thing from Article 6: `up.ps1` runs `tofu apply` only when it creates a cluster. On a cluster that already exists, apply the change yourself, or the old Secret stays:

```powershell
. deploy/k3d/common.ps1
Invoke-Tool tofu @('apply') -WorkDir 'deploy/tofu'
```

## What happens, step by step

From an empty cluster to a finished job:

1. OpenTofu decrypts `platform.enc.yaml`, creates `arc-runners` and the Secret `arc-github-app`, and installs Argo CD.
2. Argo CD reaches wave 3 and installs the controller chart into `arc-systems`.
3. In wave 4, Argo CD renders the scale set chart with `runners.yaml` and applies the result, including a custom resource of kind `AutoscalingRunnerSet` named `tracestock-k3d`.
4. The controller sees it, reads `arc-github-app`, gets an installation token from GitHub, and registers a runner scale set named `tracestock-k3d` for the repository.
5. The controller starts the listener pod in `arc-systems`. The listener opens its long-running request to GitHub.
6. Someone pushes a change under `src/` to `main`. A job with `runs-on: tracestock-k3d` is queued, and GitHub tells the listener.
7. The listener asks the controller for one runner. The controller creates an `EphemeralRunner` resource and, from it, a pod in `arc-runners`, built from the template in `runners.yaml` at that moment.
8. The runner application in the pod registers with GitHub using one-time configuration from the controller, takes the job and runs it. The Harbor login and signing key are already in its environment.
9. The job ends. The runner exits, the pod is deleted, and the scale set is back at 0.

## What went wrong while building this project

**Two clusters registered the same runner set, and a job ran on the wrong machine.** In December 2026 the project ran on a Windows desktop and a Kubuntu laptop, each with its own cluster and Harbor. Both installed the same `runners.yaml` with the same App. So both registered a scale set named `tracestock-k3d` for the same repository, and GitHub hands a queued job to whichever listener takes it. On 2026-12-09, release run 8 ran on the laptop and pushed `ingestion-api:sha-75ba3be-r8` to the laptop's Harbor, then committed that tag to Git. On 2026-12-10, the desktop deployed the same commit and tried to pull a tag that only the laptop's Harbor had. The pod stayed in `ImagePullBackOff`, and `up.ps1` failed after 300 seconds.

There are two fixes, and the project uses both. The rule in `docs/new-machine.md` is: run **one cluster at a time** across your machines, because every cluster registers the same runner set. The safety net is ADR 0010: `deploy/k3d/images.ps1`, which `up.ps1` runs once the platform is healthy, checks the local Harbor for every tag that Git deploys. A missing tag is rebuilt from its commit, pushed under the same tag, scanned and signed on this machine. On Windows, that took 80 seconds for `ingestion-api`. The cost is that the same tag can point to different digests on different machines.

**The runner template must be live before the job starts.** ARC builds each runner pod from the template **at the moment the job arrives**. Now imagine one commit that changes both `runners.yaml`, for example to load a new Secret as environment variables, and the workflow that needs those variables. The push starts the job at once, but Argo CD only checks Git every 30 seconds. If the job is faster, its pod is created from the **old** template and the new variables are missing. The commit that added the release pipeline, `6220c7b`, also added the `envFrom` lines to the template: exactly this situation. The fix is a habit: after any push that changes the runner template, run `pwsh deploy/k3d/sync.ps1` (Article 8), which makes Argo CD read the new commit now and waits until every application has applied it. If a job did start too early, run it again once `sync.ps1` reports the apps synced.

## Try it yourself

With the platform running, look at the three parts of ARC. On Linux, run these PowerShell lines inside `pwsh`. Each `Invoke-Tool` starts a toolbox container, so on a slow disk each command can take half a minute.

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('get', 'pods', '-n', 'arc-systems')
Invoke-Tool kubectl @('get', 'autoscalingrunnersets,ephemeralrunners,pods', '-n', 'arc-runners')
```

- In `arc-systems` you see the controller pod and one listener pod for `tracestock-k3d`.
- In `arc-runners` you see the `AutoscalingRunnerSet` named `tracestock-k3d`, with minimum 0 and maximum 2, and, while nothing is queued, no `EphemeralRunner` and no runner pod. The one pod you do see, `buildkitd-...`, is the rootless image builder from ADR 0011 (Article 15); it lives in the same namespace but is not a runner.

Check which keys the App's Secret holds, without printing the key itself:

```powershell
Invoke-Tool kubectl @('get', 'secret', 'arc-github-app', '-n', 'arc-runners',
  '-o', 'go-template={{range $k, $v := .data}}{{$k}}{{"\n"}}{{end}}')
```

It prints the three names `github_app_id`, `github_app_installation_id` and `github_app_private_key`.

Then run a job on the runners. This is the project's first smoke test, from its history, without the Docker check that no longer applies. Save it as `.github/workflows/arc-smoke.yml`, commit and push:

```yaml
name: ARC smoke test

on:
  workflow_dispatch:

jobs:
  smoke:
    runs-on: tracestock-k3d
    steps:
      - name: Runner
        run: |
          echo "Runner: $RUNNER_NAME on $(hostname)"
      - name: Harbor is reachable
        run: |
          ip=$(getent hosts harbor.localhost | cut -d' ' -f1)
          echo "harbor.localhost resolves to $ip"
          curl -sk -o /dev/null -w "Harbor /v2/: HTTP %{http_code}\n" \
            --resolve "harbor.localhost:9443:$ip" https://harbor.localhost:9443/v2/
```

Start it with `gh workflow run arc-smoke.yml`, and repeat the `arc-runners` command above while it runs: a runner pod appears and then disappears. The log shows the pod's name as the host name, and `HTTP 401` from Harbor, which asked for a login and so was reached. Article 9 explains the `--resolve` trick. When you are done, delete `.github/workflows/arc-smoke.yml` and push again, so the test does not stay in your repository.

## Summary

- A **runner** is the machine that runs a CI job. GitHub-hosted runners cannot reach a registry on your laptop's loopback, so the release job runs on **self-hosted runners inside the cluster**.
- Runners **call GitHub**; GitHub never calls the laptop.
- **Actions Runner Controller** has a controller, a **listener** per scale set, and **ephemeral runner pods** that exist for one job each, from 0 to 2 at a time.
- Argo CD installs ARC as two Applications. The scale set's Helm **release name, `tracestock-k3d`**, is the label workflows use in `runs-on`.
- The **runner pod template** in `runners.yaml` gives every job the Harbor login, the signing material and the BuildKit client certificate from Kubernetes Secrets, never from GitHub secrets.
- ARC authenticates with a **GitHub App** with three permissions on one repository. Its private key is encrypted in `platform.enc.yaml`, and OpenTofu writes it with the App ID and installation ID into the Secret `arc-github-app`.
- **Run one cluster at a time**: every cluster registers the same runner set. After changing the runner template, run **`sync.ps1`** before the job needs it.

## Next

The runners are waiting, but they have nothing to build yet. In the next article we write the first service that runs on the platform: a small .NET web API with health probes that Kubernetes can trust, packaged as an image without a Dockerfile, and running in a pod hardened so that it can do as little as possible. That service is what the release pipeline of Article 15 will build, sign and deploy on these runners.
