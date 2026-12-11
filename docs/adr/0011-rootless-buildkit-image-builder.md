# 11. Rootless BuildKit builds images for non-.NET services

- Status: Accepted
- Date: 2026-12-11
- Related: [ADR 0008](0008-ci-cd-pipeline.md), [ADR 0009](0009-base-image-and-vulnerability-loop.md)

## Context

.NET services build their images with the SDK (`dotnet publish /t:PublishContainer`): no Dockerfile and no Docker. Python services (`python/forecast` and others, Phase 2) and the TypeScript planner UI (Phase 4) need a Dockerfile build. The build must run in the cluster, the only place that reaches Harbor, and without privileges: ADR 0009 removed the privileged Docker-in-Docker sidecar from the runners.

BuildKit's official rootless Kubernetes example runs the daemon as UID 1000, not privileged, but with `seccomp: Unconfined`, `AppArmor: Unconfined` and `--oci-worker-no-process-sandbox`, because it creates its own user namespaces. Clients connect over mutual TLS.

## Options

### Option 1: a rootless BuildKit service (inside the box)

One `buildkitd` Deployment in `arc-runners`; CI jobs send the context and Dockerfile with `buildctl` over mTLS; BuildKit builds and pushes to Harbor.

- Pros: standard Dockerfiles; multi-stage builds keep build tools out of the final image; a build cache between jobs; any language; the relaxed security settings apply to one pod, not to every runner.
- Cons: `RUN` steps execute in a pod with seccomp and AppArmor off; mTLS certificates to manage; one more long-running service (about 100–300 MB).

### Option 2: no image builder, layer images like the .NET SDK (outside the box)

The runner prepares the app (a Python virtual environment, the UI's static files) and `crane` appends it as a layer to a pinned base image.

- Pros: no relaxed security anywhere; no extra service; fast.
- Cons: not a standard approach; the virtual environment must match the base image's Python and C library exactly, and native packages break subtly; no build cache; a small build tool of our own to maintain.

Also rejected: Buildah in the runner pods (the same relaxed settings, but on every runner pod) and Kaniko (archived in 2025).

## Decision

Option 1.

- **Daemon**: `moby/buildkit:v0.35.2-rootless`, Argo CD app `buildkit` (wave 4), manifests in `deploy/gitops/platform/buildkit`. No service-account token; 2 GiB memory limit; a 10 GiB cache volume that is cleared on restart.
- **mTLS with a dedicated CA**: cert-manager creates `buildkit-ca`, used only for the daemon certificate (`buildkitd-tls`, server auth) and the runners' client certificate (`buildkit-client-tls`, client auth). A certificate from the main `tracestock-ca` cannot connect. mTLS is the only access control, because NetworkPolicies are off locally (ADR 0001).
- **Registries**: base images from Docker Hub come through the local pull-through cache; Harbor is trusted through the root CA, mounted from `ci-signing` as that one key only (the signing key is not mounted).
- **Client side**: the runner pods mount `buildkit-client-tls` at `/etc/buildkit-client`. `buildctl` fetches Harbor's login token itself, so the job must trust the root CA too.
- **Shared steps** (composite actions, used by every release): `.github/actions/trust-ca`, `.github/actions/build-image` (BuildKit) and `.github/actions/sign-image` (scan wait, cosign sign and verify). `buildctl` is pinned by SHA-256, because the BuildKit release publishes no checksum file.
- **Check**: `.github/workflows/image-builder-check.yml` builds, scans and signs `deploy/buildkit/check` by hand after BuildKit or action changes.

## Consequences

- A malicious `RUN` step (for example a compromised Python package installed in a Dockerfile) runs in the `buildkitd` pod with seccomp and AppArmor off. It cannot read the signing key, the Harbor robot password (those stay in the runner pod) or other pods' Secrets, but it has more kernel attack surface than a normal pod.
- Upgrading BuildKit means changing the image tag, the `buildkit-version` and `buildkit-sha256` defaults together.
- `python:3.13-slim`, used by the check image, scanned with 254 findings (61 High, no Critical) on 2026-12-11. The base for real Python services is chosen in task 8.
