# Second stage, run by deploy/k3d/up.ps1 once Argo CD reports Harbor healthy: the `tracestock`
# project and the CI robot account. Harbor does not exist yet when the main module bootstraps.
terraform {
  required_version = ">= 1.10"

  required_providers {
    harbor = {
      source  = "goharbor/harbor"
      version = "~> 3.12"
    }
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

variable "harbor_api_url" {
  description = "Where the toolbox reaches Traefik; up.ps1 sets it per OS. Requests carry Host: harbor.localhost."
  type        = string
}

variable "kubeconfig_path" {
  type    = string
  default = "~/.kube/config"
}

variable "kube_context" {
  type    = string
  default = "k3d-tracestock"
}

locals {
  harbor_host = "harbor.localhost"
  registry    = "${local.harbor_host}:9443"
}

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
  insecure = true
  headers = {
    Host = local.harbor_host
  }
}

provider "kubernetes" {
  config_path    = pathexpand(var.kubeconfig_path)
  config_context = var.kube_context
}

# Public, so the nodes pull without a pull secret. Every push is scanned and gets an SBOM.
# Pulls are refused for images without a cosign signature or with a Critical vulnerability (ADR 0008).
resource "harbor_project" "tracestock" {
  name                        = "tracestock"
  public                      = true
  vulnerability_scanning      = true
  auto_sbom_generation        = true
  enable_content_trust_cosign = true
  deployment_security         = "critical"
}

# Re-scan every stored image daily: new CVEs appear for packages an image already contains (ADR 0009).
resource "harbor_interrogation_services" "trivy" {
  default_scanner           = "Trivy"
  vulnerability_scan_policy = "Daily"
}

resource "random_password" "ci_robot" {
  length  = 32
  special = false
}

resource "harbor_robot_account" "ci" {
  name        = "ci"
  description = "Pushes images, signatures and SBOMs from the ARC runners"
  level       = "project"
  # Write-only: sent to Harbor but never stored in Tofu state. Bump the version to rotate.
  secret_wo         = random_password.ci_robot.result
  secret_wo_version = 1

  permissions {
    kind      = "project"
    namespace = harbor_project.tracestock.name

    access {
      action   = "push"
      resource = "repository"
    }
    access {
      action   = "pull"
      resource = "repository"
    }
    # Lets the release ask for a scan when scan-on-push was lost (Trivy busy at push time).
    access {
      action   = "create"
      resource = "scan"
    }
  }
}

# Loaded as env vars into the ARC runner pods (deploy/gitops/platform/arc/runners.yaml).
resource "kubernetes_secret_v1" "ci_robot" {
  metadata {
    name      = "harbor-robot-ci"
    namespace = "arc-runners"
  }

  data = {
    HARBOR_REGISTRY = local.registry
    HARBOR_USERNAME = harbor_robot_account.ci.full_name
    HARBOR_PASSWORD = random_password.ci_robot.result
  }
}

output "ci_robot_username" {
  value = harbor_robot_account.ci.full_name
}
