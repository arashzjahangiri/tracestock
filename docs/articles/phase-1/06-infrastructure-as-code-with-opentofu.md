# 6. Infrastructure as Code with OpenTofu: Your First Module

*Part 6 of the series "Building a Production-Grade Platform on Your Laptop". How to describe infrastructure in files, let a tool create it, and run that tool again and again without breaking anything. With the real bootstrap code of a working platform.*

## Three ways to set up a system

Imagine you need a namespace, a password and a secret in your new cluster. There are three ways to get them.

The first way is by hand. You type commands, or click through a web console, and the result exists. Nobody can tell later exactly what was done, and nobody can repeat it reliably on a second machine.

The second way is a script: a list of commands in a file. That is repeatable, but only from an empty start. Run it twice, and the second run fails because the namespace already exists, or worse, it creates a second copy of something. A script describes **steps**, and steps depend on where you start.

The third way is **declarative**. You write down **what should exist**, not how to create it. A tool compares your description with what really exists and makes only the changes needed. Run it twice, and the second run does nothing, because everything already matches. This idea should sound familiar: it is the desired-state idea from Article 2, applied to infrastructure. It is called **infrastructure as code**, and in this project the tool is **OpenTofu**.

## What OpenTofu is

OpenTofu is an open-source tool that reads files describing infrastructure and makes reality match them. It started in 2023 as a community fork of Terraform, when Terraform's licence changed and was no longer open source. It is now run by the Linux Foundation. The file format, the commands and most providers are the same, so almost everything you read about Terraform applies to OpenTofu, and the command is `tofu` instead of `terraform`.

OpenTofu itself knows nothing about Kubernetes, clouds or passwords. That knowledge comes from **providers**: plug-ins that each manage one kind of system. This project uses five of them: one for Kubernetes objects, one for Helm charts, one that generates random passwords, one that decrypts secrets, and one for the Harbor registry.

## What OpenTofu does in this project, and what it does not

A newcomer might expect OpenTofu to install the whole platform. It deliberately does not. The project's second architecture decision, ADR 0002, gives OpenTofu only one job: **bootstrap**. It installs Argo CD, gives it the few secrets that cannot come from Git, and points it at the repository. From then on, Argo CD installs everything else from Git (Article 8).

```mermaid
flowchart LR
    tofu["OpenTofu<br/>(runs once per cluster)"] -->|"installs"| argo["Argo CD"]
    tofu -->|"creates"| secrets["Secrets that cannot<br/>live in Git as plain text"]
    tofu -->|"creates"| root["Root application:<br/>'install deploy/gitops/apps'"]
    git[("Git repository")] -->|"read by"| argo
    argo -->|"installs and keeps in sync"| platform["The rest of the platform:<br/>cert-manager, Harbor, monitoring,<br/>CI runners, our services"]
```

Why split the work like this? Something has to install Argo CD before Argo CD can install anything, so a bootstrap step is unavoidable. Keeping that step small means almost all of the platform is managed in one way, through Git, with Argo CD watching it continuously. OpenTofu runs only when a cluster is created, while Argo CD corrects drift every few seconds.

## Your first module, line by line

A **module** is simply a folder of `.tf` files that OpenTofu reads together. The project's module is `deploy/tofu`. The smallest complete example in it is `grafana.tf`, which gives the Grafana dashboard (Article 11) a stable administrator password. Here is the whole file:

```hcl
# Grafana's admin login. Without it the chart renders a new random password on every Argo CD
# refresh, which changes the Secret, replaces the pod and logs everyone out.

resource "kubernetes_namespace_v1" "observability" {
  metadata {
    name = "observability"
  }
}

resource "random_password" "grafana_admin" {
  length  = 24
  special = false
}

resource "kubernetes_secret_v1" "grafana_admin" {
  metadata {
    name      = "grafana-admin"
    namespace = kubernetes_namespace_v1.observability.metadata[0].name
  }

  data = {
    admin-user     = "admin"
    admin-password = random_password.grafana_admin.result
  }
}
```

The language is called **HCL**. Its main building block is the **resource**: one thing that should exist. Let us read the file from the top.

- **The comment** explains why this file exists. It is a real bug, told at the end of this article.
- **`resource "kubernetes_namespace_v1" "observability"`** declares a resource. The first label is the **resource type**, which tells OpenTofu which provider handles it: anything starting with `kubernetes_` belongs to the Kubernetes provider. The second label, `observability`, is a **local name** used only inside OpenTofu, to refer to this resource from elsewhere.
- **`metadata { name = "observability" }`** is the body: the namespace's name in the cluster. It is the same field you would write in a Kubernetes YAML file, in HCL syntax.
- **`resource "random_password" "grafana_admin"`** asks the `random` provider for a password. **`length = 24`** sets its length, and **`special = false`** leaves out special characters, which some programs handle badly. The password is generated **once** and remembered. Later runs reuse it instead of creating a new one.
- **`resource "kubernetes_secret_v1" "grafana_admin"`** creates a Kubernetes Secret named `grafana-admin`.
- **`namespace = kubernetes_namespace_v1.observability.metadata[0].name`** is a **reference**. Instead of typing the namespace name again, it reads it from the namespace resource above. This does two things. The name is written in one place only, and OpenTofu learns that the secret **depends on** the namespace, so it creates the namespace first.
- **`data = { ... }`** is the content of the secret. **`random_password.grafana_admin.result`** is another reference: the generated password.

There is no step that says "first create the namespace, then generate the password, then create the secret". OpenTofu works out the order by itself, from the references:

```mermaid
flowchart LR
    ns["kubernetes_namespace_v1<br/>.observability"] --> secret["kubernetes_secret_v1<br/>.grafana_admin"]
    pw["random_password<br/>.grafana_admin"] --> secret
```

Resources that do not depend on each other, like the namespace and the password here, are created in parallel.

## Providers and versions

OpenTofu has to know which providers to download, and which versions. That lives in `versions.tf`:

```hcl
terraform {
  required_version = ">= 1.10"

  required_providers {
    helm = {
      source  = "hashicorp/helm"
      version = "~> 3.1"
    }
    kubernetes = {
      source  = "hashicorp/kubernetes"
      version = ">= 2.36"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.7"
    }
    sops = {
      source  = "carlpett/sops"
      version = "~> 1.2"
    }
  }
}

provider "kubernetes" {
  config_path    = pathexpand(var.kubeconfig_path)
  config_context = var.kube_context
}
```

- **`terraform { ... }`** is the settings block. OpenTofu keeps the keyword `terraform` for compatibility.
- **`required_version = ">= 1.10"`** refuses to run with an older OpenTofu. The project uses version 1.13.11.
- **`required_providers`** lists each provider with its **`source`**, an address in the provider registry, and a **`version`** constraint.
- **`"~> 3.1"`** means "3.1 or newer, but below 4.0": accept bug fixes and new features, but never a new major version, which may break things. **`">= 2.36"`** is looser: any version from 2.36 on.
- **`provider "kubernetes" { ... }`** configures the provider: which cluster to talk to. **`config_path`** is the kubeconfig file from Article 4, and **`config_context`** picks our cluster in it. Both come from variables, which we look at next. **`pathexpand`** turns `~` into the home folder.

Constraints still allow a range of versions. The exact versions that were chosen are written to a file named `.terraform.lock.hcl`, together with checksums of the downloads. That file is committed to Git, so every machine uses exactly the same provider builds.

## Variables

Values that may differ between machines or environments are **variables**. Here are two from `variables.tf`:

```hcl
variable "kubeconfig_path" {
  description = "Kubeconfig file that holds the target cluster."
  type        = string
  default     = "~/.kube/config"
}

variable "target_revision" {
  description = "Branch, tag or commit that Argo CD syncs."
  type        = string
  default     = "main"
}
```

- **`description`** documents the variable. Write one for every variable; it is the only explanation most readers will see.
- **`type = string`** makes OpenTofu reject a value of the wrong type.
- **`default`** is used when nobody provides a value.

The code reads a variable as `var.kubeconfig_path`. A value can be given on the command line, in a file, or through an environment variable named `TF_VAR_` plus the variable's name. The project's start script uses the last method: our tools run in a container, where the kubeconfig sits in a different place, so the script sets `TF_VAR_kubeconfig_path=/tb/.tracestock/kubeconfig`. The code stays the same, and only the environment changes.

## Installing Argo CD with a Helm chart

The most important resource in the module installs Argo CD. Argo CD is distributed as a **Helm chart**, a package of Kubernetes files with settings (Article 7 explains Helm in detail). The Helm provider installs charts from OpenTofu. This is from `main.tf`:

```hcl
resource "helm_release" "argo_cd" {
  name             = "argo-cd"
  namespace        = "argocd"
  create_namespace = true
  repository       = "https://argoproj.github.io/argo-helm"
  chart            = "argo-cd"
  version          = "10.20.4"
  values           = [file("${path.module}/values/argo-cd.yaml")]

  set = [
    {
      name  = "configs.repositories.tracestock.url"
      value = var.repo_url
    }
  ]

  set_sensitive = [
    {
      name  = "configs.repositories.tracestock.sshPrivateKey"
      value = local.secrets["argocd.repo_ssh_private_key"]
    }
  ]
}
```

- **`name`** is the name of this installation, called a **release**.
- **`namespace`** and **`create_namespace = true`** install it into the namespace `argocd`, creating the namespace if needed.
- **`repository`**, **`chart`** and **`version`** say where the chart comes from and which exact version to install. The version is pinned, as always.
- **`values = [file(...)]`** passes a settings file to the chart. `path.module` is the folder of the module, so the path works from anywhere.
- **`set`** overrides one setting directly: the address of our Git repository, taken from a variable.
- **`set_sensitive`** does the same for a secret value: the SSH key Argo CD uses to read the private repository. OpenTofu hides values passed this way in its output, so the key never appears on screen or in logs.

The SSH key comes from **`local.secrets`**. That name is defined in `secrets.tf`:

```hcl
data "sops_file" "platform" {
  source_file = "${path.module}/../../secrets/platform.enc.yaml"
}

locals {
  secrets = data.sops_file.platform.data
}
```

- **`data "sops_file" "platform"`** is a **data source**. A resource creates something, while a data source only **reads** something that already exists. This one reads the encrypted file `secrets/platform.enc.yaml` and decrypts it. Article 5 explains how the encryption works.
- **`locals { secrets = ... }`** defines a **local value**: a short name for an expression, used in many places. Every file in the module can now write `local.secrets["..."]` instead of the long data source path.

## State: how OpenTofu remembers

How does OpenTofu know, on the second run, that the password already exists and must not be generated again? It keeps a record of everything it has created, called the **state**. In this project, the state is a file named `terraform.tfstate` inside the module folder.

You can list what the state contains with `tofu state list`. Here is the real list for the running cluster:

```text
data.sops_file.platform
helm_release.argo_cd
helm_release.root_app
kubernetes_namespace_v1.arc_runners
kubernetes_namespace_v1.cert_manager
kubernetes_namespace_v1.harbor
kubernetes_namespace_v1.observability
kubernetes_secret_v1.arc_github_app
kubernetes_secret_v1.ci_signing
kubernetes_secret_v1.grafana_admin
kubernetes_secret_v1.harbor
kubernetes_secret_v1.root_ca
random_password.grafana_admin
random_password.harbor["admin"]
random_password.harbor["core"]
...
```

Each line is one object, by type and local name. `random_password.harbor["admin"]` shows a resource created several times from one block, one per key; the module generates all of Harbor's internal passwords this way.

The state has one property you must never forget: **it contains secrets in plain text**, such as the generated passwords. That is why `*.tfstate` is listed in the project's `.gitignore` and never reaches Git. On a single laptop a local file is fine. A team keeps the state in a shared, encrypted, locked storage, called a **remote backend**, so that two people never run OpenTofu against the same infrastructure at the same time with different records.

## The workflow: init, plan, apply

Working with OpenTofu always follows the same three commands.

```bash
tofu init
tofu plan
tofu apply
```

- **`tofu init`** prepares the folder: it downloads the providers listed in `versions.tf`, at the versions in the lock file. Run it once, and again whenever providers change.
- **`tofu plan`** compares the code, the state and the real infrastructure, and prints what it **would** change. It changes nothing. Read it before every apply.
- **`tofu apply`** shows the same plan, asks for confirmation, and then makes the changes. The project's script passes `-auto-approve`, because it runs without a person at the keyboard, on a cluster it has just created.

```mermaid
flowchart LR
    code["Your .tf files<br/>(what should exist)"] --> plan{"tofu plan:<br/>compare"}
    state[("State<br/>(what was created)")] --> plan
    real["Real infrastructure<br/>(what exists now)"] --> plan
    plan -->|"differences"| apply["tofu apply:<br/>change only those"]
    apply --> state
    apply --> real
```

When I ran `tofu plan` on the running cluster while writing this article, I expected "No changes". It found one:

```text
                    "syncPolicy":
                      "automated":
                        "prune": true
                        "selfHeal": true
              +       "retry":
              +         "backoff":
              +           "duration": "15s"
              +           "factor": 2
              +           "maxDuration": "3m"
              +         "limit": 12

Plan: 0 to add, 1 to change, 0 to destroy.
```

The lines with `+` are settings that exist in the code but not yet in the cluster. They are a fix from two days earlier, described at the end of this article. The fix was committed and tested on a freshly created cluster, but this older cluster never received it, because the start script runs `tofu apply` only when it creates a cluster. Every other object in the state matched exactly. This is the value of `plan`: it tells you precisely how far reality is from the code, before anything is touched.

## A second module for things that do not exist yet

Some things can only be configured after the platform is running. The Harbor registry is an example: its project and its CI user can only be created once Harbor itself is up, and Harbor is installed by Argo CD, after OpenTofu's first run. So the project has a second, small module, `deploy/tofu/harbor`, which the start script runs once Harbor reports healthy.

It needs Harbor's admin password, which the first module generated. It reads it from the first module's state:

```hcl
data "terraform_remote_state" "platform" {
  backend = "local"
  config = {
    path = "${path.module}/../terraform.tfstate"
  }
}

provider "harbor" {
  url      = var.harbor_api_url
  username = "admin"
  password = data.terraform_remote_state.platform.outputs.harbor_admin_password
  ...
}
```

- **`data "terraform_remote_state"`** reads another module's state, but only the values that module chose to publish as **outputs**.
- The first module publishes the password with an `output` block in `secrets.tf`, marked `sensitive = true` so that it is never printed by accident.
- **`provider "harbor"`** then logs in to Harbor with it.

The same module creates the CI robot account with a newer OpenTofu feature, a **write-only** argument:

```hcl
resource "harbor_robot_account" "ci" {
  name              = "ci"
  secret_wo         = random_password.ci_robot.result
  secret_wo_version = 1
  ...
}
```

- **`secret_wo`** is sent to Harbor but **never stored in the state**. It is one secret fewer in a file full of secrets.
- **`secret_wo_version`** is how you rotate it. Because the value is not stored, OpenTofu cannot see whether it changed, so you raise the version number to tell it to send a new one.

## What went wrong while building this project

**Everyone was logged out of Grafana, again and again.** Grafana's Helm chart can generate its own admin password. It does so while rendering the chart, and Argo CD renders the chart again on every refresh. Each render produced a new random password, which changed the Secret, which replaced the Grafana pod and ended every login session. The fix is the `grafana.tf` file from the start of this article. The password is generated once, by OpenTofu, and kept in the state; the chart is told to use the existing Secret. Harbor's chart had the same problem with seven internal secrets, and got the same fix in `secrets.tf` (ADR 0003). The general lesson: **anything random must be generated once and stored, never on every render**.

**A fresh cluster stayed half installed on a slow machine.** On a machine with 4 CPUs, the first start of the monitoring stack took more than 20 minutes to become healthy. Argo CD tried to sync the root application, failed because a dependency was not ready, retried a few times, and then gave up. And Argo CD never retries a failed automatic sync of the same commit, so the cluster stayed stuck until someone pushed a new commit. The fix is the `retry` block that `plan` showed above: 12 attempts, starting at 15 seconds and doubling up to 3 minutes each, which covers about 30 minutes in total.

**A fix that did not reach a running cluster.** That same fix shows the gap you saw in the plan output. Code that only runs at creation time does not reach existing environments by itself. The honest options are to run `tofu apply` by hand after such a change, or to let the start script run it on every start. The trade-off is time: a full plan takes noticeably longer than the few seconds the healthy path takes today.

## Try it yourself

You need the `lab` cluster from Article 4. If you removed it, create it again with the same `my-cluster.yaml`. Run the commands below in the toolbox shell from Article 4, unless you have installed `tofu` and `kubectl` yourself. Create a folder with one file, `main.tf`:

```hcl
terraform {
  required_providers {
    kubernetes = {
      source  = "hashicorp/kubernetes"
      version = ">= 2.36"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.7"
    }
  }
}

provider "kubernetes" {
  config_path    = pathexpand("~/.kube/config")
  config_context = "k3d-lab"
}

resource "kubernetes_namespace_v1" "demo" {
  metadata {
    name = "tofu-demo"
  }
}

resource "random_password" "demo" {
  length  = 20
  special = false
}

resource "kubernetes_secret_v1" "demo" {
  metadata {
    name      = "demo-login"
    namespace = kubernetes_namespace_v1.demo.metadata[0].name
  }
  data = {
    password = random_password.demo.result
  }
}
```

Then run the workflow, twice:

```bash
tofu init
tofu apply
tofu apply
kubectl get secret demo-login -n tofu-demo
tofu destroy
```

- `tofu init` downloads the two providers. On a slow connection or disk this takes a minute or two; the project's machine needed almost three for the whole exercise.
- The first `apply` shows a plan with three resources to add, and creates them after you type `yes`.
- The second `apply` reports `No changes`: everything already matches. That is idempotency, the whole point of infrastructure as code.
- `kubectl get secret` shows the secret OpenTofu created.
- `tofu destroy` removes everything the state lists, in the reverse order of the dependencies.

## Summary

- **Infrastructure as code** describes what should exist. A tool compares it with reality and changes only the differences, so running it twice is safe.
- **OpenTofu** is the open-source fork of Terraform. **Providers** teach it about each kind of system, and their versions are pinned in a **lock file**.
- **Resources** create things, **data sources** read things, **variables** take inputs, **locals** name expressions, and **outputs** publish values. **References** between them define the order of work.
- The **state** records what was created. It contains secrets, so it never goes into Git.
- Always **plan** before you **apply**. A plan shows exactly how far reality is from the code.
- In this project, OpenTofu only **bootstraps**: it installs Argo CD and a few secrets, and Argo CD installs everything else from Git.

## Next

OpenTofu installed Argo CD with a Helm chart, and almost every part of the platform is a Helm chart too. In the next article we open one up. We write the chart for our own service, see how templates, values and helpers turn a few settings into complete Kubernetes files, and learn to check the result before it reaches a cluster.
