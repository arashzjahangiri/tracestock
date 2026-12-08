# GitHub App credentials for the ARC runner scale set (deploy/gitops/apps/arc-runners.yaml).
# The private key stays outside the repo, like the root CA.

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
    github_app_private_key     = file(pathexpand(var.arc_github_app_private_key_path))
  }
}
