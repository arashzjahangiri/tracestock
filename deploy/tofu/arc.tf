# GitHub App credentials for the ARC runner scale set (deploy/gitops/apps/arc-runners.yaml).
# The private key comes from secrets/platform.enc.yaml.

resource "kubernetes_namespace_v1" "arc_runners" {
  metadata {
    name = "arc-runners"
  }
}

resource "kubernetes_secret_v1" "arc_github_app" {
  metadata {
    name      = "arc-github-app"
    namespace = kubernetes_namespace_v1.arc_runners.metadata[0].name
  }

  data = {
    github_app_id              = var.arc_github_app_id
    github_app_installation_id = var.arc_github_app_installation_id
    github_app_private_key     = local.secrets["github_app.private_key"]
  }
}

# Signing material for release jobs, loaded as env vars into the runner pods (ADR 0008).
resource "kubernetes_secret_v1" "ci_signing" {
  metadata {
    name      = "ci-signing"
    namespace = kubernetes_namespace_v1.arc_runners.metadata[0].name
  }

  data = {
    COSIGN_PRIVATE_KEY = local.secrets["cosign.private_key"]
    COSIGN_PASSWORD    = local.secrets["cosign.password"]
    TRACESTOCK_ROOT_CA = local.secrets["root_ca.crt"]
  }
}
