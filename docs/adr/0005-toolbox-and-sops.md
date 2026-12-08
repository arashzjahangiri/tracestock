# 5. Toolbox image for every CLI, and SOPS + age for secrets

- Status: Accepted
- Date: 2026-12-08
- Related: [ADR 0002](0002-argo-cd-installs-the-platform.md), [ADR 0003](0003-harbor-in-cluster.md), [ADR 0004](0004-arc-runners-with-dind.md)

## Context

Setting up a machine needed many host installs (k3d, OpenTofu, Helm, kubectl, sops, age). Two of them were blocked by antivirus on Windows, and versions drifted between machines. Secrets lived as loose files: the Argo CD deploy key in `~/.ssh`, the root CA and the GitHub App key in `~/.tracestock`. A new machine could not rebuild the platform without copying those files by hand.

## Options

### Option 1: keep host installs and a copied secrets folder (inside the box)

- Pros: nothing new to learn.
- Cons: per-machine installs and drift; antivirus blocks; easy to lose or leak the folder.

### Option 2: toolbox image + SOPS-encrypted secrets in Git (outside the box)

One image (`deploy/toolbox/Dockerfile`) holds every CLI, pinned and checksum-verified. The scripts run each tool through `docker run`. Secrets are encrypted with SOPS and age into `secrets/platform.enc.yaml`; OpenTofu decrypts them with the `carlpett/sops` provider.

- Pros: a new machine needs only Docker, PowerShell, git, the repo and one age key; same versions everywhere; every secret is versioned.
- Cons: about 2 s more per tool call; if the age key leaks, every secret in the file leaks.

## Decision

Use Option 2. A later Dev Container can reuse the same image.

- The toolbox image tag is a hash of its Dockerfile, so it rebuilds only when the Dockerfile changes.
- The toolbox reaches the cluster API at `host.docker.internal:6550`; k3s gets `--tls-san=host.docker.internal`.
- `.sops.yaml` encrypts `secrets/*.enc.yaml` for the age public key `age1kjvd4yca8aaqyzym8r3y3vm8lk9zq927e0x7gplzhsy5ye9te3eqv86le8`.
- Harbor's generated passwords stay in Tofu state: a new machine makes new ones with a new cluster.

## Consequences

- `~/.tracestock/age.key` is the only secret to carry. Keep a copy in a password manager.
- Decrypted values also land in the local Tofu state, which is not committed.
- Rotating a secret means `sops edit secrets/platform.enc.yaml`, commit, `tofu apply`.
- Per-machine admin steps remain: the hosts entry and trusting the root CA (`deploy/gitops/README.md`).
