# 2. Kubernetes from Zero: Pods, Deployments, Services and Ingress

*Part 2 of the series "Building a Production-Grade Platform on Your Laptop". How Kubernetes keeps your containers running, explained with the real manifests and the real output of a working cluster.*

## From one container to many

In the previous article we built an image and ran it with `docker run`. That is enough for one container on one computer. A real system needs more than that, and the extra needs appear quickly.

The container might crash at three in the morning, and somebody has to start it again. A new version has to replace the old one without the service going offline. Other services need a stable address to reach it, even though the container's own address changes every time it restarts. And when there are several machines, somebody has to decide which machine runs which container.

You could write scripts for all of this. **Kubernetes** is the standard system that does it for you. It runs on a group of machines, called a **cluster**, and it starts, watches, replaces and connects containers across them.

## The one idea behind Kubernetes: desired state

Everything in Kubernetes follows from one idea, so it is worth understanding before any detail.

You do not give Kubernetes commands such as "start a container". Instead, you give it a **description of what you want**: "one copy of the ingestion API, using this image, reachable on this name". This description is called the **desired state**, and you write it as a small YAML document.

Kubernetes stores your description. Then many small programs, called **controllers**, run in a loop, forever:

1. Look at what you asked for (the desired state).
2. Look at what is actually running (the actual state).
3. If they differ, take one step to make them equal.

```mermaid
flowchart LR
    you["You: describe what you want<br/>(YAML)"] --> api["Kubernetes stores<br/>the desired state"]
    api --> loop{"A controller compares<br/>desired and actual"}
    loop -->|"equal"| wait["Do nothing,<br/>check again soon"]
    loop -->|"different"| act["Take one step:<br/>start, stop or replace"]
    act --> loop
    wait --> loop
```

This loop is why Kubernetes heals itself. If a container dies, the actual state no longer matches the desired state, and a controller starts a new one. You never wrote "restart it if it crashes". You only said "I want one", and the loop does the rest. Later in this article we delete a running container on purpose and watch this happen.

## What a cluster is made of

A cluster has two kinds of parts. The **control plane** is the brain: it stores the desired state and runs the controllers. The **nodes** are the machines that actually run your containers.

```mermaid
flowchart TB
    kubectl["You, with kubectl"] --> apiserver
    subgraph cp["Control plane"]
        apiserver["API server<br/>(the only front door)"]
        store[("Storage<br/>(etcd, or SQLite in k3s)")]
        sched["Scheduler<br/>(picks a node for each pod)"]
        ctrl["Controllers<br/>(the loops)"]
        apiserver <--> store
        sched <--> apiserver
        ctrl <--> apiserver
    end
    subgraph n1["Node"]
        kubelet1["kubelet"] --> rt1["Container runtime<br/>(containerd)"]
        rt1 --> pods1["Pods"]
    end
    subgraph n2["Node"]
        kubelet2["kubelet"] --> rt2["Container runtime<br/>(containerd)"]
        rt2 --> pods2["Pods"]
    end
    apiserver <--> kubelet1
    apiserver <--> kubelet2
```

Here is what each part does:

- The **API server** is the only way in. Every tool, every controller and every node talks to the cluster through it. When you run a `kubectl` command, it sends an HTTPS request to the API server.
- The **storage** keeps all objects. Large clusters use a database called etcd. The small distribution we use, k3s, uses SQLite by default when there is only one control-plane node.
- The **scheduler** watches for new containers that have no machine yet, and chooses a node for each one, based on free CPU and memory.
- The **controllers** run the loops described above.
- On every node, the **kubelet** is an agent that receives "run these containers here" from the API server and asks the **container runtime** (containerd) to do it. It also reports back whether they are healthy.

Our laptop cluster has two nodes. The command to list them is `kubectl get nodes`, and this is its real output, shortened to the useful columns:

```text
NAME                      STATUS   ROLES           VERSION        CONTAINER-RUNTIME
k3d-tracestock-agent-0    Ready    <none>          v1.35.5+k3s1   containerd://2.2.3-k3s1
k3d-tracestock-server-0   Ready    control-plane   v1.35.5+k3s1   containerd://2.2.3-k3s1
```

- `k3d-tracestock-server-0` runs the control plane, and it can also run ordinary containers.
- `k3d-tracestock-agent-0` is a worker node.
- `STATUS Ready` means the kubelet on that node is reporting in and can accept work.

Each of these "machines" is in fact a Docker container on the laptop. The next article explains how that works.

## Kubernetes objects and their YAML

Everything you create in Kubernetes is an **object**: a Pod, a Deployment, a Service and so on. Every object is described in YAML with the same four top-level fields:

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: ingestion-api
spec:
  replicas: 1
```

- **`apiVersion`** says which version of the Kubernetes API defines this kind of object. Core objects use `v1`, Deployments use `apps/v1`, and Ingress uses `networking.k8s.io/v1`.
- **`kind`** says what type of object this is.
- **`metadata`** holds the object's identity: its `name`, its `namespace`, and its `labels`.
- **`spec`** is the desired state: what you want this object to be.

When the object exists, Kubernetes adds a fifth field, **`status`**, which describes the actual state. You never write `status` yourself. Comparing `spec` and `status` is exactly what the controllers do.

Two more ideas appear on every page of this series.

**Namespaces** are folders for objects. Our service lives in the namespace `tracestock`, the monitoring tools in `observability`, the registry in `harbor`. Two objects may have the same name if they are in different namespaces. Most `kubectl` commands take `-n <namespace>` to choose one.

**Labels** are small key-value tags on objects, such as `app.kubernetes.io/name: ingestion-api`. They do not do anything by themselves. Their power comes from **selectors**: one object finds other objects by their labels, not by their names. A Deployment finds its pods this way, and a Service finds the pods it sends traffic to this way. Keep this in mind, because it is how all the pieces below are glued together.

## Pods: the smallest unit

Kubernetes does not run containers directly. It runs **pods**. A pod is a wrapper around one container (sometimes a few tightly coupled ones) that share a network address and storage.

For a beginner, the simplest picture is: **one pod is one running copy of your service**. Each pod gets its own IP address inside the cluster, such as `10.42.0.92`.

Pods are **temporary by design**. When a pod dies, it is not repaired; it is replaced by a new pod with a new name and a new IP address. So you almost never create pods yourself. You create a Deployment, and the Deployment creates the pods.

## Deployments: keeping the right pods running

A **Deployment** describes a service that should always be running: which image, how many copies, and how each copy is configured. Here is the real Deployment of the TraceStock ingestion API, exactly as it is sent to the cluster. It is generated from a Helm chart, which Article 7 explains; for now, read it as plain YAML.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: ingestion-api
  labels:
    app.kubernetes.io/name: ingestion-api
    app.kubernetes.io/part-of: tracestock
    app.kubernetes.io/version: "sha-19a47b2-r9"
spec:
  replicas: 1
  selector:
    matchLabels:
      app.kubernetes.io/name: ingestion-api
  template:
    metadata:
      labels:
        app.kubernetes.io/name: ingestion-api
        app.kubernetes.io/part-of: tracestock
        app.kubernetes.io/version: "sha-19a47b2-r9"
    spec:
      containers:
        - name: api
          image: "harbor.localhost:9443/tracestock/ingestion-api:sha-19a47b2-r9"
          ports:
            - name: http
              containerPort: 8080
          env:
            - name: Build__Version
              value: "sha-19a47b2-r9"
          readinessProbe:
            httpGet:
              path: /health
              port: http
          livenessProbe:
            httpGet:
              path: /alive
              port: http
          resources:
            requests:
              cpu: 50m
              memory: 96Mi
            limits:
              memory: 256Mi
```

We have removed a few lines about security and telemetry to keep the example readable; they come back in Articles 11 and 14. Let us go through the rest from top to bottom.

- **`metadata.name: ingestion-api`** is the Deployment's name. Pods created by it are named after it, with random suffixes.
- **`metadata.labels`** tag the Deployment itself. The `version` label records which build is running, so you can see it at a glance.
- **`spec.replicas: 1`** is the number of copies you want. Change it to 3, and the controller starts two more pods.
- **`spec.selector.matchLabels`** tells the Deployment which pods belong to it: every pod with the label `app.kubernetes.io/name: ingestion-api`. Notice that the selector uses only the name label, not the version label. The version changes with every release, but the selector of a Deployment may never change, so it must use a label that stays the same forever.
- **`spec.template`** is the blueprint for each pod. Everything under it describes one pod.
- **`template.metadata.labels`** are the labels each new pod gets. They must include the labels from the selector, or the Deployment would create pods it cannot recognise as its own.
- **`containers`** lists the containers in the pod. Here there is one, named `api`.
- **`image`** is the image to run, with the unique tag from the previous article. Changing this one line is how a new version is released.
- **`ports`** documents that the container listens on port 8080 and gives that port the name `http`. Other objects can then refer to the port by name instead of by number.
- **`env`** sets environment variables, just as `-e` did with `docker run`.
- **`readinessProbe`** and **`livenessProbe`** are health checks. They are important enough to get their own section below.
- **`resources.requests`** tells the scheduler how much the pod needs: 50 millicores of CPU (one twentieth of a core) and 96 MiB of memory. The scheduler only places the pod on a node that has this much free.
- **`resources.limits.memory: 256Mi`** is a hard ceiling. If the container uses more memory than this, the kernel stops it, and Kubernetes starts it again. There is deliberately no CPU limit, because a CPU limit slows a service down even when the machine has idle CPU to spare.

You send this file to the cluster with one command:

```bash
kubectl apply -f deployment.yaml
```

`kubectl apply` means "make the cluster's desired state match this file". If the object does not exist, it is created. If it exists, it is updated. Running it twice with the same file changes nothing. In this series you will rarely run it by hand, because Argo CD (Article 8) applies everything from Git for you.

## ReplicaSets and rolling updates

Between the Deployment and its pods there is one more object, the **ReplicaSet**. A ReplicaSet has a single job: keep exactly N pods of one pod template running. The Deployment creates **one ReplicaSet per version** of the template.

When you change the image, the Deployment creates a new ReplicaSet for the new version, and then shifts pods over step by step: it starts a new pod, waits until it is ready, and only then stops an old pod. This is a **rolling update**. With one replica, Kubernetes' defaults mean it starts the new pod first and removes the old pod only when the new one is ready, so the service never has zero pods.

```mermaid
flowchart TB
    dep["Deployment: ingestion-api<br/>(image: sha-19a47b2-r9)"]
    dep --> rsNew["ReplicaSet 7499cdd99b<br/>sha-19a47b2-r9<br/>desired 1"]
    dep --> rsOld["ReplicaSet fc59cb95d<br/>sha-75ba3be-r8<br/>desired 0"]
    rsNew --> pod["Pod ingestion-api-7499cdd99b-wdshz<br/>10.42.0.92, Running"]
```

You can see the history on our cluster. This is the real output of `kubectl get replicasets -n tracestock`, shortened:

```text
NAME                       DESIRED   CURRENT   READY   AGE     IMAGES
ingestion-api-7499cdd99b   1         1         1       61m     ...ingestion-api:sha-19a47b2-r9
ingestion-api-fc59cb95d    0         0         0       27h     ...ingestion-api:sha-75ba3be-r8
ingestion-api-7f4fbc484    0         0         0       2d2h    ...ingestion-api:sha-fe938e6-r5
ingestion-api-58448dddf8   0         0         0       2d2h    ...ingestion-api:sha-c2a72a5-r4
ingestion-api-68b97bffbb   0         0         0       2d2h    ...ingestion-api:sha-436a163-r3
```

Every release of the last three days left one ReplicaSet behind. Only the newest has `DESIRED 1`; the others are kept at zero. They are not waste: they are the **rollback history**. If a release is bad, one command scales the previous ReplicaSet back up:

```bash
kubectl rollout undo deployment/ingestion-api -n tracestock
```

Kubernetes keeps the last ten by default. In this project we do not use `rollout undo`, because Git is the source of truth: a rollback is a Git revert, and Argo CD applies it. But the mechanism underneath is the same.

## Health checks: readiness and liveness probes

Kubernetes can only heal what it can see. A process that is running but stuck, or still starting, looks fine from the outside. **Probes** let Kubernetes ask the application itself.

- The **readiness probe** asks: "Can you take traffic right now?" Kubernetes calls `GET /health` on port `http` every ten seconds. While the answer is not a success, the pod gets **no traffic**, but it is not restarted. This covers a service that is still starting, or that has temporarily lost its database.
- The **liveness probe** asks: "Are you still alive?" Kubernetes calls `GET /alive`. If it fails three times in a row, Kubernetes **restarts the container**. This covers a process that has hung and will never recover by itself.

The two endpoints are different on purpose. `/health` checks the service's dependencies, while `/alive` only checks that the process answers. If the database goes down, readiness fails and traffic stops, which is right. Liveness keeps passing, so Kubernetes does not restart a healthy process in a loop because of somebody else's outage.

## Watching Kubernetes heal itself

Now we can test the desired-state loop. We delete the running pod and see what happens:

```bash
kubectl delete pod ingestion-api-7499cdd99b-wdshz -n tracestock
kubectl get pods -n tracestock
```

Three seconds later, the second command shows:

```text
NAME                             READY   STATUS    RESTARTS   AGE
ingestion-api-7499cdd99b-9wvqf   1/1     Running   0          3s
```

The old pod is gone, and a new one with a different name is already running. We did nothing to start it. The ReplicaSet saw "desired 1, actual 0" and created one. The cluster's event log tells the story, in order:

```text
SuccessfulCreate   replicaset/ingestion-api-7499cdd99b   Created pod: ingestion-api-7499cdd99b-9wvqf
Killing            pod/ingestion-api-7499cdd99b-wdshz    Stopping container api
Pulled             pod/ingestion-api-7499cdd99b-9wvqf    Container image "...:sha-19a47b2-r9" already present on machine
Started            pod/ingestion-api-7499cdd99b-9wvqf    Container started
Unhealthy          pod/ingestion-api-7499cdd99b-9wvqf    Readiness probe failed: Get "http://10.42.0.93:8080/health":
                                                         dial tcp 10.42.0.93:8080: connect: connection refused
```

The last line looks alarming, but it is the readiness probe doing its job. The container had started, but the .NET application inside had not yet opened port 8080. The probe failed, so Kubernetes kept the pod out of traffic. A moment later the next probe succeeded, and the pod became ready. Nobody ever received an error from the half-started pod.

Notice also that the new pod has a new IP address: `10.42.0.93` instead of `10.42.0.92`. That raises an obvious question: how does anything find a service whose address keeps changing?

## Services: a stable address for changing pods

A **Service** gives a group of pods one stable name and one stable IP address. Here is ours:

```yaml
apiVersion: v1
kind: Service
metadata:
  name: ingestion-api
spec:
  selector:
    app.kubernetes.io/name: ingestion-api
  ports:
    - name: http
      port: 80
      targetPort: http
```

- **`kind: Service`** with `apiVersion: v1`, because Services are part of the core API.
- **`metadata.name: ingestion-api`** becomes a DNS name inside the cluster. Any pod in the same namespace can call `http://ingestion-api`, and pods in other namespaces can call `http://ingestion-api.tracestock`.
- **`spec.selector`** is the label selector again. The Service sends traffic to every **ready** pod that carries this label. It does not know or care about pod names.
- **`port: 80`** is the port the Service listens on.
- **`targetPort: http`** is where the traffic goes inside the pod: the port named `http` in the Deployment, which is 8080. Using the name means the two files stay correct even if the number changes.

Kubernetes keeps an up-to-date list of the pod addresses behind each Service, in objects called **EndpointSlices**. Before we deleted the pod, the list was:

```text
NAME                  ADDRESSTYPE   PORTS   ENDPOINTS
ingestion-api-bmfbs   IPv4          8080    10.42.0.92
```

After the new pod became ready, the same EndpointSlice said:

```text
NAME                  ADDRESSTYPE   PORTS   ENDPOINTS
ingestion-api-bmfbs   IPv4          8080    10.42.0.93
```

The Service's own address, `10.43.105.43`, never changed. Callers use the name, the name points to the stable address, and Kubernetes quietly moves the traffic to whichever pods are ready. This is also how our service finds the telemetry collector: its configuration simply says `http://otel-collector.observability:4318`, the collector's Service name and namespace.

## Ingress: letting traffic in from outside

A Service of this kind (called **ClusterIP**, the default) is only reachable from inside the cluster. To reach the service from a browser, we need an **Ingress**: a set of rules for HTTP traffic coming from outside.

An Ingress is only rules. The program that follows the rules is an **ingress controller**, a web server that runs in the cluster. k3s ships with one called **Traefik**. Here is our Ingress:

```yaml
apiVersion: networking.k8s.io/v1
kind: Ingress
metadata:
  name: ingestion-api
spec:
  ingressClassName: traefik
  rules:
    - host: ingestion.localhost
      http:
        paths:
          - path: /
            pathType: Prefix
            backend:
              service:
                name: ingestion-api
                port:
                  name: http
```

- **`ingressClassName: traefik`** says which ingress controller should follow these rules. A cluster can have more than one.
- **`host: ingestion.localhost`** matches requests by the host name in the URL. One ingress controller can serve many services, each on its own host name. Names ending in `.localhost` point to your own computer in modern browsers and operating systems, so no DNS setup is needed.
- **`path: /`** with **`pathType: Prefix`** matches every path that starts with `/`, which is every path.
- **`backend.service`** sends matching requests to the Service `ingestion-api`, on its port named `http`.

Here is the whole journey of one request, from the laptop to the code:

```mermaid
flowchart LR
    curl["curl on the laptop<br/>http://ingestion.localhost:9080/hello"] --> traefik["Traefik<br/>(ingress controller)"]
    traefik -->|"host = ingestion.localhost"| svc["Service ingestion-api<br/>10.43.105.43:80"]
    svc -->|"a ready pod"| pod["Pod<br/>10.42.0.93:8080"]
```

And here is the real call and the real answer:

```bash
curl http://ingestion.localhost:9080/hello
```

```text
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8
Server: Kestrel

{"message":"Hello from TraceStock ingestion","version":"sha-19a47b2-r9","traceId":"c2ea337fde9f1ecfb030d6d1fcaabaa1"}
```

The `version` field confirms which build answered. The `traceId` lets us find this exact request in the tracing tool of Article 11. Port 9080 is how the laptop reaches Traefik inside the cluster; Article 4 shows how that port is wired, and Article 10 adds HTTPS on port 9443.

## The pieces together

It helps to see all four objects at once, and how they find each other. Solid arrows mean "creates", and dashed arrows mean "finds by label" or "routes to".

```mermaid
flowchart TB
    ing["Ingress<br/>host: ingestion.localhost"] -.->|"routes to"| svc["Service<br/>ingestion-api"]
    dep["Deployment<br/>ingestion-api"] -->|"creates"| rs["ReplicaSet<br/>(one per version)"]
    rs -->|"creates"| p1["Pod"]
    svc -.->|"selects by label<br/>app.kubernetes.io/name"| p1
```

Nothing in this picture refers to a pod by name or by IP address. The Deployment and the Service both find pods by label, and the Ingress finds the Service by name. That is why any pod can die and be replaced without anything else noticing.

## Two things to watch for

**The readiness failure we saw above** is worth repeating as a lesson, because it scares many beginners. A single `Readiness probe failed ... connection refused` right after a pod starts is normal: the application has not opened its port yet. It only matters when it keeps failing. The command `kubectl describe pod <name> -n <namespace>` shows these events at the bottom of its output, and it is the first command to run whenever a pod will not become ready.

**Selector labels must never change.** The labels on our pods include the version, which changes with every release. It is tempting to put all labels into the Deployment's selector, but Kubernetes does not allow a Deployment's selector to change after creation. With the version in the selector, the second release would be rejected as a change to an immutable field. That is why the project's chart defines the selector labels separately, with a comment that says they are "stable for the life of the Deployment, so only the name". The version stays an ordinary label next to it.

## Try it yourself

If you have any Kubernetes cluster (the next article shows how to create one in a minute), these commands explore everything from this article. Replace the namespace and names with your own.

```bash
kubectl get nodes
kubectl get deployments,replicasets,pods,services,ingress -n tracestock
kubectl describe pod <pod-name> -n tracestock
kubectl logs deployment/ingestion-api -n tracestock
kubectl get events -n tracestock --sort-by=.lastTimestamp
kubectl delete pod <pod-name> -n tracestock
kubectl get endpointslices -n tracestock
```

- `get nodes` lists the machines and whether they are ready.
- `get deployments,replicasets,...` lists several kinds of objects at once.
- `describe pod` shows everything about one pod, with its recent events at the end.
- `logs` prints the output of the application, here of one pod of the Deployment.
- `get events` shows what the cluster has been doing, in time order.
- `delete pod` lets you watch self-healing yourself.
- `get endpointslices` shows which pod addresses a Service currently sends traffic to.

## Summary

- Kubernetes works from a **desired state** that you describe in YAML. Controllers compare it with the actual state in a loop and fix any difference.
- A cluster has a **control plane** (API server, storage, scheduler, controllers) and **nodes** (kubelet and container runtime).
- A **pod** is one running copy of your service. Pods are temporary and are replaced, never repaired.
- A **Deployment** keeps the right number of pods running and releases new versions with **rolling updates** through **ReplicaSets**.
- **Readiness** probes control traffic; **liveness** probes control restarts.
- A **Service** gives changing pods one stable name and address, and finds them by **label**.
- An **Ingress** routes outside HTTP traffic to Services, and an **ingress controller** such as Traefik carries it out.

## Next

Everything in this article ran on a real cluster on a laptop, and Article 4 builds that cluster. Building it takes tools: k3d, kubectl, Helm, OpenTofu and a few more. In the next article we put every one of them into a single Docker image with pinned versions, so that a new machine needs only Docker, PowerShell and git, and every machine runs exactly the same tools.
