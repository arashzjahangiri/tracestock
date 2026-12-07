# Bootstrap only: Argo CD and one root Application (ADR 0002).
# Everything else is synced by Argo CD from deploy/gitops.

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
      value = file(pathexpand(var.repo_ssh_private_key_path))
    }
  ]
}

resource "helm_release" "root_app" {
  name       = "root-app"
  namespace  = "argocd"
  repository = "https://argoproj.github.io/argo-helm"
  chart      = "argocd-apps"
  version    = "2.0.10"

  values = [yamlencode({
    applications = {
      root = {
        namespace = "argocd"
        project   = "default"
        source = {
          repoURL        = var.repo_url
          targetRevision = var.target_revision
          path           = "deploy/gitops/apps"
        }
        destination = {
          server    = "https://kubernetes.default.svc"
          namespace = "argocd"
        }
        syncPolicy = {
          automated = {
            prune    = true
            selfHeal = true
          }
        }
      }
    }
  })]

  depends_on = [helm_release.argo_cd]
}
