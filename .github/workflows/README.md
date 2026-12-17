# workflows

GitHub Actions workflows. Shared steps live in [`../actions`](../actions).

| Workflow | Runs on | When | Does |
|---|---|---|---|
| `ci.yml` | GitHub-hosted | Pull requests | Build and test ([ADR 0008](../../docs/adr/0008-ci-cd-pipeline.md)) |
| `dotnet.yml` | GitHub-hosted | Push to `main` that touches .NET code | All .NET tests, including the Testcontainers ones that need Docker ([ADR 0014](../../docs/adr/0014-csv-excel-connector.md)) |
| `release.yml` | `tracestock-k3d` (in cluster) | Push to `main`, Mondays 03:00 UTC, by hand | Unit tests (no Docker), then one after the other build `ingestion-api` and `erp-mock` with the .NET SDK, sign, commit each new tag |
| `image-builder-check.yml` | `tracestock-k3d` | By hand | Build, scan and sign a sample Python image on rootless BuildKit ([ADR 0011](../../docs/adr/0011-rootless-buildkit-image-builder.md)) |
| `python.yml` | GitHub-hosted | Push to `main` and pull requests that touch `python/` | uv sync and pytest, including the pinned tables hash ([ADR 0013](../../docs/adr/0013-python-services-and-the-f1-dataset.md)) |
| `release-datasets.yml` | `tracestock-k3d` | Push to `main` that touches `python/`, Mondays 03:00 UTC, by hand | Test, build `datasets` on BuildKit, sign, commit the new tag into the F1 load Job |

| Action | Does |
|---|---|
| `trust-ca` | Adds the TraceStock root CA to `SSL_CERT_FILE`, so .NET, cosign and buildctl trust Harbor |
| `build-image` | Builds a Dockerfile on the in-cluster BuildKit and pushes it to Harbor |
| `sign-image` | Waits for Harbor's scan, signs the image by digest with cosign, verifies the signature |
