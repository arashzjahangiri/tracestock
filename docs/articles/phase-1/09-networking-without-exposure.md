# 9. Networking Without Exposure: Loopback, Ingress and DNS Tricks

*Part 9 of the series "Building a Production-Grade Platform on Your Laptop". How every web interface of the platform stays invisible to the Wi-Fi, and how one name, `harbor.localhost:9443`, still means the same thing on the laptop, on the cluster's nodes and inside pods.*

## One name, three places

Part 2 ended with a cluster that builds itself from Git. It runs Argo CD, Grafana and, from Article 12 on, a private image registry called Harbor. Each of them has a web interface, and each is reached by a name: `argocd.localhost`, `grafana.localhost`, `harbor.localhost`.

For most interfaces, only you need the name, from a browser. Harbor is different. Three very different clients must reach it:

- **You, on the laptop.** You open its web page, and `docker push` uploads images to it.
- **The cluster's nodes.** When Kubernetes starts a pod, the node's container runtime (containerd, from Article 4) downloads the image from Harbor.
- **Pods.** The build pipeline of Part 4 runs inside the cluster, in a pod, and it pushes images to Harbor and asks Harbor about them.

All three must use the **same** name and port, because the registry's address is part of the image's name: `harbor.localhost:9443/tracestock/ingestion-api:sha-...` is written into Git, into the Helm values of Article 7 and, in Part 4, into the image's signature. Harbor also puts its own address (its `externalURL`) into the login answers it sends. You cannot give the laptop one name and the pods another.

The second constraint is security: none of these interfaces may be reachable from anyone else on your network. The design that meets both is recorded in ADR 0006, and it was the hardest networking problem of the first phase.

## Words first: interfaces, binding and loopback

A computer usually has several **network interfaces**: the Wi-Fi card, perhaps a cable, and a virtual one called **loopback**. Each interface has an address. Loopback always has the address `127.0.0.1`, and it is special: traffic sent to it never leaves the machine. Only programs on the same computer can use it.

A server program that waits for connections must choose which addresses it listens on. This choice is called **binding**:

- A program bound to **`0.0.0.0`** listens on **every** interface. It accepts connections from the laptop itself, and also from any other device that can reach the laptop's Wi-Fi address, such as a phone in the same café.
- A program bound to **`127.0.0.1`** listens on loopback only. It accepts connections from the laptop and from nowhere else.

When Docker **publishes** a container's port on the laptop (the `-p` option, or the `ports` section of the k3d configuration), it binds a listener on the laptop for you. If you give no address, Docker binds to `0.0.0.0`. That default is the first problem of this article.

## The first version: published on every interface

Before ADR 0006, the web ports in `deploy/k3d/cluster.yaml` looked like this. The snippet is from the project's git history:

```yaml
ports:
  - port: 9080:80
    nodeFilters:
      - loadbalancer
  - port: 9443:443
    nodeFilters:
      - loadbalancer
```

`9080:80` means "laptop port 9080 to port 80 in the cluster", with no address, so Docker bound it to `0.0.0.0`. The small local registry was published the same way, with `host: "0.0.0.0"`. The result: anyone on the same network could have reached the login pages of Argo CD, Grafana and Harbor. Windows Firewall might have blocked them, but we could not prove it, because you cannot easily test "blocked from the network" from the machine itself.

Login pages are exactly what you do not want on a shared network: anyone who finds one can try passwords at leisure.

## The rule: everything on loopback

Here is the current version of the same section, from `deploy/k3d/cluster.yaml`:

```yaml
kubeAPI:
  host: "127.0.0.1"
  hostIP: "127.0.0.1"
  hostPort: "6550"
# Traefik listens on 9080/9443 inside the cluster too (files: below), so one name and port work
# everywhere, and the host publishes them on loopback only, never on the LAN (ADR 0006).
ports:
  - port: 127.0.0.1:9080:9080
    nodeFilters:
      - loadbalancer
  - port: 127.0.0.1:9443:9443
    nodeFilters:
      - loadbalancer
# ...
registries:
  create:
    name: registry.localhost
    host: "127.0.0.1"
    hostPort: "5000"
```

- **`kubeAPI.hostIP: "127.0.0.1"`** publishes the Kubernetes API on loopback, port 6550. Article 4 introduced this line.
- **`port: 127.0.0.1:9080:9080`** now has three parts: laptop address, laptop port, port inside the cluster. The address is loopback. The inside port is no longer 80 but 9080; the reason is the heart of this article and comes in the next sections.
- **`127.0.0.1:9443:9443`** does the same for HTTPS traffic.
- **`nodeFilters: [loadbalancer]`** attaches both ports to k3d's load balancer container, which forwards them to the nodes.
- **`registries.create.host: "127.0.0.1"`** moves the small local registry from `0.0.0.0` to loopback too.

The four pull-through caches of Article 4 were already published on `127.0.0.1:5101` to `5104`. So the rule is now complete: **every port the platform opens on the laptop listens on `127.0.0.1` only**. Ports 9080 and 9443 are the only doors for web traffic, and both are locked to the laptop itself. Port 9080 carries plain HTTP and port 9443 carries HTTPS; Article 10 explains the HTTPS side.

After the change, the project's learning notes recorded the bindings of the load balancer:

```text
6443/tcp -> 127.0.0.1:6550, 9080/tcp -> 127.0.0.1:9080, 9443/tcp -> 127.0.0.1:9443
```

Every line ends on `127.0.0.1`. Nothing is left on `0.0.0.0`.

## Names ending in `.localhost`

The interfaces are reached by names like `grafana.localhost`, not by `127.0.0.1`. Why does that work without any DNS server?

The name `localhost` and every name ending in `.localhost` are reserved by an internet standard for the local machine. Browsers and `curl` follow that rule on their own: they map any `*.localhost` name to `127.0.0.1` without asking DNS at all. So `http://argocd.localhost:9080` reaches loopback port 9080 with no setup, and the name still travels in the request's `Host` header.

That header is what makes many names on one port possible. As Article 2 showed, **Traefik**, the ingress controller that k3s installs, reads the `Host` header and picks the matching Ingress rule. The project uses four names on the same two ports: `argocd.localhost`, `grafana.localhost`, `harbor.localhost` and `ingestion.localhost`, each set in its chart's values.

Not every program follows the `.localhost` rule, though. The Docker daemon resolves names through the operating system, and the operating system often does not map `*.localhost`. On Windows, Docker Desktop resolves through Windows, which does not. That is why a machine that runs `docker push harbor.localhost:9443/...` needs one line in its hosts file:

```text
127.0.0.1 harbor.localhost
```

On Windows it is added once by hand (see `docs/new-machine.md`). On Linux, `deploy/k3d/trust.ps1`, which `up.ps1` runs, adds it with your permission.

So on the laptop, `harbor.localhost:9443` means `127.0.0.1:9443`, the loopback door to the load balancer. That is the first of the three places. The other two are harder.

## Why the nodes and pods are the hard part

A k3d node is a container. Inside a container, `127.0.0.1` is the **container itself**, not the laptop. The same is true inside a pod: loopback is the pod's own little network, shared only by its containers.

So when a node asks for `harbor.localhost:9443` and gets `127.0.0.1`, it knocks on its own door, port 9443. In the first version of the cluster, nothing listened there. Traefik listened on ports 80 and 443 inside the cluster; port 9443 only existed on the laptop.

The first solution (ADR 0003, later replaced) pointed `harbor.localhost` at the **gateway** of the cluster's Docker network, `172.28.0.1`. From a container, the gateway address leads back to the host, where the published ports lived. It worked, but only because the ports were published on `0.0.0.0`, the very thing we wanted to remove. A port bound to `127.0.0.1` cannot be reached through the gateway.

## Two attempts that failed

**Bind to loopback plus the gateway.** The obvious idea was to publish the ports twice: once on `127.0.0.1` for the laptop, and once on `172.28.0.1` for the cluster. On Linux that is possible. Docker Desktop on Windows refused. A test on a spare port gave:

```text
listen tcp4 172.28.0.1:19999: can't bind on the specified endpoint
```

On Docker Desktop, the Docker networks live inside a small virtual machine, so the gateway is not an address the Windows side can listen on. And even a working version would have meant one setup per operating system.

**Point the nodes at the server.** The second idea was to point `harbor.localhost` at the server node's address, since the server can reach the cluster's services. ADR 0006 records why it failed: the server's address depends on which containers join the Docker network first. Article 4 showed the same effect from another side, when the agent took the server's address after a reboot. A name that points at an address that can move is not a fix.

## The fix: the same ports inside the cluster

ADR 0006 weighed two options. The first kept `0.0.0.0` plus a firewall rule on each Windows machine: a manual step per machine, different setups per operating system, and a protection that cannot be tested locally. The second makes Traefik listen on **9080 and 9443 inside the cluster too**, exactly the ports the laptop uses. The project chose the second.

The change is one small file that k3d places on the server node. Article 4 explained the `files:` mechanism: k3s applies any manifest it finds in a special folder when it starts.

```yaml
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

- **`kind: HelmChartConfig`** is a k3s object for changing the settings of a chart that k3s installs itself. k3s installs Traefik from a Helm chart (Article 7), and this object adds our values on top of k3s's own.
- **`name: traefik`** and **`namespace: kube-system`** must match the chart k3s installs, or the settings go nowhere.
- **`valuesContent`** holds Helm values, as a block of text.
- **`ports.web`** is Traefik's HTTP entrypoint, and **`ports.websecure`** its HTTPS entrypoint. An **entrypoint** is Traefik's word for a port it listens on.
- **`exposedPort: 9080`** and **`exposedPort: 9443`** set the ports of Traefik's **Service**, the stable address from Article 2. Traefik's Service is of type **LoadBalancer**, a type meant to be reachable from outside the cluster.

That last detail does the real work. k3s includes a small **service load balancer**: for each LoadBalancer Service, it opens the Service's ports on **every node**. With the ports changed, every node now answers on 9080 and 9443 itself. Three consequences follow, one per place:

- **The k3d load balancer** forwards laptop port 9443 to node port 9443, so the `ports` entry reads `127.0.0.1:9443:9443`, the same number on both sides.
- **On a node**, `127.0.0.1:9443` is now a real door to Traefik.
- **In a pod**, Traefik's Service answers on port 9443 at its cluster address.

## Nodes: `hostAliases`

The nodes resolve names through their own hosts file. k3d writes a line into it:

```yaml
# k3s's service load balancer serves Traefik's 9080/9443 on every node, so on a node
# harbor.localhost is simply 127.0.0.1. Pods get the Traefik Service instead, through the
# CoreDNS rewrite below, which runs before these host entries (ADR 0006).
subnet: "172.28.0.0/16"
hostAliases:
  - ip: 127.0.0.1
    hostnames:
      - harbor.localhost
```

- **`hostAliases`** adds `127.0.0.1 harbor.localhost` to the hosts file of every node. Before ADR 0006, the address here was `172.28.0.1`, the gateway.
- **`ip: 127.0.0.1`** works now only because of the Traefik change above: the node's own port 9443 leads to Traefik.

There is one more node-side setting, in the `registries` section that Article 4 introduced:

```yaml
    configs:
      "harbor.localhost:9443":
        tls:
          insecure_skip_verify: true
```

This is containerd's registry configuration on each node, keyed by the **exact name and port** `harbor.localhost:9443`, the same string the image names use. Its certificate setting is a local-only compromise that Article 4 explained and Article 10 returns to. What matters here is that the name and port are identical in the containerd configuration, the hosts file and the image names.

## Pods: a CoreDNS rewrite

Pods do not read the node's hosts file. They ask the cluster's DNS server, **CoreDNS**, which k3s installs. And here is a trap: k3d also copies its `hostAliases` into CoreDNS, so that pods can use the same names. Without anything else, a pod asking for `harbor.localhost` would get `127.0.0.1`, which inside a pod is the pod itself.

So pods get a different answer, from a second file in `cluster.yaml`:

```yaml
  - description: In pods, harbor.localhost resolves to the Traefik Service
    destination: k3s-manifests-custom/coredns-harbor.yaml
    nodeFilters:
      - server:*
    source: |
      apiVersion: v1
      kind: ConfigMap
      metadata:
        name: coredns-custom
        namespace: kube-system
      data:
        harbor.override: |
          rewrite stop {
            name exact harbor.localhost traefik.kube-system.svc.cluster.local
            answer auto
          }
```

- **`kind: ConfigMap`** is a Kubernetes object that holds configuration text. k3s's CoreDNS loads extra rules from a ConfigMap named **`coredns-custom`** in **`kube-system`**, so we never edit its main configuration.
- **`harbor.override`** is the key. Keys ending in `.override` are added inside CoreDNS's main block, so the rule applies to every query from every pod.
- **`rewrite`** is a CoreDNS plugin that changes a question before it is answered. CoreDNS runs its rewrite rules before it looks at the host entries, which is why this rule wins over the `127.0.0.1` alias.
- **`stop`** means: when this rule matches, apply no further rewrite rules.
- **`name exact harbor.localhost traefik.kube-system.svc.cluster.local`** replaces a question for exactly `harbor.localhost` with a question for `traefik.kube-system.svc.cluster.local`. That long name is the standard DNS name of a Service: service `traefik`, namespace `kube-system`, then the cluster's domain. CoreDNS answers it with the Service's cluster address.
- **`answer auto`** rewrites the answer back, so it carries the name the pod asked for. Without it, the pod would ask about `harbor.localhost` and receive an answer about a different name, which many programs reject.

So a pod that asks for `harbor.localhost` gets the address of Traefik's Service, and because Traefik's Service listens on 9443, `harbor.localhost:9443` works there too. The BuildKit image builder of Part 4, which runs in a pod and pushes to `harbor.localhost:9443`, relies on exactly this.

## What happens, step by step

```mermaid
flowchart LR
    laptop["Laptop<br/>browser, docker push"] -->|"hosts file / .localhost rule<br/>127.0.0.1:9443"| lb["k3d load balancer"]
    lb -->|"port 9443"| svclb["Node port 9443<br/>(service load balancer)"]
    node["Node: containerd pull<br/>hostAliases: 127.0.0.1"] -->|"own port 9443"| svclb
    svclb --> traefik["Traefik"]
    pod["Pod: CI runner<br/>CoreDNS rewrite"] -->|"Service address:9443"| traefik
    traefik -->|"Host: harbor.localhost"| harbor["Harbor"]
```

Here is the full journey of one image, from push to pull:

1. The release pipeline's image builder, running in a pod, pushes `harbor.localhost:9443/tracestock/ingestion-api:sha-...`. The pod asks CoreDNS for `harbor.localhost`.
2. CoreDNS's rewrite turns the question into `traefik.kube-system.svc.cluster.local` and answers with Traefik's Service address, labelled as `harbor.localhost`.
3. The push connects to that address on port 9443. Traefik reads the host name `harbor.localhost` and forwards the request to Harbor.
4. Git receives the new tag, and Argo CD (Article 8) asks Kubernetes to run the new image. Kubernetes picks a node.
5. containerd on that node looks up `harbor.localhost` in the node's hosts file and finds `127.0.0.1`, the alias k3d wrote.
6. It connects to the node's own port 9443. The service load balancer passes the connection to Traefik, which forwards it to Harbor.
7. containerd finds its settings for `harbor.localhost:9443` in its registry configuration, downloads the image and starts the pod.
8. Later, you open `https://harbor.localhost:9443` in the browser. The browser maps the name to `127.0.0.1`, and Docker's loopback listener hands the connection to the k3d load balancer, which sends it to port 9443 on a node: the same Traefik, the same Harbor.

Three different lookups, one name, one port, and no listener on the Wi-Fi.

## The `curl` trap: a pod that calls itself

The design has one catch, and it bit the project twice.

Remember that `curl` maps every `*.localhost` name to `127.0.0.1` **on its own, without asking DNS**. On the laptop that is a convenience. In a pod, it is a trap: `curl https://harbor.localhost:9443/...` never sees the CoreDNS rewrite. It connects to `127.0.0.1:9443` inside the pod, finds nothing, and fails, while every other tool in the same pod asks DNS and reaches Harbor fine.

The first time was a smoke test for the in-cluster runners, on the day they were added: its step "Harbor is reachable" ran `curl` against `harbor.localhost:9443/v2/` and reported Harbor as unreachable, though Harbor was working.

The second time was a day later, in the release pipeline. Before signing an image, the pipeline waits until Harbor has finished scanning it (Article 12 explains why). The wait polled Harbor with `curl`, called the pod itself, and never saw the scan finish. The fix, in the commit "Reach Harbor from the scan wait in the runner pod", is now in `.github/actions/sign-image/action.yml`, a step that `.github/workflows/release.yml` uses:

```bash
url="https://$HARBOR_REGISTRY/api/v2.0/projects/$PROJECT/repositories/$REPOSITORY/artifacts/${REF#*@}?with_scan_overview=true"
# curl maps every *.localhost name to 127.0.0.1 itself; in a pod that is the pod, so pin
# the address the cluster DNS gives (the rewrite to Traefik, ADR 0006).
host="${HARBOR_REGISTRY%%:*}"; port="${HARBOR_REGISTRY##*:}"
ip=$(getent hosts "$host" | awk '{print $1; exit}')
[[ -n "$ip" ]] || { echo "Cannot resolve $host"; exit 1; }
for i in $(seq 1 90); do
  if json=$(curl -fsS --cacert "$SSL_CERT_FILE" --resolve "$host:$port:$ip" "$url"); then
    status=$(jq -r '[.scan_overview[]?.scan_status][0] // "Pending"' <<< "$json")
  else
    status=Unreachable
  fi
  # ...
```

- **`HARBOR_REGISTRY`** comes from the runner pod's Secret and holds `harbor.localhost:9443`.
- **`${HARBOR_REGISTRY%%:*}`** is a shell operation that cuts everything from the first colon, leaving `harbor.localhost`. **`${HARBOR_REGISTRY##*:}`** keeps only what follows the last colon, `9443`.
- **`getent hosts "$host"`** asks the system's normal name lookup, which in a pod means CoreDNS. It prints the address and the name. **`awk '{print $1; exit}'`** keeps the first address. Unlike `curl`, `getent` has no special rule for `.localhost`, so it gets the rewritten answer: Traefik's Service address.
- **`[[ -n "$ip" ]] || { ...; exit 1; }`** stops with a clear message if the name cannot be resolved at all, instead of polling a blank address for 15 minutes.
- **`--resolve "$host:$port:$ip"`** is the actual fix. It tells `curl`: for this name and port, connect to this address. The URL still says `harbor.localhost`, so the `Host` header and the certificate check (Article 10) still use the right name; only the address changes.
- **`status=Unreachable`** is part of the same commit. Before it, a failed call left the status empty, which hid the real problem. Now a failure is reported in plain words.

The laptop scripts `deploy/k3d/images.ps1` and `deploy/k3d/demo.ps1` use the same flag with `127.0.0.1`, so the address is always explicit.

## What went wrong while building this project

**The interfaces were reachable from the Wi-Fi.** Docker published 9080 and 9443 on `0.0.0.0` because the configuration gave no address, so the login pages were open to the local network. The fix is the `127.0.0.1:` prefix on every port. The lesson: **always write the bind address**; the default is "everywhere".

**Docker Desktop refused to bind the gateway address.** Publishing on loopback plus the network gateway, to keep the cluster's route to Harbor, failed with `listen tcp4 172.28.0.1:19999: can't bind on the specified endpoint`. The fix was to stop needing the gateway at all: Traefik uses the same ports inside the cluster as on the laptop, so nodes use their own `127.0.0.1` and pods use Traefik's Service.

**`harbor.localhost:9443` had to mean the same thing in three places.** The laptop resolves it through its hosts file or the `.localhost` rule, the nodes through `hostAliases`, and pods through the CoreDNS rewrite, and all three end at Traefik on port 9443. The project's notes add a lesson: a registry's name is written into image names and signatures, so choose one that works everywhere, early.

**`curl` in a pod called the pod itself, twice.** The fix is to ask DNS with `getent` and pass the answer with `--resolve`, as shown above.

## Try it yourself

With the project's cluster running (`pwsh deploy/k3d/up.ps1`), check each part of the design. These commands only read.

First, the bindings on the laptop:

```bash
docker port k3d-tracestock-serverlb
```

Every line should end with `127.0.0.1:...`. On Linux, `ss -ltn` lists every listening socket; the platform's ports appear with `127.0.0.1:` in front, never `0.0.0.0:` or `*:`.

Next, Traefik's ports and the DNS rule inside the cluster:

```bash
kubectl -n kube-system get service traefik
kubectl -n kube-system get configmap coredns-custom -o yaml
```

The Service shows ports `9080` and `9443`, and the ConfigMap shows the `rewrite` rule.

The node's hosts file:

```bash
docker exec k3d-tracestock-server-0 cat /etc/hosts
```

Look for `127.0.0.1 harbor.localhost`.

Now the pod's view. This starts a throwaway pod, asks DNS for the name, and deletes the pod:

```bash
kubectl run dns-test --rm -it --restart=Never --image=busybox:1.37 -- nslookup harbor.localhost
```

The address in the answer is Traefik's Service address, the same one `kubectl -n kube-system get service traefik` printed as its cluster IP. Finally, see the `curl` trap and its fix. Replace `10.43.x.y` with that address:

```bash
kubectl run curl-test --rm -it --restart=Never --image=curlimages/curl:8.17.0 -- \
  curl -sk -o /dev/null -w "%{http_code}\n" https://harbor.localhost:9443/v2/
kubectl run curl-test --rm -it --restart=Never --image=curlimages/curl:8.17.0 -- \
  curl -sk -o /dev/null -w "%{http_code}\n" --resolve harbor.localhost:9443:10.43.x.y https://harbor.localhost:9443/v2/
```

- The first call prints `000` and `curl` exits with code 7, "could not connect": it called the pod itself, where nothing listens on port 9443.
- The second prints `401`: Harbor answered and asks for a login, which means it is reachable.
- `-k` skips the certificate check to keep this test about networking only; Article 10 makes the certificate trusted.

## Summary

- Bound to **`0.0.0.0`**, a program listens on every interface, Wi-Fi included; bound to **`127.0.0.1`** (loopback), only on the same machine. Docker's default is `0.0.0.0`, so **always write the address**.
- Every port of the platform (API 6550, web 9080 and 9443, registry 5000, caches 5101 to 5104) is published on **loopback only** (ADR 0006).
- Names ending in **`.localhost`** mean the local machine. Browsers and `curl` map them to `127.0.0.1` themselves; the Docker daemon needs a hosts-file line for `harbor.localhost`.
- Traefik listens on **9080 and 9443 inside the cluster too**, set by a k3s `HelmChartConfig`. k3s's service load balancer then opens those ports on every node, so one name and port work everywhere.
- **Laptop**: hosts file or `.localhost` rule, then Docker's loopback port. **Nodes**: k3d `hostAliases` to their own `127.0.0.1`. **Pods**: a CoreDNS `rewrite` to Traefik's Service.
- In pods, **`curl` bypasses DNS** for `*.localhost` and calls itself. Ask DNS with `getent` and pass the answer with `--resolve`.

## Next

Every name now leads to the right program, and nothing is exposed. But the address bar still matters: port 9443 speaks HTTPS, and a browser only trusts a certificate signed by an authority it knows. No public authority will sign a certificate for `grafana.localhost`. The next article runs our own certificate authority, lets cert-manager issue and renew certificates for every name in this article, and makes the laptop, the browsers and Docker trust them, on Windows and on Linux.
