# 1. Run the local k3d cluster on Docker Desktop

- Status: Accepted
- Date: 2026-12-07
- Related: [ARCHITECTURE.md, section 12](../../ARCHITECTURE.md#12-local-environments)

## Context

TraceStock needs a local Kubernetes cluster to test its Helm charts and Argo CD setup before they reach k3s. The plan chose k3d because it runs k3s, the same distribution as the target, inside Docker containers. That leaves one question: which Docker daemon runs it on the Windows development machine.

The machine already has Docker Desktop installed, and other projects already use it. It also has WSL with Ubuntu, and CI runners will be Linux. Free disk space is limited, and the full stack needs about 10–15 GB of Docker disk.

## Options

### Option 1: Docker Desktop on Windows (inside the box)

Install `k3d` and `helm` with winget, and run k3d against the Docker Desktop daemon that is already there.

- Pros: no new daemon to install or maintain; the cluster was running within minutes; one place to see all containers.
- Cons: Docker Desktop costs RAM and disk; Windows paths and shells differ from the Linux CI runners; it needs a commercial license in larger companies.

### Option 2: Docker Engine inside WSL (outside the box)

Install Docker Engine, k3d, helm and kubectl inside WSL Ubuntu, and drive them through a `Taskfile.yml`.

- Pros: less overhead; the same shell, paths and tools as CI; no Docker Desktop license.
- Cons: about an hour more setup; two Docker daemons on one machine compete for ports and disk; every command must run inside WSL.

## Decision

Use Option 1. The deciding reason is speed to a working platform: Phase 1 is about the platform services, not the host setup, and Docker Desktop is already in use. The cluster config in `deploy/k3d/cluster.yaml` is plain k3d, so moving to Option 2 later means running the same file inside WSL.

The config makes three choices that come from this machine:

- Ingress uses host ports 9080 and 9443, because port 8080 is often taken by other local containers.
- The API server is pinned to `127.0.0.1:6550`. On this machine `host.docker.internal` resolved to an address that did not answer, which broke the kubeconfig.
- The k3s image is pinned to `rancher/k3s:v1.35.5-k3s1`, so a k3d upgrade does not silently change the Kubernetes version.

## Consequences

- Create the cluster with `k3d cluster create --config deploy/k3d/cluster.yaml` and delete it with `k3d cluster delete tracestock`.
- The local registry `registry.localhost:5000` holds images until Harbor runs in the cluster.
- Paths and scripts must work on both Windows and Linux, because CI runs on Linux.
- Revisit this decision if Docker Desktop's resource use slows the machine, or if differences between Windows and CI start to cost time.
