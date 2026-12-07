# Platform secrets that cannot live in Git. They move to OpenBao + External Secrets later.

resource "kubernetes_namespace_v1" "harbor" {
  metadata {
    name = "harbor"
  }
}

resource "random_password" "harbor" {
  for_each = {
    admin         = 24
    core          = 16
    secret_key    = 16
    csrf          = 32
    jobservice    = 16
    registry_http = 16
    registry_user = 24
  }

  length  = each.value
  special = false
}

# Harbor renders random secrets when these are empty, and Argo CD re-renders on every sync,
# so every secret comes from here (ADR 0003).
resource "kubernetes_secret_v1" "harbor" {
  metadata {
    name      = "harbor-secrets"
    namespace = kubernetes_namespace_v1.harbor.metadata[0].name
  }

  data = {
    HARBOR_ADMIN_PASSWORD = random_password.harbor["admin"].result
    secret                = random_password.harbor["core"].result
    secretKey             = random_password.harbor["secret_key"].result
    CSRF_KEY              = random_password.harbor["csrf"].result
    JOBSERVICE_SECRET     = random_password.harbor["jobservice"].result
    REGISTRY_HTTP_SECRET  = random_password.harbor["registry_http"].result
    REGISTRY_PASSWD       = random_password.harbor["registry_user"].result
    REGISTRY_HTPASSWD     = "harbor_registry_user:${random_password.harbor["registry_user"].bcrypt_hash}"
  }
}

output "harbor_admin_password" {
  description = "Password of the Harbor `admin` user."
  value       = random_password.harbor["admin"].result
  sensitive   = true
}
