# 7. Hand-written Helm charts per service

- Status: Accepted
- Date: 2026-12-08
- Related: [ADR 0002](0002-argo-cd-installs-the-platform.md)

## Context

Each TraceStock service needs Kubernetes manifests that Argo CD can sync. Aspire can generate them from the AppHost model (`aspire publish` / Aspirate), or each service can have a small chart in `deploy/helm/<service>`.

## Options

### Option 1: hand-written charts (inside the box)

- Pros: every field is visible and reviewed (probes, security context, OTel settings); same pattern as the platform apps; no AppHost needed in CI.
- Cons: some repetition between services.

### Option 2: charts generated from the Aspire AppHost (outside the box)

- Pros: one model drives local runs and deployment; less YAML to keep in step.
- Cons: generated output must still be committed and reviewed for GitOps; tool output changes between Aspire releases; hardening settings need overrides anyway.

## Decision

Use hand-written charts. Revisit when there are three or more services and the repetition is real; a shared library chart is the next step before generation.

## Consequences

- `deploy/helm/ingestion-api` is the template for the next services: chiseled non-root image, read-only root filesystem, `/health` and `/alive` probes, OTLP to `otel-collector.observability:4318`.
- Argo CD syncs service apps in wave 10, after the platform.
