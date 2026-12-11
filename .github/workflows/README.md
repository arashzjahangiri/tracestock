# workflows

GitHub Actions workflows. Shared steps live in [`../actions`](../actions).

| Workflow | Runs on | When | Does |
|---|---|---|---|
| `ci.yml` | GitHub-hosted | Pull requests | Build and test ([ADR 0008](../../docs/adr/0008-ci-cd-pipeline.md)) |
| `release.yml` | `tracestock-k3d` (in cluster) | Push to `main`, Mondays 03:00 UTC, by hand | Test, build `ingestion-api` with the .NET SDK, sign, commit the new tag |
| `image-builder-check.yml` | `tracestock-k3d` | By hand | Build, scan and sign a sample Python image on rootless BuildKit ([ADR 0011](../../docs/adr/0011-rootless-buildkit-image-builder.md)) |

| Action | Does |
|---|---|
| `trust-ca` | Adds the TraceStock root CA to `SSL_CERT_FILE`, so .NET, cosign and buildctl trust Harbor |
| `build-image` | Builds a Dockerfile on the in-cluster BuildKit and pushes it to Harbor |
| `sign-image` | Waits for Harbor's scan, signs the image by digest with cosign, verifies the signature |
