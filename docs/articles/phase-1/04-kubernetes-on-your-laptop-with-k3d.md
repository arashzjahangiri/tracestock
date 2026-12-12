# 4. A Real Kubernetes Cluster on Your Laptop with k3d

*Part 4 of the series "Building a Production-Grade Platform on Your Laptop". How to run a two-node Kubernetes cluster as Docker containers, configure it in one file, keep images on local disk, and make it survive a reboot.*

## Why a cluster on a laptop?

In Article 2, every command ran against a real Kubernetes cluster. That cluster lives on a laptop. Before we build it, it is worth asking why it should live there at all, since every cloud provider sells Kubernetes as a service.

A cloud cluster costs money every hour it runs, and it takes many minutes to create. A local cluster costs nothing, starts in seconds, and, most importantly, is **disposable**. When something is confusing or broken, you delete the whole cluster and build it again from Git. That freedom to break things is exactly what you want while learning, and it stays useful later for testing changes before they reach a shared environment.

The requirement is that the local cluster is a **real** Kubernetes, not an imitation. Everything we learn and build on it must work the same way on a server. That rules out shortcuts that only exist on a laptop.

## k3s and k3d

Two tools with similar names make this possible.

**k3s** is a complete, certified Kubernetes distribution packed into one small program. It was designed for small machines, so it uses little memory, and it includes the pieces a cluster needs out of the box: the container runtime (containerd), a network, DNS, and the Traefik ingress controller we met in the previous article.

**k3d** runs k3s **inside Docker containers**. Each Kubernetes node becomes one container. A "cluster" is therefore just a handful of containers on your laptop, connected by a Docker network. Creating one takes about a minute, and deleting one is instant.

The choice was recorded as the project's first architecture decision, ADR 0001. Docker Desktop was already installed on the laptop, so k3d needed nothing new. The alternative was to install Docker Engine inside WSL, the Linux layer of Windows: a little less overhead, but about an hour of extra setup and two Docker installations on one machine.

Here is what our cluster looks like from Docker's point of view. Every box is an ordinary container on one Docker network, `k3d-tracestock`, with its own address:

```mermaid
flowchart TB
    subgraph laptop["Laptop (Docker Desktop)"]
        subgraph net["Docker network k3d-tracestock (172.28.0.0/16)"]
            lb["k3d-tracestock-serverlb<br/>load balancer<br/>172.28.0.5"]
            server["k3d-tracestock-server-0<br/>control plane + workloads<br/>172.28.0.3"]
            agent["k3d-tracestock-agent-0<br/>worker node<br/>172.28.0.4"]
            caches["Four image caches<br/>docker.io, quay.io, ghcr.io, registry.k8s.io<br/>172.28.0.7 to .10"]
            lb --> server
            lb --> agent
            server -.->|"pull images"| caches
            agent -.->|"pull images"| caches
        end
        you["kubectl, curl, browser"] -->|"127.0.0.1:6550, 9080, 9443"| lb
    end
```

The **load balancer** is the cluster's only door to the laptop. It publishes three ports on the laptop and forwards them to the nodes: 6550 for the Kubernetes API, and 9080 and 9443 for web traffic. The **caches** sit next to the cluster and keep downloaded images on local disk; a later section explains why.

## The smallest possible cluster

If you install k3d (a single program, with install instructions for every operating system on k3d.io), a working cluster is one command away:

```bash
k3d cluster create demo
kubectl get nodes
k3d cluster delete demo
```

- `k3d cluster create demo` creates a cluster named `demo` with one node, and points `kubectl` at it.
- `kubectl get nodes` lists that one node, with status `Ready` after a few seconds.
- `k3d cluster delete demo` removes every container of the cluster.

That is enough to experiment. A platform needs more control, so the project describes its cluster in a configuration file instead of command-line flags. A file can be reviewed, versioned in Git and reused, while a long command line is easy to get wrong.

## The cluster configuration, line by line

The whole cluster is described in `deploy/k3d/cluster.yaml`. We go through it in parts, in the order of the file.

### Identity and size

```yaml
apiVersion: k3d.io/v1alpha5
kind: Simple
metadata:
  name: tracestock
servers: 1
agents: 1
image: rancher/k3s:v1.35.5-k3s1
```

- **`apiVersion`** and **`kind`** look like Kubernetes, but this file is read by k3d, not by Kubernetes. `Simple` is k3d's configuration format.
- **`metadata.name: tracestock`** names the cluster. Every container name starts with `k3d-tracestock-`.
- **`servers: 1`** creates one **server** node: a node that runs the control plane. It can also run ordinary pods.
- **`agents: 1`** adds one **agent**: a worker node without the control plane. With two nodes, we can see the scheduler spread pods across machines, as a real cluster would.
- **`image: rancher/k3s:v1.35.5-k3s1`** pins the exact Kubernetes version. Without it, k3d picks its own default, and two people could end up with different clusters from the same file. Pinning versions is a rule throughout this project.

### The API address

```yaml
kubeAPI:
  host: "127.0.0.1"
  hostIP: "127.0.0.1"
  hostPort: "6550"
```

The Kubernetes API is published on the laptop at `127.0.0.1:6550`. The address `127.0.0.1` is **loopback**: it only accepts connections from the laptop itself. Someone on the same Wi-Fi network cannot reach the API, even if they know the port. Every port in this project follows the same rule; Article 9 explains the full networking design.

### Web ports

```yaml
ports:
  - port: 127.0.0.1:9080:9080
    nodeFilters:
      - loadbalancer
  - port: 127.0.0.1:9443:9443
    nodeFilters:
      - loadbalancer
```

- **`port: 127.0.0.1:9080:9080`** reads as "laptop address : laptop port : port inside the cluster". Requests to `127.0.0.1:9080` on the laptop arrive at port 9080 inside the cluster, where Traefik listens.
- **`nodeFilters: [loadbalancer]`** attaches the port to the load balancer container, which then forwards the traffic to whichever node runs Traefik.

The standard web ports 80 and 443 are not used, because on many machines other software already occupies them. Traefik is configured to listen on 9080 and 9443 inside the cluster as well, so that one address works everywhere. That is done in the `files:` section below.

### Network details

```yaml
subnet: "172.28.0.0/16"
hostAliases:
  - ip: 127.0.0.1
    hostnames:
      - harbor.localhost
```

- **`subnet`** fixes the address range of the Docker network. A fixed range gives each container a predictable address, such as `172.28.0.3` for the server. Remember this; it caused one of the problems later in this article.
- **`hostAliases`** adds a line to each node's hosts file, so that the name `harbor.localhost` means the node itself. The nodes need this to download our own images from Harbor, the private registry of Article 12.

### Files placed inside the cluster

```yaml
files:
  - description: Traefik entrypoints on 9080/9443, the same ports the host uses
    destination: k3s-manifests-custom/traefik-ports.yaml
    nodeFilters:
      - server:*
    source: |
      apiVersion: helm.cattle.io/v1
      kind: HelmChartConfig
      metadata:
        name: traefik
        namespace: kube-system
      spec:
        valuesContent: |-
          ports:
            web:
              exposedPort: 9080
            websecure:
              exposedPort: 9443
```

k3s has a useful habit: any Kubernetes file placed in a special folder on the server is applied automatically when k3s starts. The `files:` section uses this to adjust the cluster before anything else runs.

- **`destination`** is the path inside that special folder.
- **`nodeFilters: [server:*]`** places the file on every server node.
- **`source`** is the file's content. This one tells k3s's built-in Traefik to listen on ports 9080 and 9443 instead of 80 and 443.

The real file has a second entry of the same shape, which adjusts the cluster's DNS so that pods can also reach `harbor.localhost`. Article 9 explains it together with the other networking tricks.

### Image registries and caches

```yaml
registries:
  create:
    name: registry.localhost
    host: "127.0.0.1"
    hostPort: "5000"
  use:
    - k3d-docker-io-cache:5000
    - k3d-quay-io-cache:5000
    - k3d-ghcr-io-cache:5000
    - k3d-registry-k8s-io-cache:5000
  config: |
    mirrors:
      docker.io:
        endpoint:
          - http://k3d-docker-io-cache:5000
      quay.io:
        endpoint:
          - http://k3d-quay-io-cache:5000
      ghcr.io:
        endpoint:
          - http://k3d-ghcr-io-cache:5000
      registry.k8s.io:
        endpoint:
          - http://k3d-registry-k8s-io-cache:5000
    configs:
      "harbor.localhost:9443":
        tls:
          insecure_skip_verify: true
```

This section decides where the nodes download images from. It is important enough to get its own section below, so here is only what each part says:

- **`create`** makes a small, empty registry next to the cluster, published at `127.0.0.1:5000`. It is handy for quick experiments.
- **`use`** connects four existing registries to the cluster's network. These are the **caches**, which the start script creates before the cluster.
- **`config`** is written into each node's containerd configuration. Under **`mirrors`**, every public registry gets a local mirror: when a node needs an image from `docker.io`, it asks `k3d-docker-io-cache:5000` instead.
- Under **`configs`**, the nodes are told not to verify the HTTPS certificate of our own Harbor. This is a deliberate, local-only compromise. Harbor's certificate comes from a certificate authority that runs **inside** the cluster (Article 10), and that authority does not exist yet when the nodes start, so the nodes cannot be given its certificate in advance. The image's integrity is still checked by its digest, and from Part 4 on, by its signature.

### Options for k3s itself

```yaml
options:
  k3s:
    extraArgs:
      - arg: --disable-network-policy
        nodeFilters:
          - server:*
      - arg: --tls-san=host.docker.internal
        nodeFilters:
          - server:*
  kubeconfig:
    updateDefaultKubeconfig: true
    switchCurrentContext: true
```

- **`--disable-network-policy`** turns off k3s's network firewall between pods. This is a fix for a real failure, described at the end of this article, and its cost is that NetworkPolicies are not enforced on the local cluster.
- **`--tls-san=host.docker.internal`** adds a second name to the API server's HTTPS certificate. Our command-line tools run in a container (Article 3), and from inside a container the laptop is reached by the name `host.docker.internal`. Without this line, the tools would reject the API server's certificate because the name does not match.
- **`kubeconfig`** settings make k3d write the cluster's connection details into your `kubectl` configuration and switch to it, so `kubectl` works right after creation.

## Pull-through caches: images from local disk

Every pod needs an image, and every image must be downloaded once per node. A full platform like ours pulls dozens of images, several gigabytes in total. Two problems follow. Recreating the cluster would download everything again, which is slow. And public registries limit how often anonymous users may download; Docker Hub in particular rejects too many pulls from one address.

A **pull-through cache** solves both. It is a small registry that sits between the nodes and the internet. The first time a node asks for an image, the cache downloads it, stores it on disk and passes it on. Every later request is served from disk.

```mermaid
flowchart LR
    node["Node (containerd)<br/>needs docker.io/library/redis"] -->|"mirror setting"| cache["k3d-docker-io-cache:5000"]
    cache -->|"already stored?"| disk[("Docker volume<br/>tracestock-docker-io-cache")]
    cache -->|"first time only"| hub["registry-1.docker.io<br/>(internet)"]
```

The caches are created by the start script, in the function `New-MissingCaches` in `deploy/k3d/common.ps1`:

```powershell
$Caches = @(
    @{ Name = 'docker-io-cache';       Url = 'https://registry-1.docker.io'; Port = 5101 }
    @{ Name = 'quay-io-cache';         Url = 'https://quay.io';              Port = 5102 }
    @{ Name = 'ghcr-io-cache';         Url = 'https://ghcr.io';              Port = 5103 }
    @{ Name = 'registry-k8s-io-cache'; Url = 'https://registry.k8s.io';      Port = 5104 }
)

function New-MissingCaches {
    foreach ($cache in $Caches) {
        if (Test-ContainerExists "k3d-$($cache.Name)") { continue }
        Write-Step "Creating cache $($cache.Name) for $($cache.Url)"
        Invoke-Tool k3d @('registry', 'create', $cache.Name,
            '--port', "127.0.0.1:$($cache.Port)",
            '--proxy-remote-url', $cache.Url,
            '--volume', "tracestock-$($cache.Name):/var/lib/registry") | Out-Null
    }
}
```

- **`$Caches`** lists the four public registries the platform uses, one cache each, with the upstream address and a laptop port for inspection.
- **`foreach ... if (Test-ContainerExists ...) { continue }`** skips caches that already exist, so running the script again is harmless.
- **`Write-Step`** prints a timestamped progress line.
- **`Invoke-Tool k3d @('registry', 'create', ...)`** runs `k3d registry create`. (`Invoke-Tool` runs the command inside the project's tool container; Article 3 explains it.)
- **`--port "127.0.0.1:5101"`** publishes the cache on loopback, so you can look inside it from the laptop.
- **`--proxy-remote-url`** is what turns an ordinary registry into a pull-through cache of that upstream.
- **`--volume tracestock-...:/var/lib/registry`** stores the images in a named **Docker volume**. This is the key design point: the volume lives outside the cluster. Deleting and recreating the cluster does not touch it.

How much is in them after a few days of work? `docker system df -v` shows the volumes:

```text
tracestock-docker-io-cache          1.854GB
tracestock-ghcr-io-cache            604.2MB
tracestock-quay-io-cache            472.5MB
tracestock-registry-k8s-io-cache    19.23MB
```

That is almost 3 GB that a recreate no longer downloads.

## The cluster as containers

With the cluster running, `docker ps` shows every part. Here is the real output, with the columns that matter:

```text
NAMES                       IMAGE                            PORTS
k3d-tracestock-serverlb     ghcr.io/k3d-io/k3d-proxy:5.9.0   127.0.0.1:9080->9080, 127.0.0.1:9443->9443, 127.0.0.1:6550->6443
k3d-tracestock-agent-0      rancher/k3s:v1.35.5-k3s1
k3d-tracestock-server-0     rancher/k3s:v1.35.5-k3s1
k3d-tracestock-tools        ghcr.io/k3d-io/k3d-tools:5.9.0
k3d-registry-k8s-io-cache   registry:2                       127.0.0.1:5104->5000
k3d-ghcr-io-cache           registry:2                       127.0.0.1:5103->5000
k3d-quay-io-cache           registry:2                       127.0.0.1:5102->5000
k3d-docker-io-cache         registry:2                       127.0.0.1:5101->5000
```

- The **load balancer** publishes all three ports, and only on `127.0.0.1`. Notice `6550->6443`: inside the cluster, the API server listens on its standard port 6443.
- The two **nodes** run the pinned k3s image and publish nothing. All traffic reaches them through the load balancer.
- **`k3d-tracestock-tools`** is a helper k3d uses for tasks such as importing images.
- The four **caches** run the standard `registry:2` image.

## One command to start, repair or rebuild

Nobody in this project types `k3d cluster create` by hand. A script, `deploy/k3d/up.ps1`, looks at the current state and does the least work needed. This is the desired-state idea of the previous article, applied to the cluster itself.

```mermaid
flowchart TB
    start["pwsh deploy/k3d/up.ps1"] --> exists{"Does the<br/>cluster exist?"}
    exists -->|"no"| create["Create it from cluster.yaml,<br/>then install the platform<br/>(about 5 to 7 minutes)"]
    exists -->|"yes"| healthy{"All nodes running<br/>and API ready?"}
    healthy -->|"yes"| check["Only check<br/>(seconds)"]
    healthy -->|"no"| restart["Stop, then start,<br/>server first<br/>(about a minute)"]
    create --> apps["Wait until every<br/>application is healthy"]
    check --> apps
    restart --> apps
```

The measured times from the project's notes are about 8 seconds when everything is healthy, about 55 seconds after a reboot, and 5 to 7 minutes for a complete rebuild. The rebuild is that fast mainly because of the caches. Here is a real run on a healthy cluster:

```text
[15:12:21] Cluster tracestock is running
[15:12:27] All 11 apps are Synced and Healthy
[15:12:30] All 12 apps are Synced and Healthy
[15:12:31] Done in 00:15
```

The three paths come from a few lines of the script. First, the script decides which situation it is in:

```powershell
$exists = @((Invoke-Tool k3d @('cluster', 'list', '-o', 'json') | ConvertFrom-Json).name) -contains $ClusterName
$nodes = "k3d-$ClusterName-server-0", "k3d-$ClusterName-agent-0", "k3d-$ClusterName-serverlb"

function Test-ApiReady {
    try { (Invoke-Tool kubectl @('get', '--raw', '/readyz', '--request-timeout=5s')) -eq 'ok' } catch { $false }
}
```

- **`k3d cluster list -o json`** returns the existing clusters as JSON. `ConvertFrom-Json` turns it into objects, `.name` collects their names, and `-contains` checks for ours.
- **`$nodes`** lists the three containers that must be running for the cluster to work.
- **`Test-ApiReady`** asks the API server directly whether it is ready. `/readyz` is a standard Kubernetes health endpoint that answers `ok`. The 5-second timeout matters: a broken server might never answer, and a check without a time limit would hang the script.

Then, for an existing cluster that is not healthy, the script restarts it:

```powershell
foreach ($attempt in 1, 2) {
    Write-Step "Restarting cluster $ClusterName, server first (attempt $attempt)"
    Invoke-Tool k3d @('cluster', 'stop', $ClusterName) | Out-Null
    try {
        Invoke-Tool k3d @('cluster', 'start', $ClusterName, '--timeout', '120s') | Out-Null
        break
    }
    catch {
        if ($attempt -eq 2) { throw }
    }
}
Disable-AutoRestart
```

- **`foreach ($attempt in 1, 2)`** allows exactly one retry. Right after Docker restarts, the first start can fail for reasons that are gone a moment later. A second failure is real, and `throw` stops the script with the error.
- **`k3d cluster stop`** followed by **`k3d cluster start`** brings the nodes up in the right order: server first, then agents, then the load balancer.
- **`--timeout 120s`** puts a limit on the wait. Without it, k3d waits forever.
- **`Disable-AutoRestart`** prevents a problem described in the next section.

Each of these details exists because something went wrong without it.

## What went wrong while building this project

**The cluster did not come back after a reboot.** After restarting the laptop, the server container had exited, and `k3d cluster start` failed:

```text
docker failed to start container for node 'k3d-tracestock-server-0': Address already in use
```

The server always gets the fixed address `172.28.0.3`, thanks to the fixed subnet. After the reboot, Docker restarted the cluster's containers by itself, in random order. The agent started first and took `172.28.0.3`, so the server could not start. The fix has two parts. `Disable-AutoRestart` turns off Docker's automatic restart for all the cluster's containers (`docker update --restart=no`), and `up.ps1` then starts them itself with `k3d cluster start`, which always starts the server first. You can confirm the setting on any node:

```bash
docker inspect k3d-tracestock-server-0 -f '{{.HostConfig.RestartPolicy.Name}}'
```

The output is `no`.

**k3s shut itself down after a Docker restart.** The server's log ended with:

```text
Shutdown request received: "failed to start networking: unable to initialize network policy controller:
error getting node subnet: failed to get list of addrs: results may be incomplete or inconsistent"
```

k3s includes a component that enforces NetworkPolicies, the firewall rules between pods. Just after Docker restarted, the container's network was still settling. That component read the network at the wrong moment, got an incomplete answer, and stopped k3s entirely. The fix is the `--disable-network-policy` argument in the configuration. The cost is real, and it is written down next to the setting: NetworkPolicies are not enforced on this local cluster. Nothing in the project relies on them yet.

**A wait that never ended.** `k3d cluster start` waits until the server is ready, and by default it waits without limit. When the server was broken, the script simply hung for ten minutes, with no error. Every k3d call now passes `--timeout`, and every other wait in the scripts has a limit too.

The lesson from all three is the same one a backend developer applies to services: **every wait needs a time limit, and every failure must stop the process with a clear message**. A script that hangs silently is worse than one that fails loudly.

## Try it yourself

On Linux, check one kernel setting first. Every k3s node watches many files for changes, through a kernel feature called inotify, and each watcher counts against a per-user limit. On the project's Kubuntu machine, the default of 128 inotify instances was not enough for a cluster. Raise the limits once, and they stay raised after a reboot:

```sh
printf 'fs.inotify.max_user_instances=512\nfs.inotify.max_user_watches=524288\n' | sudo tee /etc/sysctl.d/99-k3d.conf
sudo sysctl --system
```

The commands below use `k3d` and `kubectl`, and Articles 6 to 8 add `tofu` and `helm`. You do not need to install any of them: the toolbox from Article 3 has them all. Its image is built the first time a project script loads `common.ps1`, and `docker images tracestock-toolbox` shows its tag. Open a shell inside it, in an empty folder of your own. On Linux:

```bash
mkdir -p ~/.kube
docker run --rm -it --network host -u "$(id -u):$(id -g)" \
    --group-add "$(stat -c %g /var/run/docker.sock)" \
    -v /var/run/docker.sock:/var/run/docker.sock \
    -v "$PWD:/work" -w /work -v "$HOME/.kube:/tb/.kube" \
    tracestock-toolbox:<tag> bash
```

These are the Linux options of `Invoke-Tool` from Article 3, with your current folder at `/work` instead of the repository. `mkdir -p ~/.kube` comes first because Docker creates a missing folder as root, and k3d could then not write your kubeconfig into it.

On Windows, in PowerShell, leave out the Linux-only options:

```powershell
docker run --rm -it -v /var/run/docker.sock:/var/run/docker.sock `
    -v "${PWD}:/work" -w /work -v "$HOME/.kube:/tb/.kube" `
    tracestock-toolbox:<tag> bash
```

Without `--network host`, the address `127.0.0.1` inside the container is the container itself, not the laptop. So on Windows, after creating the cluster below, point the kubeconfig at the laptop the way `common.ps1` does:

```bash
sed -i 's#https://127.0.0.1:6551#https://host.docker.internal:6551#' ~/.kube/config
```

This small configuration gives you a two-node cluster with loopback-only ports and a pinned version. Save it as `my-cluster.yaml`:

```yaml
apiVersion: k3d.io/v1alpha5
kind: Simple
metadata:
  name: lab
servers: 1
agents: 1
image: rancher/k3s:v1.35.5-k3s1
kubeAPI:
  hostIP: "127.0.0.1"
  hostPort: "6551"
ports:
  - port: 127.0.0.1:8080:80
    nodeFilters:
      - loadbalancer
options:
  k3s:
    extraArgs:
      - arg: --tls-san=host.docker.internal
        nodeFilters:
          - server:*
```

Then create it and look at it, in the toolbox shell:

```bash
k3d cluster create --config my-cluster.yaml --timeout 180s
kubectl get nodes
```

In a second terminal on the laptop (the toolbox has no `docker` command), see what the cluster is made of:

```bash
docker ps --filter name=k3d-lab
```

Keep the cluster if you continue with Articles 6 and 8; they use it. When you are done, remove it in the toolbox shell:

```bash
k3d cluster delete lab
```

- `hostPort: "6551"` keeps the lab away from the project's own cluster, which already uses 6550. Two clusters cannot share a port.
- The `ports` entry maps laptop port 8080 to port 80 inside the cluster, where k3s's Traefik listens by default. An Ingress like the one in Article 2 then answers on `http://<name>.localhost:8080`.
- `--tls-san=host.docker.internal` adds that name to the API server's certificate, so the Windows address above passes the TLS check. The project's `cluster.yaml` has the same line.
- `--timeout 180s` follows the lesson above. On the project's machine with a slow disk, creating the lab took about 75 seconds.
- `docker ps --filter name=k3d-lab` shows that your cluster is just containers.
- If `k3d cluster list` still shows `lab` after the delete, run the delete again. On a slow disk, a node can stop too late for the first attempt, and the second one removes what is left.

## Summary

- **k3s** is a small, complete Kubernetes. **k3d** runs it as Docker containers, one per node, plus a load balancer.
- A local cluster is free, fast and **disposable**: rebuild it from Git whenever it is confusing.
- The cluster is described in **one file**, `cluster.yaml`, with a pinned version, loopback-only ports, and settings that k3s applies at start.
- **Pull-through caches** in Docker volumes keep almost 3 GB of images on local disk, so a rebuild does not download them again and public rate limits do not bite.
- One script, **`up.ps1`**, checks, repairs or rebuilds the cluster, doing the least work needed.
- Three real failures taught one rule: **every wait has a time limit, and every failure stops with a clear message**.

## Next

We now have an empty cluster. Soon we install the first software into it with OpenTofu, but that software needs secrets first: a key that lets Argo CD read the repository, and later a certificate authority and signing keys. In the next article we create those secrets and keep them in Git, encrypted with SOPS and age, so that every machine and every rebuild gets the same ones.
