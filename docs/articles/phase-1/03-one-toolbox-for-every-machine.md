# 3. One Toolbox for Every Machine: Pinned CLIs in a Docker Image

*Part 3 of the series "Building a Production-Grade Platform on Your Laptop". How to put every command-line tool a platform needs into one Docker image, pin and verify each version, and run the tools as if they were installed, so that a new machine needs only Docker, PowerShell and git.*

## The problem: eight tools on every machine

A platform is built and operated with command-line tools. Ours needs eight of them, and the rest of the series uses every one:

| Tool | What it does | First used in |
|---|---|---|
| **k3d** | Creates the Kubernetes cluster as Docker containers | Article 4 |
| **kubectl** | Talks to a Kubernetes cluster | Article 4 |
| **sops** and **age** | Encrypt and decrypt secrets kept in Git | Article 5 |
| **OpenTofu** | Creates infrastructure from code | Article 6 |
| **Helm** | Renders and installs Kubernetes packages | Article 7 |
| **cosign** | Signs container images and checks signatures | Article 15 |
| **certutil** | Adds a certificate to Chrome's and Firefox's trust stores | Article 10 |

The usual way is to install each tool on each machine. The project runs on a Windows desktop and a Linux laptop, and that approach failed in three ways before any real work began:

- **Versions drifted.** Each machine had whatever version was current on the day it was installed. When two machines run different versions of the same tool, the same command can behave differently, and nothing in the error message points at the version.
- **Installs differed.** Windows uses `winget`, Linux uses `apt` or `snap`, and some tools come only as a downloaded file. Every machine needed its own instructions, and every instruction could go out of date.
- **Antivirus blocked two of them.** On the Windows desktop, the downloaded `kubectl.exe` and `sops.exe` would not start, and failed with `Access is denied`. Unsigned command-line programs from the internet look suspicious to security software, and a company laptop may not let you change that.

A backend developer has solved this problem before, for a different kind of tool. A .NET project pins its SDK in `global.json`; a Node project pins its packages in a lock file. Everyone on the team gets the same versions, because the versions are written in the repository. This article applies that idea to the whole toolchain.

## The idea: tools as an image

Article 1 showed that a container image is a file system with everything a program needs, and that the same image runs the same way on any machine with Docker. So we build **one image that contains every tool**, at exact versions, and run each tool from it:

```mermaid
flowchart LR
    script["A script on the laptop<br/>wants: kubectl get nodes"] --> invoke["Invoke-Tool kubectl get nodes"]
    invoke --> run["docker run --rm<br/>tracestock-toolbox:hash<br/>kubectl get nodes"]
    run --> container["Short-lived container<br/>repo mounted at /work"]
    container -->|"output"| script
```

The container lives only for that one command. It starts, runs `kubectl`, prints the result, and is removed. To the script, it looks almost exactly like a tool installed on the laptop.

What does a new machine need then? Only three things: **Docker** to run the image, **PowerShell 7** to run the project's scripts, and **git** to get the repository. PowerShell runs on Windows, macOS and Linux, which is why the scripts are written in it. Everything else comes from the image, which the scripts build from a file in the repository.

## The Dockerfile, line by line

The image is described in `deploy/toolbox/Dockerfile`. It has the same block structure for every tool, so we read the start, one tool block in detail, and the end.

### The base and the versions

```dockerfile
FROM alpine:3.22

ARG TARGETARCH
ARG TOFU_VERSION=1.13.11
ARG KUBECTL_VERSION=1.35.5
ARG HELM_VERSION=4.3.3
ARG K3D_VERSION=5.9.0
ARG SOPS_VERSION=3.13.3
ARG COSIGN_VERSION=3.1.6

# nss-tools: certutil, for the browser trust stores (deploy/k3d/trust.ps1)
RUN apk add --no-cache age bash ca-certificates curl git nss-tools openssh-client unzip
```

- **`FROM alpine:3.22`** starts from Alpine Linux, a very small distribution. The tools are single programs that need almost nothing from the operating system, so a small base is enough.
- **`ARG TARGETARCH`** is filled in by Docker with the processor type of the machine that builds the image: `amd64` on a typical PC, `arm64` on an Apple Silicon Mac. Each tool block uses it to download the right file, so the same Dockerfile works on both.
- **`ARG TOFU_VERSION=1.13.11`** and the lines after it are the **pins**. Every version the platform depends on is written here, in one place, in Git. Upgrading Helm is a one-line change that everyone can see in review.
- **`apk add --no-cache ...`** installs the tools that Alpine itself packages well: `age` for encryption, `bash` for scripts, `ca-certificates` so that HTTPS downloads are trusted, `curl` for downloads, `git` and `openssh-client` because OpenTofu and Helm sometimes read Git repositories, `unzip` for OpenTofu's archive, and `nss-tools`, which provides `certutil`. `--no-cache` keeps Alpine's package index out of the image.

### One tool: download, verify, install

```dockerfile
WORKDIR /tmp/dl
SHELL ["/bin/sh", "-eu", "-c"]

# OpenTofu
RUN f="tofu_${TOFU_VERSION}_linux_${TARGETARCH}.zip"; \
    base="https://github.com/opentofu/opentofu/releases/download/v${TOFU_VERSION}"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/tofu_${TOFU_VERSION}_SHA256SUMS" | grep " $f\$" | sha256sum -c -; \
    unzip -q "$f" tofu -d /usr/local/bin; rm -f ./*
```

- **`WORKDIR /tmp/dl`** gives the downloads a scratch folder.
- **`SHELL ["/bin/sh", "-eu", "-c"]`** changes how every later `RUN` line runs. `-e` stops at the first failing command, and `-u` stops when a variable is undefined. Without `-e`, a failed download followed by a successful `rm` would let the build continue with a missing tool.
- **`f=...`** builds the file name from the version and the processor type, for example `tofu_1.13.11_linux_amd64.zip`.
- **`curl -fsSLO "$base/$f"`** downloads the file. `-f` turns an HTTP error into a failure instead of saving an error page as the file; `-sS` is quiet but still prints errors; `-L` follows redirects, which GitHub release downloads use; `-O` saves under the remote file name.
- **`curl ... SHA256SUMS | grep " $f\$" | sha256sum -c -`** is the important line. OpenTofu publishes a file with the SHA-256 checksum of every release file. We download that list, keep only the line for our file, and let `sha256sum -c` compare it with the file we downloaded. If one byte differs, the command fails and, thanks to `-e`, so does the build. A download that was cut off, corrupted or tampered with never becomes part of the image.
- **`unzip -q "$f" tofu -d /usr/local/bin`** extracts only the `tofu` program into a folder on the `PATH`.
- **`rm -f ./*`** removes the download, so it does not take space in the image.

The other tools follow the same four steps: download, fetch the checksum, compare, install. Only the details differ, because every publisher publishes checksums in its own way. kubectl, for example, has one small checksum file per program, which contains only the hash:

```dockerfile
RUN base="https://dl.k8s.io/release/v${KUBECTL_VERSION}/bin/linux/${TARGETARCH}"; \
    curl -fsSLO "$base/kubectl"; \
    echo "$(curl -fsSL "$base/kubectl.sha256")  kubectl" | sha256sum -c -; \
    install -m 0755 kubectl /usr/local/bin/kubectl; rm -f ./*
```

- **`echo "$(curl ... kubectl.sha256)  kubectl"`** builds the line `sha256sum -c` expects, "hash, two spaces, file name", from the bare hash.
- **`install -m 0755`** copies the program and makes it executable in one step.

A checksum that comes from the same server as the file protects against broken and truncated downloads, and against a tampered file on a mirror. It does not protect against an attacker who controls the publisher's release page, because they could replace both. For that you need signatures, which is exactly what cosign adds for our own images in Article 15.

### The end: a home for any user

```dockerfile
WORKDIR /work
ENV HOME=/tb TF_PLUGIN_CACHE_DIR=/tb/.terraform.d/plugin-cache
RUN mkdir -p "$TF_PLUGIN_CACHE_DIR" && chmod -R 1777 /tb \
    && tofu version && kubectl version --client=true && helm version --short \
    && k3d version && sops --version && age --version && cosign version
```

- **`WORKDIR /work`** is where the repository will be mounted when a tool runs.
- **`ENV HOME=/tb`** gives every user of the container the same home folder. Tools keep their settings under the home folder: kubectl looks for `~/.kube/config`, OpenTofu for its plugin cache. A fixed home means we know where to mount those files.
- **`TF_PLUGIN_CACHE_DIR`** tells OpenTofu where to keep downloaded providers, so they can live in a Docker volume and survive between runs.
- **`chmod -R 1777 /tb`** makes the home folder writable by every user, with the "sticky" bit `1` so that users cannot delete each other's files. This matters on Linux, where the container runs as your own user rather than as root, as explained below.
- **`tofu version && kubectl version ...`** runs every tool once while the image is built. If a download produced a program that cannot start, for example one built for the wrong processor, the build fails now instead of during a deployment.

## The image name is a hash of the Dockerfile

The scripts build the image on first use. They must also rebuild it when someone changes a version pin, and they must not rebuild it on every run. The function `Get-ToolboxImage` in `deploy/k3d/common.ps1` does both with one idea:

```powershell
function Get-ToolboxImage {
    $hash = (Get-FileHash (Join-Path $ToolboxDir 'Dockerfile') -Algorithm SHA256).Hash.Substring(0, 12).ToLower()
    $image = "tracestock-toolbox:$hash"
    docker image inspect $image *> $null
    if ($LASTEXITCODE -ne 0) {
        Write-Step "Building toolbox image $image"
        Invoke-Native docker @('build', '-q', '-t', $image, $ToolboxDir) | Out-Null
    }
    $image
}
$ToolboxImage = Get-ToolboxImage
```

- **`Get-FileHash ... SHA256`** computes a hash of the Dockerfile, and **`Substring(0, 12)`** keeps the first 12 characters, for example `5c426642f3f1`.
- **`"tracestock-toolbox:$hash"`** uses that hash as the image tag. A different Dockerfile always gives a different tag.
- **`docker image inspect $image`** asks Docker whether that exact image exists. `*> $null` hides the output; only the exit code matters.
- **`if ($LASTEXITCODE -ne 0)`**: the image is missing, so it is built, once. A build from scratch takes about a minute; after that, the image is simply there.
- **`$ToolboxImage = Get-ToolboxImage`** runs when any script loads `common.ps1`, so every script uses the image that matches the Dockerfile in its own checkout.

This is the same trick as a lock file: the content decides the name. When you pull a commit that upgrades Helm, the next script run builds the new image by itself, and a machine on an older commit keeps using the older one. Old images stay on disk until you remove them; `docker images tracestock-toolbox` lists them.

## Running a tool: `Invoke-Tool`, line by line

The scripts never call `kubectl` or `tofu` directly. They call `Invoke-Tool`, which turns a tool call into a `docker run`. Here is the function, slightly shortened:

```powershell
function Invoke-Tool {
    param([Parameter(Mandatory)][string]$Tool, [string[]]$Arguments, [string]$WorkDir = '',
        [string[]]$Volumes = @(), [string[]]$PassEnvironment = @())
    New-Item -ItemType Directory -Force $TraceStockHome, (Join-Path $HOME '.kube') | Out-Null
    $run = @('run', '--rm', '-i',
        '-v', "${RepoRoot}:/work", '-w', "/work/$WorkDir",
        '-v', "${TraceStockHome}:/tb/.tracestock",
        '-v', "$(Join-Path $HOME '.kube'):/tb/.kube",
        '-v', '/var/run/docker.sock:/var/run/docker.sock',
        '-v', 'tracestock-tofu-plugins:/tb/.terraform.d/plugin-cache',
        '-e', 'SOPS_AGE_KEY_FILE=/tb/.tracestock/age.key')
    foreach ($volume in $Volumes) { $run += @('-v', $volume) }
    foreach ($variable in $PassEnvironment) { $run += @('-e', $variable) }
    if ($IsLinux) {
        $run += @('--network', 'host', '-u', "$(id -u):$(id -g)", '--group-add', "$(stat -c %g /var/run/docker.sock)")
    }
    else {
        $run += @('--add-host', 'harbor.localhost:host-gateway')
    }
    if ($Tool -ne 'k3d') {
        $run += @('-e', "KUBECONFIG=$ToolboxKubeconfig", '-e', "TF_VAR_kubeconfig_path=$ToolboxKubeconfig")
    }
    Invoke-Native docker ($run + @($ToolboxImage, $Tool) + $Arguments)
}
```

A call looks like this:

```powershell
Invoke-Tool kubectl @('get', 'nodes')
Invoke-Tool tofu @('apply', '-auto-approve') -WorkDir 'deploy/tofu'
```

Here is what each part of the function does.

### The container itself

- **`run --rm`** removes the container as soon as the tool exits, so thousands of calls leave nothing behind.
- **`-i`** keeps standard input open, so a script can pipe data into a tool, for example a manifest into `kubectl apply -f -`.

### What the tool can see: mounts

A container sees only its own file system, plus the folders you **mount** into it with `-v host-path:container-path`. Each mount answers a question the tool would otherwise fail on:

- **`${RepoRoot}:/work`** makes the repository visible at `/work`, and **`-w /work/$WorkDir`** starts the tool in a subfolder, such as `deploy/tofu` for OpenTofu. This is why paths in tool calls look like `/work/secrets/platform.enc.yaml`: they are paths inside the container.
- **`~/.tracestock:/tb/.tracestock`** is the project's folder for local, per-machine files: the age key that decrypts the secrets (Article 5) and the kubeconfig the toolbox uses.
- **`~/.kube:/tb/.kube`** shares your normal kubeconfig, so a cluster created by the toolbox's k3d also works with a `kubectl` you may have installed yourself.
- **`/var/run/docker.sock`** is the Docker daemon's front door. k3d creates the cluster's nodes as Docker containers (Article 4), so it must talk to Docker. Through the socket, the toolbox's k3d asks the laptop's Docker to start containers **next to** the toolbox, not inside it. These are sometimes called sibling containers. Be aware that access to this socket is powerful: anything that can use it can start any container on the laptop. That is acceptable for our own pinned tools, and it is a reason never to mount the socket into containers you did not build.
- **`tracestock-tofu-plugins:/tb/.terraform.d/plugin-cache`** is a named Docker volume, not a folder. OpenTofu's providers are large downloads; the volume keeps them between calls, so only the first `tofu init` downloads them.

### Settings passed in

- **`-e SOPS_AGE_KEY_FILE=...`** tells sops where the decryption key is.
- **`-e KUBECONFIG=...`** points kubectl, Helm and OpenTofu at the toolbox's own kubeconfig, for every tool except k3d, which writes the kubeconfig instead of reading it.
- **`-Volumes`** and **`-PassEnvironment`** let a script add a mount or a variable for one call. Article 10 uses `-Volumes` to give `certutil` access to a browser's certificate store.

### The Linux and Docker Desktop difference

Docker behaves differently on Linux and on Docker Desktop, and two differences matter here.

On **Linux**, Docker runs directly on the host:

- **`--network host`** puts the container on the laptop's own network. The cluster's API listens on `127.0.0.1:6550` on the laptop (Article 4), and with the host network, `127.0.0.1` inside the container is the laptop's loopback too.
- **`-u "$(id -u):$(id -g)"`** runs the tool as **your** user instead of root. Files a tool writes into a mounted folder, such as a kubeconfig or OpenTofu's state file, get your user as owner. Without this, they would belong to root, and your own editor and scripts could not change them afterwards without `sudo`. This is also why the image's home folder is writable by everyone.
- **`--group-add "$(stat -c %g /var/run/docker.sock)"`** adds the group that owns the Docker socket. Running as your user removed root's automatic access to the socket; this gives it back, and nothing more.

On **Docker Desktop** (Windows and macOS), Docker runs in a small virtual machine, and the container's `127.0.0.1` is not the laptop. Two changes handle that:

- The toolbox reaches the laptop through the special name **`host.docker.internal`**. That is why the cluster's API certificate gets that name as an extra entry, the `--tls-san` setting you will see in Article 4.
- **`--add-host harbor.localhost:host-gateway`** makes the registry name point at the laptop from inside the container (Article 12).

## What happens, step by step

Here is the full trace of one call, `Invoke-Tool kubectl @('get', 'nodes')`, on a Linux laptop:

1. A script loads `common.ps1`. `Get-ToolboxImage` hashes the Dockerfile and finds that `tracestock-toolbox:5c426642f3f1` already exists, so nothing is built.
2. `Invoke-Tool` makes sure `~/.tracestock` and `~/.kube` exist, so Docker does not create them as root-owned folders.
3. It assembles the `docker run` arguments: mounts, variables, your user and group, the host network.
4. Docker starts a container from the image, as your user, with the repository at `/work`.
5. Inside, `kubectl` reads `KUBECONFIG`, connects to `127.0.0.1:6550`, and prints the nodes.
6. The container exits and is removed. `Invoke-Native` checks the exit code: anything other than 0 prints the last lines of output and stops the script with an error.
7. The script receives the output exactly as if `kubectl` were installed.

## Why this way, and what it costs

ADR 0005 recorded the decision with two options. **Option 1** kept host installs, with a written list of versions to install by hand: nothing new to learn, but drift, per-machine instructions and the antivirus problem all remain. **Option 2**, the toolbox, removes all three, at two costs.

The first cost is **time per call**. Every call starts a container. On the Windows desktop that costs about 2 seconds more than an installed tool. On the Linux laptop, which has a spinning hard disk, the measured cost is about 5 seconds, and an empty `alpine` container costs the same, so the time is Docker starting a container on a slow disk, not the size of our image:

```text
docker run --rm tracestock-toolbox:5c426642f3f1 kubectl version --client   5.1 to 5.7 s
docker run --rm alpine:3.22 true                                           4.9 to 5.4 s
```

That cost shapes the scripts: they make as few tool calls as they can. For example, the certificate check at the end of the start script (Article 10) remembers its result in a file, so on a machine that is already set up it starts no container at all.

The second cost is **size**: the image is about 690 MB. It is built once per Dockerfile change and stays on the machine.

A related option is a **Dev Container**, which runs your editor's whole terminal inside an image. It solves the same problem for interactive work, and the same image could serve as its base later. For scripts that must run unattended, plain `docker run` is simpler.

## What went wrong while building this project

**Two tools could not start on the Windows desktop.** After downloading `kubectl.exe` and `sops.exe`, both failed with `Access is denied`. The antivirus software blocked them. Moving every tool into a Linux container ended the problem for good, because the programs never run on Windows itself. It was the trigger for ADR 0005.

**A new image failed to build because of the network.** On the Linux laptop, a change to the Dockerfile meant a new image, and the build failed twice in a row:

```text
curl -fsSLO "$base/$f"; ... did not complete successfully: exit code: 6
```

Exit code 6 from `curl` means "could not resolve host": for a moment, the name `github.com` did not resolve. The second attempt failed at a different tool, with a different download error. Nothing was wrong with the Dockerfile; GitHub release downloads are occasionally unreliable. The third attempt built the image. Two details made this cheap. Docker caches every finished `RUN` step, so each retry started from the first tool that had not been downloaded yet. And because the build stops at the first error, a failed download could never produce a half-finished image. If `up.ps1` stops at "Building toolbox image", run it again.

**A tool for the browsers came later.** Article 10 needed `certutil` to add our certificate authority to Chrome's and Firefox's own trust stores. Installing it on the laptop would have needed `sudo apt install libnss3-tools` on every machine, which is exactly what the toolbox exists to avoid. Adding `nss-tools` to the `apk add` line was a one-line change; the hash of the Dockerfile changed, and every machine built the new image on its next run.

## Try it yourself

Build a tiny toolbox with one tool, verified by its checksum. Save this as `Dockerfile` in an empty folder:

```dockerfile
FROM alpine:3.22
ARG TARGETARCH
ARG KUBECTL_VERSION=1.35.5
SHELL ["/bin/sh", "-eu", "-c"]
RUN apk add --no-cache curl
RUN base="https://dl.k8s.io/release/v${KUBECTL_VERSION}/bin/linux/${TARGETARCH}"; \
    curl -fsSLO "$base/kubectl"; \
    echo "$(curl -fsSL "$base/kubectl.sha256")  kubectl" | sha256sum -c -; \
    install -m 0755 kubectl /usr/local/bin/kubectl; rm -f kubectl
```

Build it, then run the tool from it with the current folder mounted:

```bash
docker build -t mini-toolbox .
docker run --rm mini-toolbox kubectl version --client
docker run --rm -v "$PWD:/work" -w /work mini-toolbox ls
```

- The build prints `kubectl: OK` from `sha256sum`. Change one character of the version to a release that does not exist, and watch the build fail at the download instead.
- The last command lists your folder from inside the container: that is what the `/work` mount does.

With the project checked out, run a tool the way the scripts do:

```powershell
. deploy/k3d/common.ps1
Invoke-Tool helm @('version', '--short')
Invoke-Tool tofu @('version')
```

The first line builds the image if it is missing; the next two print the pinned versions.

## Summary

- Installing tools on every machine leads to **version drift**, per-machine instructions, and on some machines, **blocked programs**.
- One Docker image holds **every tool at a pinned version**, written in one file in Git. A new machine needs only **Docker, PowerShell 7 and git**.
- Every download is **checked against the publisher's checksum**, and every tool is started once during the build.
- The image tag is a **hash of the Dockerfile**, so a version change rebuilds it once and an unchanged Dockerfile never rebuilds.
- **`Invoke-Tool`** turns a tool call into a short `docker run` with the repository, the local keys and the kubeconfig mounted. On Linux it runs as **your own user**, so the files it writes stay yours.
- The cost is a few seconds per call, which the scripts keep low by making few calls.

## Next

We have every tool, on every machine, at the same version. In the next article we use the first two of them, k3d and kubectl, to build the cluster itself: a two-node Kubernetes running as Docker containers, configured in one file, with image caches on local disk and the fixes that let it survive a reboot.
