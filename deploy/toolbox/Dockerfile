# TraceStock toolbox: every CLI the platform scripts need, pinned and checksum-verified,
# so a new machine needs only Docker, PowerShell, git and the age key (ADR 0005).
FROM alpine:3.22

ARG TARGETARCH
ARG TOFU_VERSION=1.13.11
ARG KUBECTL_VERSION=1.35.5
ARG HELM_VERSION=4.3.3
ARG K3D_VERSION=5.9.0
ARG SOPS_VERSION=3.13.3
ARG COSIGN_VERSION=3.1.6

# nss-tools: certutil, for the browser trust stores (deploy/k3d/trust.ps1)
RUN apk add --no-cache age bash ca-certificates curl git nss-tools openssh-client unzip

WORKDIR /tmp/dl
SHELL ["/bin/sh", "-eu", "-c"]

# OpenTofu
RUN f="tofu_${TOFU_VERSION}_linux_${TARGETARCH}.zip"; \
    base="https://github.com/opentofu/opentofu/releases/download/v${TOFU_VERSION}"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/tofu_${TOFU_VERSION}_SHA256SUMS" | grep " $f\$" | sha256sum -c -; \
    unzip -q "$f" tofu -d /usr/local/bin; rm -f ./*

# kubectl
RUN base="https://dl.k8s.io/release/v${KUBECTL_VERSION}/bin/linux/${TARGETARCH}"; \
    curl -fsSLO "$base/kubectl"; \
    echo "$(curl -fsSL "$base/kubectl.sha256")  kubectl" | sha256sum -c -; \
    install -m 0755 kubectl /usr/local/bin/kubectl; rm -f ./*

# Helm
RUN f="helm-v${HELM_VERSION}-linux-${TARGETARCH}.tar.gz"; \
    curl -fsSLO "https://get.helm.sh/$f"; \
    curl -fsSL "https://get.helm.sh/$f.sha256sum" | sha256sum -c -; \
    tar -xzf "$f" --strip-components=1 "linux-${TARGETARCH}/helm"; \
    install -m 0755 helm /usr/local/bin/helm; rm -f ./*

# k3d (talks to the host's Docker through the mounted socket)
RUN f="k3d-linux-${TARGETARCH}"; \
    base="https://github.com/k3d-io/k3d/releases/download/v${K3D_VERSION}"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/checksums.txt" | grep " _dist/$f\$" | sed "s| _dist/| |" | sha256sum -c -; \
    install -m 0755 "$f" /usr/local/bin/k3d; rm -f ./*

# SOPS
RUN f="sops-v${SOPS_VERSION}.linux.${TARGETARCH}"; \
    base="https://github.com/getsops/sops/releases/download/v${SOPS_VERSION}"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/sops-v${SOPS_VERSION}.checksums.txt" | grep " $f\$" | sha256sum -c -; \
    install -m 0755 "$f" /usr/local/bin/sops; rm -f ./*

# Cosign (image signing keys and checks)
RUN f="cosign-linux-${TARGETARCH}"; \
    base="https://github.com/sigstore/cosign/releases/download/v${COSIGN_VERSION}"; \
    curl -fsSLO "$base/$f"; \
    curl -fsSL "$base/cosign_checksums.txt" | grep " $f\$" | sha256sum -c -; \
    install -m 0755 "$f" /usr/local/bin/cosign; rm -f ./*

# Neutral, world-writable home, so the scripts can run the container as the host user on Linux
# (files they write stay owned by that user) and as root on Docker Desktop.
WORKDIR /work
ENV HOME=/tb TF_PLUGIN_CACHE_DIR=/tb/.terraform.d/plugin-cache
RUN mkdir -p "$TF_PLUGIN_CACHE_DIR" && chmod -R 1777 /tb \
    && tofu version && kubectl version --client=true && helm version --short \
    && k3d version && sops --version && age --version && cosign version
