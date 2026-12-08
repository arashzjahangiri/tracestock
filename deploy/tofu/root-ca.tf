# The local root CA comes from secrets/platform.enc.yaml, so it survives a cluster recreate and a
# new machine, and is trusted once. cert-manager's `tracestock-ca` ClusterIssuer signs with it.

resource "kubernetes_namespace_v1" "cert_manager" {
  metadata {
    name = "cert-manager"
  }
}

resource "kubernetes_secret_v1" "root_ca" {
  metadata {
    name      = "tracestock-root-ca"
    namespace = kubernetes_namespace_v1.cert_manager.metadata[0].name
  }

  type = "kubernetes.io/tls"

  data = {
    "tls.crt" = local.secrets["root_ca.crt"]
    "tls.key" = local.secrets["root_ca.key"]
    "ca.crt"  = local.secrets["root_ca.crt"]
  }
}
