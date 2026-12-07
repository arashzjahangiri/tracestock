variable "kubeconfig_path" {
  description = "Kubeconfig file that holds the target cluster."
  type        = string
  default     = "~/.kube/config"
}

variable "kube_context" {
  description = "Kubeconfig context of the target cluster."
  type        = string
  default     = "k3d-tracestock"
}

variable "repo_url" {
  description = "SSH URL of the GitOps repository."
  type        = string
  default     = "git@github.com:arashzjahangiri/tracestock.git"
}

variable "repo_ssh_private_key_path" {
  description = "Private key of the read-only GitHub deploy key for repo_url."
  type        = string
  default     = "~/.ssh/tracestock_argocd"
}

variable "root_ca_dir" {
  description = "Folder with ca.crt and ca.key of the local root CA. Keep it outside the repo."
  type        = string
  default     = "~/.tracestock/ca"
}

variable "target_revision" {
  description = "Branch, tag or commit that Argo CD syncs."
  type        = string
  default     = "main"
}
