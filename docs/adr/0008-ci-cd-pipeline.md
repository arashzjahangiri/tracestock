# 8. CI/CD pipeline: test, build, sign, deploy through Git

- Status: Accepted
- Date: 2026-12-08
- Related: [ADR 0002](0002-argo-cd-installs-the-platform.md), [ADR 0004](0004-arc-runners-with-dind.md), [ADR 0005](0005-toolbox-and-sops.md)

## Context

A change to a service must reach the cluster without manual steps, and the cluster must only run images that the pipeline built. GitHub-hosted runners cannot reach Harbor on the laptop; the in-cluster ARC runners can.

## Options

### Option 1: standard actions on the stock runner image (inside the box)

`actions/setup-dotnet` and a checksum-verified cosign download on every run.

- Pros: the usual GitHub patterns; nothing extra to maintain.
- Cons: about 1–2 minutes of downloads per run.

### Option 2: a custom runner image with the SDK and cosign (outside the box)

- Pros: jobs start working immediately; pinned tool versions.
- Cons: another image to patch; must exist before the first run; longer first `up.ps1`.

## Decision

Use Option 1, with these choices:

- **Pull requests** (`ci.yml`) build and test on GitHub-hosted runners: isolated, free, no Harbor needed.
- **Main** (`release.yml`) runs on `tracestock-k3d`: test, then `dotnet publish /t:PublishContainer` pushes the image to Harbor as `robot$tracestock+ci` (no Docker needed), tagged `sha-<commit>-r<run number>`. It also runs weekly to pick up base-image fixes ([ADR 0009](0009-base-image-and-vulnerability-loop.md)).
- **Signing** uses a cosign key pair, not keyless: keyless would publish image names of a private repo to Sigstore's public log. The private key and its password are in `secrets/platform.enc.yaml`; the public key is `deploy/cosign/cosign.pub`. `deploy/cosign/signing-config.json` lists no log servers, so cosign v3 signs without a transparency log. Images are signed by digest.
- **SBOM**: Harbor generates one on every push, so Syft is not used.
- **Enforcement**: the Harbor project `tracestock` refuses to serve images without a cosign signature or with a Critical vulnerability. Tested: an unsigned image fails with `412 Precondition Failed`, while the pipeline's own push-then-sign still works. A plain `docker push` into this project now fails too, because Docker checks the manifest first; only CI pushes there.
- **Deploy**: the job commits the new tag to `deploy/helm/<service>/values.yaml`; Argo CD syncs it. A `GITHUB_TOKEN` push does not trigger workflows, so there is no loop.
- **Credentials** reach the runner pods as env vars from the Secrets `harbor-robot-ci` and `ci-signing`, created by OpenTofu; they are never GitHub secrets. Every job on these runners can read them, which is acceptable because only this private repo's workflows run there.

## Consequences

- Rotating the signing key: generate a new pair, update SOPS and `cosign.pub`, re-sign running images.
- Each new service adds its project path and chart to the release workflow (a matrix once there are several).
