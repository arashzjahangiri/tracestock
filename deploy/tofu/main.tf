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
      value = local.secrets["argocd.repo_ssh_private_key"]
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
          # A cold first start can keep a wave unhealthy for minutes (Prometheus took over 20 on a
          # 4-CPU machine). Argo CD never retries a failed auto-sync of the same commit, so a short
          # retry budget left root stuck; this one lasts about 30 minutes.
          retry = {
            limit = 12
            backoff = {
              duration    = "15s"
              factor      = 2
              maxDuration = "3m"
            }
          }
        }
      }
    }
  })]

  depends_on = [helm_release.argo_cd]
}
