# 6. Loopback-only ports, with Traefik on 9080/9443 inside the cluster

- Status: Accepted
- Date: 2026-12-08
- Supersedes: the gateway routing in [ADR 0003](0003-harbor-in-cluster.md)

## Context

ADR 0003 made `harbor.localhost:9443` work inside the cluster by pointing it at the Docker network gateway, `172.28.0.1`, where the host's published ports were reachable. That needed the ports published on `0.0.0.0`, which also exposed Argo CD, Grafana and Harbor to the local network. Docker Desktop cannot publish on the gateway address only, and the same setup must also work on plain Linux (a Kubuntu laptop, later a one.com server).

## Options

### Option 1: a host firewall rule (inside the box)

Keep `0.0.0.0` and block inbound 9080/9443 with Windows Firewall; publish on loopback plus gateway on Linux.

- Pros: no cluster change.
- Cons: a manual admin step per Windows machine; different setups per OS; LAN blocking cannot be tested locally.

### Option 2: Traefik on 9080/9443 inside the cluster (outside the box)

A k3s `HelmChartConfig` sets Traefik's Service ports to 9080/9443. k3s's service load balancer then serves those ports on every node, so the host publishes only `127.0.0.1:9080/9443`, and the same name and port work everywhere.

- Pros: nothing on the LAN; one setup for Windows and Linux; no gateway trick; matches how a server would expose only a reverse proxy.
- Cons: two small manifests in `deploy/k3d/cluster.yaml`; a pod-side DNS rewrite.

## Decision

Use Option 2. `harbor.localhost:9443` resolves as follows:

| Where | Resolves to | Through |
|---|---|---|
| Developer machine | `127.0.0.1` | hosts file; Docker publishes `127.0.0.1:9443` |
| k3s nodes (containerd pulls) | `127.0.0.1` | k3d `hostAliases`; the node's service load balancer serves 9443 |
| Pods (CI runners) | Traefik Service ClusterIP | CoreDNS rewrite in `coredns-custom` |

An attempt to point nodes at the server's IP failed: the server's address depends on which containers join the network first.

## Consequences

- The API (6550), ingress (9080/9443) and the local registry (5000) listen on loopback only.
- `curl` maps every `*.localhost` name to `127.0.0.1` without DNS; in pods, pass it the DNS answer: `curl --resolve "harbor.localhost:9443:$(getent hosts harbor.localhost | cut -d' ' -f1)" ...`.
