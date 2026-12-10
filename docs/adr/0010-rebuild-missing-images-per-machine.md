# 10. Each machine rebuilds the deployed images its Harbor lacks

- Status: Accepted
- Date: 2026-12-10
- Related: [ADR 0003](0003-harbor-in-cluster.md), [ADR 0008](0008-ci-cd-pipeline.md)

## Context

TraceStock runs on more than one machine: the Windows desktop and the Kubuntu laptop, and later a one.com server. Each machine has its own cluster with its own Harbor. The Release workflow runs on the in-cluster runner `tracestock-k3d`, and both clusters register a runner with that label. So a release pushes the image only to the Harbor of whichever machine took the job.

The workflow then commits the new tag to `values.yaml` on `main`, and every machine deploys it. On 2026-12-10 the desktop pulled `ingestion-api:sha-75ba3be-r8`, which only the laptop's Harbor had. The pod stayed in `ImagePullBackOff`, and `up.ps1` failed after 300 seconds.

## Options

### Option 1: rebuild a missing tag locally (inside the box)

`up.ps1` checks the local Harbor for every tag that Git deploys. If a tag is missing, it builds the image from the tag's commit, pushes it under the same tag, waits for the scan, and signs it with the CI key.

- Pros: no new service, no new account, nothing to pay; every machine stays self-contained; the healthy path costs one anonymous Harbor call per chart.
- Cons: the rebuilt image is not byte-identical to the original, so its digest differs; switching machines costs about 80 seconds per missing image.

### Option 2: one shared registry (outside the box)

CI pushes to GHCR, and each Harbor becomes a proxy cache of it.

- Pros: every machine runs the exact same image; no rebuilds.
- Cons: GitHub Free allows private packages only 500 MB of storage and 1 GB of transfer a month, and the spending limit of 0 USD blocks pulls when that runs out; the cluster then depends on GitHub; signature checks through a proxy cache are unproven.

## Decision

Option 1, chosen by Arash on 2026-12-10 because of the GitHub Free limits. `deploy/k3d/images.ps1` does the work, and `up.ps1` runs it after the platform is healthy and before it waits for the TraceStock services.

- A tag counts as present only when Harbor has it **and** it has a cosign signature, because Harbor refuses unsigned pulls.
- Only a 404 from Harbor means "missing". Any other answer stops the script, so a Harbor that is still starting never triggers a build.
- The build runs in `mcr.microsoft.com/dotnet/sdk:10.0` with the commit sent as a tar on stdin, so nothing is written to the host. NuGet packages stay in the Docker volume `tracestock-nuget`.
- It uses the same robot account (`harbor-robot-ci`) and signing key (`ci-signing`) as `release.yml`, and the same signing config without a transparency log.
- Tests are not run again: CI already tested the commit before it released the tag.
- A fresh cluster no longer needs a Release run: `up.ps1 -Recreate` fills the empty Harbor itself.

## Consequences

- Moving between machines needs no manual step. Measured on 2026-12-10 on Windows: 80 seconds to build, push, scan and sign `ingestion-api`, then `up.ps1` was healthy; the healthy `up.ps1` path stayed at 8 seconds.
- The same tag can point to different digests on different machines. Anything that pins a digest must read it from the local Harbor.
- Not yet tested on Linux or with `-Recreate`.
- If the project is moved to a single server for all environments, or the GitHub limits stop mattering, Option 2 replaces this script.
