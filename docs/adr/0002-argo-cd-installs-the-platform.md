# 2. OpenTofu installs only Argo CD; Argo CD installs the platform

- Status: Accepted
- Date: 2026-12-07
- Related: [ARCHITECTURE.md, section 11](../../ARCHITECTURE.md#11-build-and-deployment), [ADR 0001](0001-k3d-on-docker-desktop.md)

## Context

The cluster needs platform parts before any TraceStock service can run: cert-manager, Harbor, the observability stack, and later Keycloak, OpenBao, KEDA, CloudNativePG and Linkerd. The plan said OpenTofu installs these parts, and Argo CD manages only the TraceStock services.

That split means the platform is described in two places. OpenTofu state holds the platform, and Git holds the apps. Argo CD cannot see changes made to the platform outside Git, and OpenTofu only sees drift when someone runs `tofu plan`.

## Options

### Option 1: OpenTofu installs the platform (inside the box)

OpenTofu, with the Kubernetes and Helm providers, installs Argo CD and every platform part. Argo CD syncs only the apps.

- Pros: matches the plan; one `tofu apply` sets up the cluster in a fixed order; Terraform-style skills are easy to show.
- Cons: two sources of truth; platform drift is invisible in the Argo CD UI; Helm releases in Tofu state break easily when a chart changes its resources; upgrading a platform chart needs a local `tofu apply` instead of a pull request.

### Option 2: OpenTofu installs only Argo CD (outside the box)

OpenTofu installs Argo CD and one root Application. Argo CD then installs everything else from `deploy/gitops` with the app-of-apps pattern, the platform included. Sync waves set the order, so cert-manager comes before Harbor, and Harbor comes before the apps.

- Pros: Git is the single source of truth; every platform change is a pull request; drift and health show in one UI; the same Tofu module bootstraps any new cluster in minutes.
- Cons: bootstrap order must be expressed with sync waves and health checks; CRDs need care so that apps do not sync before their CRDs exist; Argo CD cannot manage its own first install.

## Decision

Use Option 2. It is the common GitOps pattern today, and it fits the project's goal of showing platform engineering that runs through pull requests. OpenTofu keeps a small and stable job: install Argo CD and point it at the repo. Argo CD may later manage its own upgrades through an Application, while OpenTofu stays the way to bootstrap a fresh cluster.

## Consequences

- `deploy/tofu` holds one small root module: the Argo CD Helm release and the root Application. Its state is local for k3d.
- `deploy/gitops` holds the root app, one Application per platform part, and one per TraceStock service, with `argocd.argoproj.io/sync-wave` annotations for order.
- Platform upgrades are pull requests that change a chart version in `deploy/gitops`.
- The repo is private, so Argo CD needs read access to GitHub through a deploy key or a GitHub App. That secret is created by hand for now and moves to OpenBao with External Secrets later.
