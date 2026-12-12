# 1. Containers and Images, Explained for Backend Developers

*Part 1 of the series "Building a Production-Grade Platform on Your Laptop". What an image really is, how it is built in layers, and why the difference between a tag and a digest matters.*

## The problem containers solve

Every backend developer knows this sentence: "It works on my machine." A service runs perfectly on the laptop where it was written, and then fails on the test server. The reasons are always similar. The server has a different version of the runtime. A system library is missing. An environment variable is set differently. A configuration file sits in another folder.

The root cause is that a program never runs alone. It depends on many things around it: an operating system, system libraries, a language runtime, configuration and files. On every machine, these things are slightly different.

A **container** solves this problem by packaging the program **together with everything it needs to run**, apart from the operating system's kernel. The package is called an **image**. When you start an image, you get a running container. Because the image carries its own libraries and runtime, it behaves the same way on your laptop, on a test server and in production.

## Containers and virtual machines

You may know virtual machines (VMs). A virtual machine also packages a program with its environment, so it is natural to ask how a container is different.

A virtual machine contains a **complete operating system**, including its own kernel. A piece of software called a hypervisor pretends to be real hardware, and each VM boots its own kernel on that pretended hardware.

A container contains **only the user-space part**: the files, libraries and programs. All containers on a machine **share the host's kernel**. The kernel keeps them apart with two features:

- **Namespaces** give each container its own view of the system: its own process list, its own network interfaces, its own file system tree. A process in one container cannot see the processes of another container.
- **Control groups (cgroups)** limit how much CPU and memory each container may use.

The diagram below puts the two designs side by side.

```mermaid
flowchart TB
    subgraph vm["Virtual machines"]
        direction TB
        app1["App A"] --> os1["Guest OS + kernel"]
        app2["App B"] --> os2["Guest OS + kernel"]
        os1 & os2 --> hv["Hypervisor"]
        hv --> hw1["Hardware"]
    end
    subgraph ct["Containers"]
        direction TB
        c1["App A + its libraries"] --> k["Shared host kernel<br/>(namespaces, cgroups)"]
        c2["App B + its libraries"] --> k
        k --> hw2["Hardware"]
    end
```

Because a container does not boot a kernel, it starts in a fraction of a second and uses far less memory than a VM. That is why a laptop can run the dozens of containers this series uses.

One consequence is worth remembering: **a Linux container needs a Linux kernel**. On Windows and macOS, Docker Desktop runs a small, hidden Linux virtual machine, and all your containers run inside it. You rarely notice this, but it explains some surprises later in the series, for example around networking.

## What an image really is

An image is not one big file. It is a **stack of layers**, plus a little metadata that says how to run it.

- A **layer** is a set of file changes: files added, changed or deleted, compared with the layer below. Each layer is stored as a compressed archive.
- The **configuration** says which program to start, as which user, with which environment variables and which working directory.
- The **manifest** is a short list that ties it together: "this image consists of these layers, in this order, and this configuration".

When a container starts, the layers are stacked on top of each other, and the container sees the combined result as one file system. A thin, writable layer is added on top for the container's own changes. When the container is deleted, that writable layer disappears, and the image itself never changes.

Here are the layers of the web service from this series, the TraceStock ingestion API, simplified to one box per part (the real base image has a few more layers):

```mermaid
flowchart BT
    l1["Layer 1: a minimal Ubuntu file system<br/>(base image)"] --> l2["Layer 2: the .NET runtime<br/>(base image)"]
    l2 --> l3["Layer 3: our compiled application"]
    l3 --> rw["Writable layer<br/>(per running container, thrown away at the end)"]
```

Layers bring two big advantages.

**They are shared.** If ten of your images use the same base image, the base layers are stored and downloaded only once. A registry and a machine compare layers by their content hash, and skip any layer they already have. You can see this when you push an image a second time:

```text
68fe9bff2ad4: Layer already exists
```

**They make builds fast.** When you rebuild an image and only your application changed, only the top layer is rebuilt. The large base layers are reused from a cache.

## Building an image with a Dockerfile

The most common way to build an image is a **Dockerfile**: a short text file with instructions, read from top to bottom. Instructions that change files, such as `RUN` and `COPY`, each add a layer. Other instructions, such as `USER` and `ENTRYPOINT`, only change the image's configuration.

Here is a real Dockerfile from the project. It builds a tiny Python image that the project uses to check its image builder:

```dockerfile
# Smallest image that exercises the builder end to end: a base pull through the cache, a RUN step
# inside rootless BuildKit, a non-root user and a Python entrypoint (ADR 0011).
FROM python:3.13-slim
RUN useradd --uid 10001 --no-create-home --shell /usr/sbin/nologin app
COPY app.py /app/app.py
USER 10001
ENTRYPOINT ["python", "/app/app.py"]
```

Let us read it line by line.

- **The two comment lines** start with `#`. They are ignored by the builder and explain why the file exists.
- **`FROM python:3.13-slim`** chooses the **base image**: the image we build on top of. Here it is the official Python 3.13 image in its "slim" variant, which contains a small Debian Linux system and the Python interpreter. Every layer of the base image becomes part of our image. Almost every Dockerfile starts with `FROM`.
- **`RUN useradd --uid 10001 --no-create-home --shell /usr/sbin/nologin app`** runs a command **during the build**, inside a temporary container, and saves the resulting file changes as a new layer. This command creates a user named `app` with the number 10001. `--no-create-home` skips the home folder, and `--shell /usr/sbin/nologin` means nobody can log in as this user. We need this user for the `USER` line below.
- **`COPY app.py /app/app.py`** copies a file from your computer (the **build context**, the folder you build from) into the image. This adds a layer that contains only that file.
- **`USER 10001`** sets the user that the container runs as. Without this line, the program would run as `root`, the all-powerful administrator account. If an attacker ever took control of the program, running as an ordinary user limits what they can do. Running as non-root is one of the simplest and most important security habits for containers.
- **`ENTRYPOINT ["python", "/app/app.py"]`** says which program to start when a container is created from the image. The list form (with square brackets) starts the program directly, without a shell in between, so signals such as "stop" reach your program correctly.

And here is the program itself, `app.py`:

```python
import platform

print(f"TraceStock BuildKit check: Python {platform.python_version()}")
```

It imports Python's `platform` module and prints the Python version, so you can see that the container really runs Python.

To build and run this image yourself, you would use two commands:

```bash
docker build -t buildkit-check:local deploy/buildkit/check
docker run --rm buildkit-check:local
```

- `docker build` reads the Dockerfile in the folder `deploy/buildkit/check` and builds the image. `-t buildkit-check:local` gives the result a name (more on names below).
- `docker run` creates a container from the image and starts it. `--rm` deletes the container when it exits, so stopped containers do not pile up.

The output is one line, for example `TraceStock BuildKit check: Python 3.13.x`.

## Building an image without a Dockerfile

A Dockerfile is not the only way to build an image. Some language tools can build images by themselves, because an image is, in the end, just layers plus a configuration. The .NET SDK is one of them. This project's web service has no Dockerfile at all. Instead, its project file, `Ingestion.Api.csproj`, contains three settings:

```xml
<RootNamespace>TraceStock.Ingestion.Api</RootNamespace>
<!-- `dotnet publish /t:PublishContainer` builds the image; no Dockerfile. Ubuntu chiseled:
     no shell, non-root (ADR 0009). -->
<ContainerRepository>tracestock/ingestion-api</ContainerRepository>
<ContainerFamily>noble-chiseled</ContainerFamily>
```

- **`RootNamespace`** is an ordinary .NET setting for the code's namespace. It has nothing to do with containers.
- **The comment** tells the reader that this file, not a Dockerfile, controls the image.
- **`ContainerRepository`** is the image's name inside a registry, without the version. It becomes `tracestock/ingestion-api`.
- **`ContainerFamily`** chooses the variant of Microsoft's base image. `noble-chiseled` means Ubuntu 24.04 ("Noble"), "chiseled" down to only the files .NET needs. We come back to chiseled images below.

The build command is:

```bash
dotnet publish src/Ingestion.Api -c Release /t:PublishContainer
```

- `dotnet publish` compiles the application in `src/Ingestion.Api` for release (`-c Release`).
- `/t:PublishContainer` asks the SDK to also build an image. The SDK downloads the base image layers from Microsoft's registry, adds one layer with the compiled application, writes the configuration (the start command, the user, the port), and stores the result. No Docker engine is needed for this.

The output names the base image it chose:

```text
Building image 'tracestock/ingestion-api' with tags 'base-check2' on top of base image
'mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra'.
```

The `-extra` suffix appears because the application keeps culture support (time zones, number and date formats), which needs an extra library. The SDK picks the right variant by itself.

Building without a Dockerfile matters later in the series. In Part 4 our build machines run without Docker, for security reasons, and this SDK feature is what makes that possible for .NET services.

## Registries: where images live

A **registry** is a server that stores images, as a package feed stores libraries. Docker Hub is the best-known public registry. Microsoft publishes its images on `mcr.microsoft.com`. In this series we run our own private registry, called Harbor, in Article 12.

A full image name has up to four parts:

```text
harbor.localhost:9443 / tracestock / ingestion-api : sha-a1d2908-r2
└──── registry ─────┘   └project┘   └ repository ┘   └─── tag ────┘
```

- The **registry** is the server's address. When it is missing, Docker assumes Docker Hub. That is why `python:3.13-slim` works without an address: it really means `docker.io/library/python:3.13-slim`.
- The **project** (or namespace) groups related images.
- The **repository** holds all versions of one image.
- The **tag** names one version.

Moving images between your machine and a registry uses two commands:

```bash
docker push harbor.localhost:9443/library/busybox:smoke
docker pull harbor.localhost:9443/library/busybox:smoke
```

`docker push` uploads the image's layers and manifest, skipping layers the registry already has. `docker pull` downloads them. When Kubernetes starts a container on a machine, it pulls the image in exactly the same way.

## Tags and digests

This is the most important idea in this article, and it is easy to miss.

A **tag** is a **name that points to an image**, like a branch name in Git. `latest`, `3.13-slim` and `sha-a1d2908-r2` are tags. A tag can be **moved**: anyone with write access to the registry can push a different image under the same tag. Yesterday's `python:3.13-slim` and today's `python:3.13-slim` are often different images, because the Python team rebuilds them with security fixes.

A **digest** is the **SHA-256 hash of the image's manifest**, for example:

```text
sha256:66a6306db78bf2dbf3487f293aa8d6990d8e506fdffab9cc43fe422becf886e4
```

Because the manifest lists the hashes of every layer, the digest identifies the image's **exact content**. If one byte in one layer changes, the digest changes. A digest can therefore **never be moved**: it is not a name, it is a fingerprint.

```mermaid
flowchart LR
    tag["Tag: python:3.13-slim<br/>(a movable name)"] -->|"today"| d2["Digest sha256:9f3c…<br/>(the rebuilt image)"]
    tag -.->|"last week"| d1["Digest sha256:4b1a…<br/>(an older image)"]
    d1 --> c1["Exact content A"]
    d2 --> c2["Exact content B"]
```

You can refer to an image by digest instead of by tag, using `@`:

```bash
docker pull harbor.localhost:9443/tracestock/ingestion-api@sha256:66a6306d...
```

Two rules follow from this, and the series uses both.

**Sign and verify by digest.** In Article 15, the build pipeline signs each image. It signs the digest, not the tag, because a signature on a tag would say nothing about whatever image the tag points to tomorrow.

**Never reuse a tag for different content in your own pipeline.** This project's pipeline gives every build a unique tag made of the Git commit and the build number:

```bash
tag="sha-${GITHUB_SHA::7}-r${GITHUB_RUN_NUMBER}"
```

- `${GITHUB_SHA::7}` is the first seven characters of the Git commit, so the tag tells you which code is inside.
- `${GITHUB_RUN_NUMBER}` is the build's sequence number, so a rebuild of the same commit (for example, to pick up a patched base image) still gets a new, unique tag.

The result looks like `sha-a1d2908-r2`. Nobody can confuse two builds, and every tag points to exactly one image forever.

## Base images: smaller is safer

Every image inherits everything inside its base image, including any security problems in it. So the choice of base image matters.

A typical full Linux base image contains a shell, a package manager and hundreds of tools. Your web service uses none of them. But if an attacker manages to run code inside your container, those tools help them: a shell to run commands, a package manager to install more tools, network utilities to explore.

**Minimal base images** remove everything the application does not need. This project uses Ubuntu **chiseled** images for .NET: they contain the C library, the .NET runtime, certificates and little else. There is no shell at all. You can test that yourself. Trying to start a shell in the image fails:

```text
exec: "sh": executable file not found in $PATH
```

For an attacker, that is a dead end. For you, it means a smaller image (about 70 MB for the ingestion API) and fewer packages that can contain known vulnerabilities.

Chiseled .NET images also **run as a non-root user by default**, with the user number 1654. You can check it on the project's image:

```bash
docker image inspect tracestock/ingestion-api:base-check --format '{{.Config.User}}'
```

The output is `1654`. Article 16 compares several base images with real vulnerability scans.

## Running a container

When you start a container, you usually set three things: a name for the image, which ports to open, and some configuration.

```bash
docker run --rm -p 127.0.0.1:5199:8080 -e Build__Version=local-test tracestock/ingestion-api:base-check
```

- `--rm` removes the container when it stops.
- `-p 127.0.0.1:5199:8080` **publishes** a port. Inside the container, the web service listens on port 8080. This option forwards port 5199 on your computer to it. The `127.0.0.1` part means "only from this computer": nobody on your network can reach it. Article 9 explains why that matters.
- `-e Build__Version=local-test` sets an **environment variable** inside the container. Environment variables are the standard way to configure a container from the outside, so the same image can run with different settings in different places. This particular variable is read by the service and shown in its answer.
- The last argument is the image to run.

Now `curl http://127.0.0.1:5199/hello` answers with a short JSON message that includes `"version": "local-test"`.

## What went wrong while building this project

Real problems teach more than perfect examples. Here are two we hit that are about images and registries.

**A push that the registry rejected.** Our private registry uses an HTTPS certificate signed by our own certificate authority (Article 10). The first time we pushed an image to it, the push failed:

```text
failed to fetch oauth token: Post "https://harbor.localhost:9443/service/token":
tls: failed to verify certificate: x509: certificate signed by unknown authority
```

A registry login uses a token: the client first asks the registry's token service for permission, then uploads. Docker did not trust our certificate authority, so it refused to talk to the token service. The fix was to add the authority to the computer's trusted certificates and restart Docker. Lesson: **a client must trust the registry's certificate**, and that applies to every tool that pushes or pulls.

**The same tag, different content.** Our .NET service is built on the base image tag `10.0-noble-chiseled-extra`. When we first scanned our image, the scanner reported 37 known vulnerabilities, all inside the base image. A few days later, without any change to our code or to the tag we used, a rebuild reported 29. Microsoft had published a patched image under the **same tag**. This is good news for security, and it is exactly why a tag cannot prove what is inside an image. Lesson: **a tag tells you the intent, a digest tells you the content**. That is also why our pipeline gives every build its own tag and signs the digest.

## Try it yourself

If you have Docker installed, these commands show everything from this article on any public image:

```bash
docker pull python:3.13-slim
docker image inspect python:3.13-slim --format '{{json .RootFS.Layers}}'
docker image inspect python:3.13-slim --format '{{index .RepoDigests 0}}'
docker history python:3.13-slim
docker run --rm python:3.13-slim python -c "print('hello from a container')"
```

- The first command downloads the image.
- The second prints the hashes of its layers.
- The third prints its digest: the name plus `@sha256:...`.
- The fourth shows which instruction created each layer, and how big it is.
- The fifth starts a container, runs one line of Python, and removes the container.

## Summary

- A **container** packages a program with everything it needs except the kernel, so it runs the same everywhere.
- An **image** is a stack of **layers** plus a configuration and a manifest. Layers are shared and cached.
- A **Dockerfile** builds an image step by step. Some tools, such as the .NET SDK, can build images without one.
- A **registry** stores images. A full name is registry, project, repository and tag.
- A **tag** is a movable name. A **digest** is a fingerprint of the exact content. Sign by digest, and never reuse a tag for different content.
- **Small, non-root base images** reduce what an attacker can do and how many vulnerabilities you inherit.

## Next

Images are the "what". In the next article we look at the "where and how": Kubernetes, the system that starts containers from images, restarts them when they fail, and connects them to each other. We meet pods, deployments, services and ingress, and run our first commands against a cluster.
