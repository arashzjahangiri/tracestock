# 5. Secrets That Travel Safely: SOPS and age

*Part 5 of the series "Building a Production-Grade Platform on Your Laptop". How to keep the platform's private keys in Git, encrypted, so that every machine and every rebuild gets the same secrets from one place, and what it costs when the key that unlocks them sits in the repository too.*

## The problem: secrets that live on one machine

A platform needs a handful of secrets that no tool can invent for you. In this project there are four kinds:

- **A key that lets Argo CD read the private Git repository.** Argo CD is the tool that keeps the cluster equal to Git (Article 8).
- **A private key for a GitHub App** that lets build machines inside the cluster register with GitHub (Article 13).
- **The private key of our own certificate authority**, which signs the HTTPS certificates of every web page on the platform (Article 10).
- **A signing key and its password**, which prove that an image came from our pipeline (Article 15).

At first, these were loose files on the Windows desktop. The Argo CD key was in `~/.ssh`, and the certificate authority and the GitHub App key were in `~/.tracestock`. ADR 0005 describes the result: "A new machine could not rebuild the platform without copying those files by hand."

The usual answers (a password manager, environment variables, a cloud secret store) all keep secrets **somewhere other than the code**, so every machine needs a second, manual step. This article takes a different route: the secrets live **in Git, next to the code, encrypted**. One `git clone` brings both, and every rebuild reads the same file, so it gets the same values. Two small tools make that safe: **SOPS** and **age**.

## What age is

**age** is a small, modern program for encrypting files, with no settings to get wrong. It uses a **key pair**, like SSH:

- The **public key**, called a **recipient**, starts with `age1`. Anyone may see it. It can only **encrypt**.
- The **private key** starts with `AGE-SECRET-KEY-1`. It **decrypts** everything that was encrypted for its recipient.

The toolbox from Article 3 includes age. We use its `age-keygen` program to create keys; the encrypting is done by SOPS.

## What SOPS is

**SOPS** (Secrets OPerationS) is a program that encrypts **structured files**: YAML, JSON and a few others. Its trick is that it encrypts only the **values** and leaves the **keys** readable. Here is the start of the real file `secrets/platform.enc.yaml` from the repository, with the long encrypted strings shortened:

```yaml
argocd:
    repo_ssh_private_key: ENC[AES256_GCM,data:...,iv:...,tag:...,type:str]
github_app:
    private_key: ENC[AES256_GCM,data:...,iv:...,tag:...,type:str]
root_ca:
    crt: ENC[AES256_GCM,data:...]
    key: ENC[AES256_GCM,data:...]
```

Anybody sees **which** secrets exist; only the holder of the private key sees **what** they are. A Git diff shows that `root_ca.key` changed, without showing either value.

How does one private key unlock many values? SOPS uses two layers of keys:

1. When it encrypts a file, SOPS generates one random **data key**.
2. It encrypts every value with that data key, using AES-256-GCM. That is what the `ENC[AES256_GCM,...]` strings are.
3. It encrypts the data key itself with age, once for each recipient, and stores the result at the bottom of the file.

To decrypt, SOPS reverses this: the age private key unlocks the data key, which unlocks the values.

## The three files, line by line

Three files make up the whole setup: a rule file that tells SOPS which key to use, the encrypted secrets, and the age key itself.

### `.sops.yaml`: which key encrypts which file

This file lives at the root of the repository. Here it is, complete:

```yaml
# SOPS encrypts files in secrets/ with the age key in ~/.tracestock/age.key (ADR 0005).
creation_rules:
  - path_regex: ^secrets/.*\.enc\.yaml$
    age: age1kjvd4yca8aaqyzym8r3y3vm8lk9zq927e0x7gplzhsy5ye9te3eqv86le8
```

- **`creation_rules`**: when SOPS **encrypts** a file, it uses the first rule whose pattern matches the file's path. Decrypting does not need this file; an encrypted file carries that information itself.
- **`path_regex`** matches any file in `secrets/` whose name ends in `.enc.yaml`. SOPS compares it with the path **relative to the folder of `.sops.yaml`**, so run SOPS from the repository root.
- **`age: age1kjvd...`** is the **public** key that matching files are encrypted for. It is safe to publish, and nobody has to remember which key to use.

### `secrets/platform.enc.yaml`: the secrets

The file has six values in four groups. Here is each one, by the name OpenTofu uses, and what reads it:

- **`argocd.repo_ssh_private_key`**: the private half of an SSH key whose public half is a **read-only deploy key** on the GitHub repository. OpenTofu passes it to Argo CD's Helm chart in `deploy/tofu/main.tf`, so Argo CD can read the private repository.
- **`github_app.private_key`**: the private key of the GitHub App that registers the in-cluster build runners. `deploy/tofu/arc.tf` writes it into the Kubernetes Secret `arc-github-app` in the namespace `arc-runners`, next to the App's ID and installation ID, which are not secret.
- **`root_ca.crt`** and **`root_ca.key`**: the certificate and private key of the project's own certificate authority. `deploy/tofu/root-ca.tf` writes both into the Secret `tracestock-root-ca` in the namespace `cert-manager`, where cert-manager signs certificates with them. The certificate is also given to the build runners as `TRACESTOCK_ROOT_CA` (`arc.tf`), and `deploy/k3d/trust.ps1` extracts it for the laptop's trust stores.
- **`cosign.private_key`** and **`cosign.password`**: the image signing key and the password that protects it. `arc.tf` writes both into the Secret `ci-signing` in `arc-runners`, which the runner pods load as environment variables.

Below the values, SOPS keeps its own section:

```yaml
sops:
    age:
        - enc: |
            -----BEGIN AGE ENCRYPTED FILE-----
            # ...
            -----END AGE ENCRYPTED FILE-----
          recipient: age1kjvd4yca8aaqyzym8r3y3vm8lk9zq927e0x7gplzhsy5ye9te3eqv86le8
    lastmodified: "2026-12-08T15:37:17Z"
    mac: ENC[AES256_GCM,data:...]
    unencrypted_suffix: _unencrypted
    version: 3.13.3
```

- **`enc`** is the data key, encrypted with age for the **`recipient`** below it, the key from `.sops.yaml`.
- **`mac`** is a **message authentication code**: a checksum over all values, computed with the data key. If someone edits or swaps encrypted values, it no longer matches and SOPS refuses to decrypt.
- **`version: 3.13.3`** is the SOPS version that wrote the file, the one the toolbox pins.

The file's first line is `#ENC[AES256_GCM,...]`: SOPS encrypts **comments** too.

### `secrets/age.key`: the key that unlocks everything

The age private key is a three-line text file. The first two lines are comments: `# created:` with a timestamp, and `# public key:` with the recipient. The third line is the private key, starting with `AGE-SECRET-KEY-1`.

In this project, **that file is committed to the repository**. That was not the first plan. The commit that introduced SOPS told a new machine to "Put the age key at `~/.tracestock/age.key` (from your password manager)". About half an hour later, the commit that added Linux support and the new-machine guide also added `secrets/age.key`. ADR 0005 records it as the owner's decision of 2026-12-08: "so a fresh clone needs nothing else".

The start script then copies it to the place the tools expect. From `deploy/k3d/up.ps1`:

```powershell
# The age key is committed in secrets/age.key (ADR 0005), so a fresh clone sets itself up.
$ageKey = Join-Path $TraceStockHome 'age.key'
if (-not (Test-Path $ageKey)) {
    New-Item -ItemType Directory -Force $TraceStockHome | Out-Null
    Copy-Item (Join-Path $RepoRoot 'secrets/age.key') $ageKey
    Write-Step "Copied secrets/age.key to $ageKey"
}
```

- **`$TraceStockHome`** is `~/.tracestock`, the per-machine folder from Article 3.
- **`if (-not (Test-Path $ageKey))`** copies only if the machine has no key yet.
- From then on every tool reads `~/.tracestock/age.key`, never `secrets/age.key`. That keeps the safer setup open: delete the file from the repository, and the scripts still work wherever the key is in `~/.tracestock`.

## How the tools find the key

Every tool runs in the toolbox container from Article 3. Two lines of `Invoke-Tool` in `deploy/k3d/common.ps1` connect it to the key:

```powershell
'-v', "${TraceStockHome}:/tb/.tracestock",
# ...
'-e', 'SOPS_AGE_KEY_FILE=/tb/.tracestock/age.key')
```

- **`-v ${TraceStockHome}:/tb/.tracestock`** mounts the laptop's `~/.tracestock` folder into the container.
- **`SOPS_AGE_KEY_FILE`** tells SOPS where the age private key is. It is set for **every** tool call, because OpenTofu decrypts the file too, with the same SOPS code inside.

So one line reads one value. This is how `deploy/k3d/trust.ps1` gets the CA certificate:

```powershell
$pem = (Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml')) -join "`n"
```

- **`sops decrypt`** prints the decrypted result; nothing is written to disk.
- **`--extract '["root_ca"]["crt"]'`** prints only one value, addressed by its path in the YAML tree.

## How OpenTofu decrypts the file

OpenTofu, which Article 6 introduces properly, reads files that describe what should exist and sets up the cluster's first pieces. Plug-ins called **providers** teach it about each kind of system; `deploy/tofu/versions.tf` adds the provider `carlpett/sops` at version `~> 1.2`. It is used in `deploy/tofu/secrets.tf`:

```hcl
# Secrets that must survive a new machine live encrypted in Git and are decrypted here with
# the age key in ~/.tracestock/age.key (ADR 0005). Edit with: sops edit secrets/platform.enc.yaml
data "sops_file" "platform" {
  source_file = "${path.module}/../../secrets/platform.enc.yaml"
}

locals {
  secrets = data.sops_file.platform.data
}
```

- **`data "sops_file" "platform"`** reads and decrypts the file every time OpenTofu runs. It finds the key through `SOPS_AGE_KEY_FILE`, exactly like the `sops` command.
- **`source_file`** points from `deploy/tofu` two folders up to the repository root, then into `secrets/`.
- **`secrets = data.sops_file.platform.data`** gives the decrypted values a short name. The provider **flattens** the YAML tree: the value `key` nested under `root_ca` becomes one entry named `root_ca.key`. That is why the other files say `local.secrets["root_ca.key"]` and `local.secrets["argocd.repo_ssh_private_key"]`.

Here is how one of them uses it, from `deploy/tofu/root-ca.tf`:

```hcl
resource "kubernetes_secret_v1" "root_ca" {
  metadata {
    name      = "tracestock-root-ca"
    namespace = kubernetes_namespace_v1.cert_manager.metadata[0].name
  }

  type = "kubernetes.io/tls"

  data = {
    "tls.crt" = local.secrets["root_ca.crt"]
    "tls.key" = local.secrets["root_ca.key"]
    "ca.crt"  = local.secrets["root_ca.crt"]
  }
}
```

- **`kubernetes_secret_v1`** creates a Kubernetes **Secret**: an object in the cluster that holds sensitive values, such as keys and passwords, for programs in the cluster to read.
- **`type = "kubernetes.io/tls"`** marks it as a certificate and key pair, the format cert-manager expects.
- **`data`** fills the three standard fields from the decrypted file. Before SOPS, these lines read `file("${pathexpand(var.root_ca_dir)}/ca.crt")`: a path on one machine. Now they read from Git.

## What happens, step by step

Here is the path of one secret, the CA key, from a fresh clone to the running cluster:

```mermaid
sequenceDiagram
    participant Git as Git clone
    participant Up as up.ps1
    participant Home as ~/.tracestock
    participant Tofu as OpenTofu (toolbox)
    participant K8s as Kubernetes
    Git->>Up: secrets/age.key and platform.enc.yaml
    Up->>Home: copy age.key (first run only)
    Up->>Tofu: tofu apply with SOPS_AGE_KEY_FILE set
    Tofu->>Home: read age private key
    Tofu->>Tofu: unlock data key, decrypt values, check MAC
    Tofu->>K8s: Secret tracestock-root-ca in cert-manager
    K8s->>K8s: cert-manager signs certificates with it
```

1. The clone brings `secrets/age.key` and `secrets/platform.enc.yaml`.
2. `up.ps1` copies the age key to `~/.tracestock/age.key`, if it is not there yet.
3. When it creates a cluster, `up.ps1` runs `tofu apply` through `Invoke-Tool`, which sets `SOPS_AGE_KEY_FILE`.
4. The `sops_file` data source unlocks the data key with the age key, decrypts every value, and checks the MAC.
5. OpenTofu writes each value into its Kubernetes Secret, or passes it to a Helm chart.
6. Argo CD, cert-manager and the build runners read their Secrets. None of them knows that SOPS exists.

Decrypted values exist in memory while the tools run, in the Kubernetes Secrets, and in OpenTofu's **state**, a file in which OpenTofu records what it created (more on that below).

## The key in the repository: what it really means

Encryption moves the problem; it does not remove it. Before, you had to protect several loose files. Now you have to protect **one** key. That is a real improvement, but only if the one key is kept apart from the locked file. In this project, it is not. The ADR says it plainly: "**read access to the repo is read access to every secret**; the repo must stay private."

In practice:

- **The repository's privacy is the only lock.** GitHub reports its visibility as `PRIVATE`. Every collaborator, and every integration with read access, can decrypt every secret.
- **Every clone is a full copy of the secrets.** A lost laptop with the repository on it is a lost key.
- **History never forgets.** Deleting `secrets/age.key` in a new commit leaves it in every older commit, and in every existing clone.

Why accept this? A key in a password manager means a manual step on every new machine, and the goal was a machine that sets itself up from a clone. For one developer's private project, the owner chose convenience and wrote the risk down. On a team, keep the key out of Git: in a password manager, or in a vault such as OpenBao, which is in the project's plan (a vault needs its own unlock keys at start, so the first-key problem shrinks but never vanishes).

### Before the repository is ever shared: rotate

ADR 0005 lists the steps, and the order matters:

1. **Remove the key from the repository** (`git rm secrets/age.key`) and from every place that will be shared.
2. **Create a new age key** with `age-keygen`, as shown below, into a new file, and keep it out of Git. Do not overwrite the old key yet: SOPS still needs it to open the file in step 4.
3. **Put the new public key into `.sops.yaml`** in place of the old one.
4. **Re-encrypt the file for the new key.** `sops updatekeys secrets/platform.enc.yaml` re-encrypts the data key for the recipients in `.sops.yaml`. Then replace `~/.tracestock/age.key` with the new key on every machine.
5. **Replace every secret in the file.** This step is easy to skip, and it is the important one. The old encrypted file is still in Git history, and the old key is in history too, so the old values can be decrypted forever. Step 4 only protects **new** values. So: a new SSH deploy key, a new GitHub App key, a new CA (which every machine must trust again, Article 10) and a new signing key pair (Article 15).

Changing a single secret is simpler, and the ADR describes it as "`sops edit secrets/platform.enc.yaml`, commit, `tofu apply`".

## Generated passwords and the state file

Not every secret belongs in SOPS. Harbor's and Grafana's admin passwords and Harbor's internal secrets are **generated** by OpenTofu. A new cluster simply gets new ones: "Harbor's generated passwords stay in Tofu state: a new machine makes new ones with a new cluster" (ADR 0005).

That raises a quieter problem. OpenTofu records every value it handles in its state file, `deploy/tofu/terraform.tfstate`, **in plain text**: generated passwords, and, as the ADR notes, the values decrypted from SOPS too. `.gitignore` lists `*.tfstate`, so the file stays on the laptop, but it is a copy of every secret outside the encryption.

Newer OpenTofu versions offer a partial answer: **write-only attributes**, sent to the provider but **never written to the state**. The Harbor robot account that the pipeline uses to push images is created this way, in `deploy/tofu/harbor/main.tf`:

```hcl
resource "harbor_robot_account" "ci" {
  name        = "ci"
  description = "Pushes images, signatures and SBOMs from the ARC runners"
  level       = "project"
  # Write-only: sent to Harbor but never stored in Tofu state. Bump the version to rotate.
  secret_wo         = random_password.ci_robot.result
  secret_wo_version = 1
  # ...
}
```

- **`secret_wo`** (`_wo` means write-only) is the robot's password. OpenTofu sends it to Harbor and does not store it.
- **`secret_wo_version = 1`**: since the value is not stored, OpenTofu cannot see a change. Raise the number to send a new one.

Be precise about what this buys. The same password is generated by `random_password.ci_robot` and written into the Kubernetes Secret `harbor-robot-ci` for the runners, and both of those keep it in the state. Write-only removes **one** copy, and only where a provider offers it. The state file still needs the same care as the age key.

## One-time setup, from scratch

The repository already has all three files. To build your own, or to rotate everything, run these steps through the toolbox. `Invoke-Tool` captures a tool's output, which suits scripts but not an editor, so the steps call `docker run` with the same image and mounts, plus `-it` for a terminal. In PowerShell, from the repository root:

```powershell
. deploy/k3d/common.ps1
$user = if ($IsLinux) { @('-u', "$(id -u):$(id -g)") } else { @() }
$tb = @('run', '--rm', '-it') + $user + @('-v', "${RepoRoot}:/work", '-w', '/work',
    '-v', "${TraceStockHome}:/tb/.tracestock", '-e', 'SOPS_AGE_KEY_FILE=/tb/.tracestock/age.key')
```

- **`common.ps1`** defines `$ToolboxImage`, `$RepoRoot` and `$TraceStockHome`.
- **`$user`** runs as your own user on Linux, so the files you create stay yours (Article 3).
- **`$tb`** holds the mounts and the key variable, the same as `Invoke-Tool`.

### 1. Generate the age key

```powershell
docker @tb $ToolboxImage age-keygen -o /tb/.tracestock/age.key
```

`age-keygen` writes the key file and prints the public key, the line that starts with `Public key: age1`. To see it again later:

```powershell
docker @tb $ToolboxImage age-keygen -y /tb/.tracestock/age.key
```

Keep a copy in a password manager: without the key, nothing can decrypt the file. This project also copied it to `secrets/age.key` and committed it; decide that for yourself.

### 2. Write `.sops.yaml`

Create `.sops.yaml` in the repository root with your own public key in place of the example, exactly like the file shown earlier:

```yaml
creation_rules:
  - path_regex: ^secrets/.*\.enc\.yaml$
    age: age1...your public key...
```

### 3. Create the Argo CD deploy key

Argo CD needs read access to the private repository. A **deploy key** is an SSH key that GitHub attaches to one repository, not to a person. Create one in the toolbox, which includes `ssh-keygen`:

```powershell
docker @tb $ToolboxImage sh -c 'ssh-keygen -t ed25519 -N "" -C argocd@tracestock-k3d -f /tb/.tracestock/argocd_deploy_key'
```

- **`-t ed25519`** picks a modern, short key type.
- **`-N ""`** sets an empty passphrase, because no person is there to type one. `sh -c` passes the empty string safely from any operating system.
- **`-C`** is a comment naming the key's purpose; **`-f`** writes the private key and the `.pub` file into `~/.tracestock`.

Add the public half to GitHub with `gh` on the laptop:

```powershell
gh repo deploy-key add ~/.tracestock/argocd_deploy_key.pub --repo <owner>/<repo> --title "argocd k3d (read-only)"
```

Without `--allow-write`, the key is **read-only**: even if it leaks, it cannot push. In the web page, this is Settings, Deploy keys, with "Allow write access" unticked. The project's own key is listed there as `argocd k3d (read-only)`, `ssh-ed25519`, read-only.

### 4. Create and fill `secrets/platform.enc.yaml`

```powershell
docker @tb $ToolboxImage sops edit secrets/platform.enc.yaml
```

For a file that does not exist yet, SOPS opens an editor with a small example. SOPS uses the editor named in `SOPS_EDITOR` or `EDITOR`, and otherwise looks for `vim`, `nano` and `vi`, in that order; the toolbox image, based on Alpine, has `vi`. Replace the example with the real structure, using YAML's `|` block for multi-line keys:

```yaml
argocd:
    repo_ssh_private_key: |
        -----BEGIN OPENSSH PRIVATE KEY-----
        # ... the content of ~/.tracestock/argocd_deploy_key
        -----END OPENSSH PRIVATE KEY-----
```

When you close the editor, SOPS finds the rule in `.sops.yaml`, encrypts every value and writes the file. Later changes use the same command: SOPS decrypts into a temporary file, opens the editor, and encrypts again; the plain text never lands in the repository.

OpenTofu reads all six names, so a full `tofu apply` needs all of them. Articles 10, 13 and 15 create the CA, the GitHub App key and the signing key pair, each added with the same `sops edit`.

Finally, delete the plain key files and commit:

```powershell
Remove-Item ~/.tracestock/argocd_deploy_key, ~/.tracestock/argocd_deploy_key.pub
git add .sops.yaml secrets/platform.enc.yaml
git commit -m "Add encrypted platform secrets"
```

## What went wrong while building this project

**A new machine could not rebuild the platform.** The setup code read the deploy key from `~/.ssh/tracestock_argocd`, the CA from `~/.tracestock/ca` and the GitHub App key from `~/.tracestock/github-app/tracestock-arc.pem`: three variables pointing at one machine's disk. The commit that introduced SOPS deleted them and replaced each `file(...)` call with `local.secrets[...]`. As a bonus, the CA is now the **same** after every rebuild, which ends a problem Article 10 tells.

**Repository access became secret access.** No error message here: committing the age key is a risk the project accepted with open eyes. The fix is not technical: keep the repository private, and rotate the key and every secret before it is ever shared.

**The state file keeps generated passwords in plain text.** Again no error, just an easy property to forget. The state stays out of Git, and the Harbor robot's password uses a write-only attribute, which removes one copy, not all.

## Try it yourself

First, a full round trip with a throwaway key, in a temporary folder outside the repository:

```powershell
. deploy/k3d/common.ps1
$demo = New-Item -ItemType Directory -Force (Join-Path ([IO.Path]::GetTempPath()) 'sops-demo')
Set-Content (Join-Path $demo 'demo.yaml') "db:`n    password: not-a-real-secret"
$user = if ($IsLinux) { @('-u', "$(id -u):$(id -g)") } else { @() }
docker run --rm @user -v "${demo}:/work" -w /work $ToolboxImage sh -c `
    'age-keygen -o key.txt && sops encrypt --age "$(age-keygen -y key.txt)" demo.yaml > demo.enc.yaml && cat demo.enc.yaml && SOPS_AGE_KEY_FILE=key.txt sops decrypt demo.enc.yaml'
```

The first line, `Public key: age1...`, comes from `age-keygen`. Then the output shows the key `password` in plain sight and its value as `ENC[AES256_GCM,...]`, then the original file again, decrypted with the throwaway key. Change one character inside the `data:` part of `demo.enc.yaml` and decrypt again: SOPS refuses with `cipher: message authentication failed`. Delete the folder when you are done.

In the project, decrypt one value that is not secret at all: the CA's certificate, which is meant to be shared. This is the same command `trust.ps1` uses:

```powershell
Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml')
```

It prints a block that starts with `-----BEGIN CERTIFICATE-----`, after a few seconds while the toolbox container starts. If it fails instead, the machine has no age key at `~/.tracestock/age.key`: run `pwsh deploy/k3d/up.ps1` once, or copy your key there.

## Summary

- Secrets that tools cannot generate live **encrypted in Git**, so every machine and every rebuild gets the same values.
- **age** gives a key pair; **SOPS** encrypts only the **values** of a YAML file, and its **MAC** detects tampering.
- **`.sops.yaml`** picks the public key; tools find the private key through **`SOPS_AGE_KEY_FILE`**, set by `Invoke-Tool`.
- OpenTofu decrypts the file with the **`carlpett/sops`** provider and writes six values into Kubernetes Secrets and Argo CD's chart.
- The age key is **committed** here, so **repository access is secret access**: keep the repository private, and rotate the key **and every secret** before sharing it.
- OpenTofu's **state** holds secrets in plain text; **write-only attributes** keep some of them out.

## Next

The secrets are in Git, encrypted, and every tool in the toolbox can read them. Something now has to put them into the cluster, together with the first pieces everything else depends on. In the next article we meet that tool, OpenTofu: we read its module line by line, see how it describes what should exist instead of the steps to get there, follow the `sops_file` data source into real Kubernetes Secrets, and see why its state file needs the same care as the age key.
