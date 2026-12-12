# Building a Production-Grade Platform on Your Laptop

*A beginner's series on Kubernetes, GitOps, observability and secure delivery, built step by step with real code.*

## Who this series is for

This series is for developers who can write and run a backend service, but who have not yet worked with the tools that run services in production today: containers, Kubernetes, GitOps, observability and signed release pipelines. You do not need any cloud experience. You do not need a cloud account either, because everything in this series runs on one laptop.

By the end of the series you will have built a small but complete platform, and you will understand why each part exists. You will also be able to build a similar platform for your own projects, because every step shows the real code and explains it line by line.

## Why build a platform at all?

Imagine you have written a web service. On your laptop, you start it with one command, and it works. Now you want other people to use it. Very quickly, a list of new questions appears:

- How do you start the service on a server, and restart it when it crashes?
- How do you update it without downtime, and roll back when an update is broken?
- How do you know that the code running on the server is exactly the code you reviewed?
- How do you see what the service is doing when a user reports that it is slow?
- How do you keep passwords and keys out of your source code, but still available to the service?
- How do you make sure that nobody, not even you, changes the server by hand and forgets about it?

A **platform** is the set of tools that answers these questions once, for every service you will ever run on it. This series builds that platform from the ground up.

## What we will build

The platform in this series is the first phase of a larger open project called **TraceStock**, an inventory planning system. You do not need to know anything about inventory planning: in this series, TraceStock's only service is a small web API that answers `GET /hello`. What matters is everything around it.

The diagram below shows the whole platform. Do not worry if most of the names are new to you. Each box gets its own article, and by the last article every arrow in this picture will be familiar.

```mermaid
flowchart TB
    dev["Developer: git push"] --> gh["GitHub repository<br/>(the single source of truth)"]
    gh -->|"starts a job"| ci["CI runners inside the cluster<br/>test, build, sign"]
    ci -->|"pushes the image"| harbor[("Harbor<br/>private registry and scanner")]
    ci -->|"commits the new version"| gh
    gh -->|"is watched by"| argo["Argo CD"]
    argo -->|"applies the change"| k8s["Kubernetes cluster on the laptop"]
    harbor -->|"provides the signed image"| k8s
    k8s --> app["The web service"]
    app -->|"metrics, logs, traces"| obs["Observability:<br/>Prometheus, Loki, Tempo, Grafana"]
    tofu["OpenTofu and encrypted secrets"] -->|"start the cluster's tools"| argo
```

One sentence describes how the whole system works:

> **You change Git, and machines make the running system match Git.**

Nobody logs into the cluster to change it by hand. Not a developer, and not even the build pipeline. This idea is called **GitOps**, and it shapes every decision in the series.

## What happens when you change one line of code

To make the diagram concrete, here is what happens after you change one line of the web service and push the change to GitHub. Every step is explained in detail later in the series.

1. **GitHub sees the push** and starts the release workflow.
2. **A build machine inside your cluster** picks up the job. It runs inside Kubernetes, so it can reach the private registry on your laptop.
3. **The build machine runs the tests**, builds a container image of the service, and uploads it to the registry.
4. **The registry scans the image** for known security problems and records a list of everything inside it.
5. **The build machine signs the image** with a private key, so that nobody can later swap it for another image.
6. **The build machine writes the new version number into Git** as a small commit.
7. **Argo CD notices the new commit** within 30 seconds and updates the cluster.
8. **Kubernetes starts the new version.** Before the cluster's machine receives the image, the registry checks the signature, and it refuses unsigned images.
9. **Kubernetes waits until the new version reports that it is healthy**, then sends it traffic and stops the old version.
10. **You call the service.** Its answer contains the new version number, and the observability tools show exactly how the request was handled.

On the reference project, this whole loop takes about two and a half minutes, and one script checks every step automatically.

## The tools at a glance

Here is every tool the series uses, with the question it answers. A familiar comparison is given for each, in case you have met something similar before.

| Tool | The question it answers | Similar to |
|---|---|---|
| **Docker** | How do I package a program with everything it needs? | A self-contained installer |
| **Kubernetes** (k3s, run by k3d) | How do I run, restart and update programs from a description? | A process supervisor plus a load balancer |
| **Helm** | How do I fill in Kubernetes files from settings? | A template engine for configuration files |
| **OpenTofu** | How do I create infrastructure from code? | A setup script that remembers what it created |
| **Argo CD** | How do I keep the cluster equal to Git, all the time? | A background job that fixes differences |
| **cert-manager** | How do I get HTTPS certificates, and renew them? | An automatic certificate office |
| **Prometheus, Loki, Tempo, Grafana** | How do I see numbers, logs and request journeys? | A dashboard over three kinds of records |
| **OpenTelemetry** | How does a service report those records in a standard way? | A logging library, extended to metrics and traces |
| **Harbor** | Where do my images live, and are they safe? | A private package feed with a security check |
| **SOPS and age** | How do I keep secrets in Git without exposing them? | An encrypted password file |
| **GitHub Actions and Actions Runner Controller** | How do I build and test every change? | A build server |
| **Cosign** | How do I prove an image came from my pipeline? | A digital signature on a document |

## How the series is organised

The series has eighteen articles in five parts. Each article builds on the previous ones, so reading them in order works best.

**Part 1: Foundations**

1. Containers and Images, Explained for Backend Developers
2. Kubernetes from Zero: Pods, Deployments, Services and Ingress
3. One Toolbox for Every Machine: Pinned CLIs in a Docker Image
4. A Real Kubernetes Cluster on Your Laptop with k3d

**Part 2: Infrastructure as code and GitOps**

5. Secrets That Travel Safely: SOPS and age
6. Infrastructure as Code with OpenTofu: Your First Module
7. Helm Charts Demystified: Templates, Values and Helpers
8. GitOps with Argo CD: Let Git Run Your Cluster

**Part 3: Platform services**

9. Networking Without Exposure: Loopback, Ingress and DNS Tricks
10. HTTPS on Localhost: Running Your Own Certificate Authority
11. Observability 101: Metrics, Logs and Traces with OpenTelemetry
12. Your Own Container Registry: Harbor, Scanning and SBOMs

**Part 4: CI/CD and supply-chain security**

13. CI Runners Inside Kubernetes: Actions Runner Controller and GitHub Apps
14. Your First Service on the Platform: .NET, Health Probes and Hardened Pods
15. A Signed Release Pipeline: Build Without Docker, Sign with Cosign, Deploy Through Git
16. Supply-Chain Security: Vulnerability Scans, Base Images and Privileged Containers

**Part 5: Putting it together**

17. End to End: A One-Command Demo and the Lessons Learned

Each article needs only the ones before it. The toolbox comes before the cluster because every command runs in it; secrets come before OpenTofu because OpenTofu reads them; and the service comes right before the pipeline that builds it.

## How each article works

Every article follows the same structure, so you always know where to look:

- **The concepts first.** New words are explained before they are used.
- **The real code.** Each file is taken from the working project and explained line by line: what the line does, and why it is needed.
- **What happens, step by step.** A short trace of the moving parts, so the tools stop feeling like magic.
- **What went wrong.** Real problems we hit while building the platform, with the real error messages and the fixes. These are often the most useful parts.
- **Try it yourself.** Commands you can run to check that your own setup works.

## What you need

- **A computer with at least 16 GB of RAM.** The finished platform uses about 3.5 GB while idle, and more while it builds.
- **Docker.** Docker Desktop on Windows or macOS, or Docker Engine on Linux.
- **PowerShell 7 and git.** PowerShell runs on Windows, macOS and Linux. The project's helper scripts are written in it.
- **A GitHub account.** The build pipeline runs on GitHub Actions.
- **About 30 GB of free disk space** for images and caches.

Every other tool, from Kubernetes to OpenTofu, runs inside a container, so you install nothing else. Article 3 explains how that works.

## A note on the design decisions

Every important choice in this series was written down as a short **architecture decision record** (ADR): the problem, at least two options with their advantages and costs, the decision, and its consequences. When an article says "we chose X", it also tells you what the alternative was and why we did not take it. You may make a different choice for your own project, and that is fine. The goal is that you understand the trade-off well enough to decide for yourself.

## Next

In the first article, we start at the very bottom of the stack: what a container image really is, why it is built in layers, and the difference between a tag and a digest. That difference turns out to matter a great deal when we sign images in Part 4.
