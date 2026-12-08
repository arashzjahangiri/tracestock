# 4. In-cluster GitHub Actions runners with Docker-in-Docker

- Status: Accepted; Docker-in-Docker removed by [ADR 0009](0009-base-image-and-vulnerability-loop.md)
- Date: 2026-12-08
- Related: [ADR 0003](0003-harbor-in-cluster.md)

## Context

GitHub-hosted runners cannot reach Harbor on the development machine, because nothing on the local network accepts inbound traffic. Jobs that push images to Harbor, and later the eval suite against local LLMs, must run inside the cluster. Actions Runner Controller (ARC) runs runner pods there and registers them with GitHub.

ARC needs two choices: how it authenticates to GitHub, and how a runner builds container images.

## Options

### Authentication

- **GitHub App (chosen):** short-lived installation tokens scoped to the `tracestock` repo; the private key is the only long-lived secret.
- **Fine-grained personal token:** one step to create, but tied to a person and long-lived.

### Image builds

#### Option 1: Docker-in-Docker (inside the box)

Each runner pod gets a `docker:dind` sidecar, so workflows use `docker build` and `docker push` as on GitHub-hosted runners.

- Pros: simplest; supported directly by ARC (`containerMode: dind`); workflows match GitHub's examples.
- Cons: the sidecar runs privileged, so a compromised job can reach the node.

#### Option 2: rootless BuildKit (outside the box)

A separate BuildKit service builds images; runner pods are unprivileged and use `docker buildx` with a remote builder.

- Pros: no privileged pods; shared build cache; the modern pattern.
- Cons: more setup; workflows differ from the common examples.

## Decision

Use a GitHub App and Docker-in-Docker for Phase 1. The goal of Phase 1 is a working pipeline end to end, and only this repo's own workflows run on these runners. Move to rootless BuildKit in a later phase, before the runners take jobs from forks or other repos.

## Consequences

- The App `tracestock-arc-arashzj` has Actions (read), Administration (read/write) and Metadata (read) on `tracestock` only.
- OpenTofu creates the `arc-github-app` Secret from `~/.tracestock/github-app/tracestock-arc.pem`.
- Workflows use `runs-on: tracestock-k3d`. Runner pods scale from 0 to 2 and exist only while a job runs.
- Runner pods are privileged until the BuildKit move.
