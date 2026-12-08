# 3. Run Harbor in the cluster at harbor.localhost:9443

- Status: Accepted; routing superseded by [ADR 0006](0006-loopback-ports-and-in-cluster-routing.md)
- Date: 2026-12-07
- Related: [ADR 0001](0001-k3d-on-docker-desktop.md), [ADR 0002](0002-argo-cd-installs-the-platform.md)

## Context

TraceStock needs a private registry that scans images and stores signatures and SBOMs. Three clients must reach it under one name: the developer's machine (`docker push`), the k3s nodes (containerd pulls), and the ARC runner inside the cluster. The name also appears in the registry's token realm, so every client must resolve it to a working address.

`harbor.localhost:9443` works on the host, because Traefik is published on port 9443. Inside a node, `localhost` is the node itself, and port 9443 does not exist there.

## Options

### Option 1: Harbor in the cluster (inside the box)

Harbor is installed by Argo CD like every other platform part, behind Traefik with a certificate from `tracestock-ca`.

- Pros: matches the plan; UI, Trivy scans and a policy that blocks unsigned images; Harbor is CNCF graduated and widely used.
- Cons: about 2 GB of RAM and 8 pods; the chart generates random secrets when values are empty, which Argo CD re-renders on every sync.

### Option 2: Zot (outside the box)

Zot is a single-binary OCI registry with Cosign, SBOM and Trivy support.

- Pros: about 100 MB of RAM and one pod; fully OCI-native.
- Cons: the same naming problem remains; less known than Harbor; no signature-enforcement policy; changes the plan.

## Decision

Use Option 1. RAM is not a constraint on the development machine, and Harbor shows better in a portfolio.

The name works everywhere because of three settings in `deploy/k3d/cluster.yaml`:

- The cluster network has a fixed subnet, `172.28.0.0/16`, so its gateway is always `172.28.0.1`. From a node, the gateway reaches the host's published ports, including 9443.
- A k3d host alias maps `harbor.localhost` to `172.28.0.1`, on every node and in CoreDNS.
- The containerd registry config skips TLS verification for `harbor.localhost:9443`, because the CA is created inside the cluster after the nodes start.

Every Harbor secret is fixed, so renders are stable: OpenTofu creates `harbor-secrets` from `random_password`, and cert-manager issues `harbor-tls` and the token-signing key `harbor-token`.

## Consequences

- The cluster must be recreated once to apply the new k3d config; `tofu apply` and Argo CD then rebuild everything.
- `docker push` from the Windows host needs two one-time admin steps. Docker Desktop resolves names through Windows, which does not map `*.localhost`, so the hosts file needs `127.0.0.1 harbor.localhost`. The registry token call verifies TLS even for loopback registries, so the root CA must be in the Windows Trusted Root store, and Docker Desktop must be restarted to load it. A `certs.d` folder does not work for Docker Desktop on Windows.
- `insecure_skip_verify` is for the local cluster only. A real k3s cluster gets a trusted certificate.
- The admin password is `tofu output -raw harbor_admin_password`.
