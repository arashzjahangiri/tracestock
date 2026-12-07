# The local root CA lives outside the cluster, so it survives a cluster recreate and is trusted once.
# cert-manager's `tracestock-ca` ClusterIssuer signs every ingress certificate with it.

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
    "tls.crt" = file("${pathexpand(var.root_ca_dir)}/ca.crt")
    "tls.key" = file("${pathexpand(var.root_ca_dir)}/ca.key")
    "ca.crt"  = file("${pathexpand(var.root_ca_dir)}/ca.crt")
  }
}
