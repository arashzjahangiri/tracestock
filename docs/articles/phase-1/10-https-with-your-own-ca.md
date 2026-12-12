# 10. HTTPS on Localhost: Running Your Own Certificate Authority

*Part 10 of the series "Building a Production-Grade Platform on Your Laptop". How a private certificate authority gives every `*.localhost` address a real HTTPS certificate, how cert-manager signs them inside the cluster, and how one script makes every browser and tool on the laptop trust them.*

## Why HTTPS on a laptop at all?

Article 9 gave every user interface a name, such as `grafana.localhost`, on ports that listen only on `127.0.0.1`. Nobody outside the laptop can reach them. So why bother with HTTPS?

Because some programs refuse to work without it. Docker will not log in to a registry over plain HTTP unless you mark it as insecure, and our registry, Harbor (Article 12), expects HTTPS. And Article 1 already showed what happens when HTTPS is half done: the first push to our registry failed with `x509: certificate signed by unknown authority`. This article explains that message and removes it for good.

## Certificates, authorities and chains

- A **key pair** is two linked numbers. The **private key** stays secret and creates **signatures**. The **public key** can be shared and checks that a signature came from the matching private key.
- A **certificate** is a small file that says "this public key belongs to this name", for example `grafana.localhost`, with a start date, an end date and what the key may be used for.
- A **certificate authority (CA)** signs certificates. Its signature means "I vouch that this key belongs to this name".
- A **root CA** signs its own certificate. Nothing vouches for it: you either trust it or you do not.
- A **chain** is the path from a server's certificate up to a root.
- A **trust store** is the list of root CAs a program accepts. The browser checks the signatures up the chain; if the chain ends at a root in its trust store and the name matches, the page opens. If not, you see a warning.

Public CAs such as Let's Encrypt are in every trust store, but they only sign names they can verify on the internet, and `grafana.localhost` exists only on your laptop. So we run our own CA and add its root to our trust stores, once.

```mermaid
flowchart LR
    root["Root CA certificate<br/>CN=TraceStock local root CA<br/>(in your trust stores)"] -->|"signs"| grafana["grafana.localhost<br/>certificate"]
    root -->|"signs"| harbor["harbor.localhost<br/>certificate"]
    key[("Root CA private key<br/>(only in SOPS and the cluster)")] -.->|"makes the signatures"| root
```

## Creating the root CA, once

A root CA is just a key pair and a self-signed certificate. You create it once, by hand, with `openssl` (installed on Linux and macOS, and part of Git for Windows). This is the command the project recorded when the CA moved out of the cluster (commit `e85cc41`):

```bash
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 3650 \
  -subj "/CN=TraceStock local root CA" \
  -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" \
  -keyout root_ca.key -out root_ca.crt
```

- **`req -x509`** creates a finished certificate signed by its own key, instead of a request: a self-signed root.
- **`-newkey ec -pkeyopt ec_paramgen_curve:P-256`** generates an **elliptic curve** key on the curve P-256: small, fast and supported everywhere.
- **`-nodes`** stores the private key without a password. SOPS protects it instead, and cert-manager could not type a password anyway.
- **`-days 3650`** makes it valid for ten years, so you do not trust a new root every year.
- **`-subj "/CN=..."`** sets the **common name**, the name you see in certificate viewers and trust store lists.
- **`basicConstraints=critical,CA:TRUE`** makes this a CA; without it, certificates it signs are rejected. **`critical`** tells a program that does not understand the field to reject the certificate rather than ignore it.
- **`keyUsage=critical,keyCertSign,cRLSign`** limits the key to signing certificates and revocation lists (see "What went wrong").
- **`-keyout root_ca.key -out root_ca.crt`** writes the private key and the certificate.

Read the certificate freely, but never print the private key. The project's real root, as `trust.ps1` exports it:

```bash
openssl x509 -in ~/.tracestock/tracestock-root-ca.crt -noout -text
```

```text
        Signature Algorithm: ecdsa-with-SHA256
        Issuer: CN = TraceStock local root CA
        Validity
            Not Before: Dec  7 14:37:53 2026 GMT
            Not After : Dec  4 14:37:53 2036 GMT
        Subject: CN = TraceStock local root CA
            ...
                ASN1 OID: prime256v1
                NIST CURVE: P-256
        X509v3 extensions:
            X509v3 Key Usage: critical
                Digital Signature, Key Encipherment, Certificate Sign
            X509v3 Basic Constraints: critical
                CA:TRUE
```

`Issuer` and `Subject` are the same: that is what self-signed means. `prime256v1` is OpenSSL's name for P-256. Unlike the command above, the real key usage has `Digital Signature, Key Encipherment` and no `CRL Sign`: its start date suggests cert-manager made it, shortly before the CA moved out of the cluster. Only `Certificate Sign` matters for a CA, so both work.

### Putting the CA into the encrypted secrets

Article 5 created `secrets/platform.enc.yaml`, the SOPS-encrypted file with every platform secret. The CA lives in it under two keys:

```yaml
root_ca:
    crt: ENC[AES256_GCM,data:VtUJqlAWFGK/...]
    key: ENC[AES256_GCM,data:KZcapRvif0kg...]
```

`sops set` writes one value into the file, encrypted. It expects a JSON string, so the PEM text must be JSON-encoded first. Create the CA files in `~/.tracestock/ca` (the toolbox sees it as `/tb/.tracestock/ca`), then run from the repository root:

```powershell
. deploy/k3d/common.ps1
$ca = Join-Path $TraceStockHome 'ca'
foreach ($part in 'crt', 'key') {
    Get-Content -Raw "$ca/root_ca.$part" | ConvertTo-Json | Set-Content -NoNewline "$ca/$part.json"
    Invoke-Tool sops @('set', '--value-file', '/work/secrets/platform.enc.yaml',
        "[`"root_ca`"][`"$part`"]", "/tb/.tracestock/ca/$part.json")
}
Remove-Item -Recurse $ca
```

- **`ConvertTo-Json`** turns the PEM text into one JSON string.
- **`--value-file`** reads the value from a file, so the private key never appears in a process list.
- **`["root_ca"]["crt"]`** is the path inside the YAML file; the backticks escape the quotes for PowerShell.
- **`Remove-Item`** deletes the plain-text copies. The only copy of the key is now the encrypted one.

I tested this sequence on a throwaway file and key while writing the article. Commit the changed file, and every machine and every new cluster gets the same CA.

## From the encrypted file into the cluster

**cert-manager** runs in the cluster and issues certificates on request. Argo CD installs it in sync wave 0 (Article 8), chart version `v1.21.3`. It needs our CA as a Kubernetes Secret, which OpenTofu creates in `deploy/tofu/root-ca.tf`:

```hcl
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
```

- **`kubernetes_namespace_v1.cert_manager`** creates the namespace, so the Secret exists before cert-manager does.
- **`kubernetes.io/tls`** is the standard Secret type for a certificate and key.
- **`local.secrets["root_ca.crt"]`** reads the decrypted value through the `sops_file` data source from Article 6, which joins nested keys with dots.
- **`tls.crt`** and **`tls.key`** are the CA's certificate and private key; **`ca.crt`** repeats the certificate as the root of the chain.

Next, an **issuer** tells cert-manager how to sign. A `ClusterIssuer` is an issuer that every namespace can use. Ours is the whole of `deploy/gitops/platform/cert-manager-issuers/issuers.yaml`:

```yaml
# Signs every ingress certificate with the local root CA. The CA secret `tracestock-root-ca`
# is created by OpenTofu from secrets/platform.enc.yaml, so it survives a cluster recreate (deploy/tofu/root-ca.tf).
apiVersion: cert-manager.io/v1
kind: ClusterIssuer
metadata:
  name: tracestock-ca
spec:
  ca:
    secretName: tracestock-root-ca
```

- **`kind: ClusterIssuer`** is a type that cert-manager adds to Kubernetes, so this file has its own Argo CD application in sync wave 1, after cert-manager exists.
- **`name: tracestock-ca`** is the name every certificate request refers to.
- **`spec.ca.secretName`** chooses the **CA issuer**: "sign with the key in this Secret". Other types ask Let's Encrypt, for example.

## Asking for a certificate

An application does not create its certificate. It asks for one with an annotation on its **Ingress**, the routing rule from Article 2. Here is Grafana's part of `deploy/gitops/platform/observability/kube-prometheus-stack.yaml`:

```yaml
  ingress:
    enabled: true
    ingressClassName: traefik
    annotations:
      cert-manager.io/cluster-issuer: tracestock-ca
    hosts:
      - grafana.localhost
    tls:
      - secretName: grafana-tls
        hosts:
          - grafana.localhost
```

- **`cert-manager.io/cluster-issuer: tracestock-ca`** is the request: "get a certificate for this Ingress from `tracestock-ca`".
- **`tls:`** lists the names that need HTTPS, and **`secretName`** where the certificate and key go.

cert-manager watches every Ingress. When it sees the annotation, it creates a **Certificate** object for those names, a new private key, and a certificate signed by our CA, and writes them into `grafana-tls`. **Traefik**, the ingress controller, serves it on port 9443. Harbor's values do the same with `harbor-tls`.

Without an Ingress, you write the Certificate object yourself. Harbor's token-signing key pair is one (`deploy/gitops/platform/harbor/manifests/token-cert.yaml`): it names `tracestock-ca` in `issuerRef`, asks for an RSA 4096 key and a `duration` of `87600h`, ten years. cert-manager renews every certificate before it expires.

## What happens, step by step

1. `up.ps1` runs OpenTofu, which creates the Secret `tracestock-root-ca`.
2. Argo CD installs cert-manager (wave 0), then the ClusterIssuer (wave 1).
3. Argo CD creates Grafana's Ingress with the annotation.
4. cert-manager signs a certificate for `grafana.localhost` and stores it in `grafana-tls`.
5. Traefik serves that certificate on port 9443.
6. The browser checks the chain, finds our root in its trust store, and opens the page.

Step 6 needs the root in the laptop's trust stores. That is the hard part.

## Trusting the CA on your machine

On Windows, Chrome, Edge and Docker Desktop all read one system store. Linux has no single trust store. On the project's Ubuntu laptop, four places matter:

- **NSS databases.** NSS is the security library of Chrome and Firefox; `certutil` is its tool. Chrome uses `~/.pki/nssdb`. Firefox keeps one in **every profile**, under a folder that depends on whether it came as a `.deb`, a snap (Ubuntu's default) or a flatpak.
- **The system store**, `/usr/local/share/ca-certificates`, read by `curl`, `git`, .NET, Python and most other programs.
- **Docker**, which reads one CA file per registry from `/etc/docker/certs.d/<host>:<port>/`.
- **`/etc/hosts`**, not a trust store but needed for the same push: browsers and `curl` resolve every `*.localhost` name to `127.0.0.1` by themselves, the Docker daemon does not.

`deploy/k3d/trust.ps1` handles all four. It loads the helpers from Article 3 (`Invoke-Tool`, and `$TraceStockHome` for `~/.tracestock`) and takes one switch, **`-Auto`**, which `up.ps1` passes. On Windows it stops: with an error for a person, quietly for `up.ps1`.

### Export the CA, only when it changed

```powershell
$caName = 'tracestock'
$caFile = Join-Path $TraceStockHome 'tracestock-root-ca.crt'
$stateFile = Join-Path $TraceStockHome 'trusted'   # secrets hash, then one NSS store per line

$secretsHash = (Get-FileHash (Join-Path $RepoRoot 'secrets/platform.enc.yaml')).Hash
$state = @(if (Test-Path $stateFile) { Get-Content $stateFile })
if (-not (Test-Path $caFile) -or $state.Count -eq 0 -or $state[0] -ne $secretsHash) {
    $pem = (Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml')) -join "`n"
    [IO.File]::WriteAllText($caFile, $pem.Trim() + "`n")
    $state = @($secretsHash)
}
$trustedStores = @($state | Select-Object -Skip 1)
```

- **`$caName`** is the CA's nickname in each NSS database. **`$caFile`** is the exported public certificate.
- **`$stateFile`**, `~/.tracestock/trusted`, is the script's memory: a hash of the encrypted secrets file, then one line per browser store that already has the CA.
- **The `if`** decrypts only when the export is missing or the secrets changed, and **`--extract '["root_ca"]["crt"]'`** decrypts only the certificate, never the key. Each `Invoke-Tool` call starts a container (about 2 seconds), so a machine that is already set up starts none.
- After a new export, **`$state = @($secretsHash)`** forgets every store, because they trusted the old CA.

### The browser stores, without sudo

```powershell
$nssDirs = @(Join-Path $HOME '.pki/nssdb')                                          # Chrome, Chromium
$nssDirs += @('snap/chromium/current/.pki/nssdb') | ForEach-Object { Join-Path $HOME $_ } | Where-Object { Test-Path $_ }
$firefoxRoots = @('.mozilla/firefox',                                               # deb / tarball
    'snap/firefox/common/.mozilla/firefox',                                         # snap (Ubuntu default)
    '.var/app/org.mozilla.firefox/.mozilla/firefox') |                              # flatpak
    ForEach-Object { Join-Path $HOME $_ } | Where-Object { Test-Path $_ }
$nssDirs += $firefoxRoots | ForEach-Object { Get-ChildItem -Directory $_ } |
    Where-Object { Test-Path (Join-Path $_.FullName 'cert9.db') } | ForEach-Object FullName

foreach ($dir in $nssDirs | Where-Object { $_ -notin $trustedStores }) {
    New-Item -ItemType Directory -Force $dir | Out-Null
    $mount = @("${dir}:/nss")
    if (-not (Test-Path (Join-Path $dir 'cert9.db'))) {
        Invoke-Tool certutil @('-d', 'sql:/nss', '-N', '--empty-password') -Volumes $mount | Out-Null
    }
    $listed = (Invoke-Tool certutil @('-d', 'sql:/nss', '-L') -Volumes $mount) -match "^$caName\s"
    if (-not $listed) {
        Write-Step "Adding the root CA to $dir (restart the browser to use it)"
        Invoke-Tool certutil @('-d', 'sql:/nss', '-A', '-t', 'C,,', '-n', $caName,
            '-i', "/tb/.tracestock/$(Split-Path -Leaf $caFile)") -Volumes $mount | Out-Null
    }
    $trustedStores += $dir
}
[IO.File]::WriteAllLines($stateFile, [string[]](@($secretsHash) + $trustedStores))
```

- **`~/.pki/nssdb`** is always on the list, **even when it does not exist yet** (see "What went wrong"). Snap Chromium is added only if present.
- **`$firefoxRoots`** keeps the Firefox folders that exist; a **`cert9.db`** file (the NSS database) marks a real profile.
- **`-notin $trustedStores`** skips stores already done, so a new Firefox profile is picked up on the next run.
- **`-Volumes $mount`** mounts this one store into the toolbox at `/nss`. `certutil` runs as your own user (Article 3), so no `sudo` is needed.
- **`-N --empty-password`** creates an empty database; **`-L`** lists certificates; **`-A -t 'C,,' -n tracestock`** adds the CA, trusted to issue server certificates (`C`) and nothing else.
- **`WriteAllLines`** saves the hash and the finished stores.

### The machine-wide stores, with sudo once

```powershell
$systemCa = "/usr/local/share/ca-certificates/$caName-root-ca.crt"
$dockerCa = '/etc/docker/certs.d/harbor.localhost:9443/ca.crt'
$steps = @(
    # 2. System store: curl, git, .NET, Python and most other programs read it.
    @{ Done = { Test-SameFile $systemCa }; Name = 'system store'
       Run = @(@('install', '-D', '-m', '0644', $caFile, $systemCa), @('update-ca-certificates')) }
    # 3. Docker reads a CA per registry host:port, without a restart.
    @{ Done = { Test-SameFile $dockerCa }; Name = 'Docker (harbor.localhost:9443)'
       Run = @(, @('install', '-D', '-m', '0644', $caFile, $dockerCa)) }
    # 4. Browsers and curl resolve *.localhost themselves; the Docker daemon needs a hosts line.
    @{ Done = { Select-String -Quiet -Path /etc/hosts -Pattern '^\s*127\.0\.0\.1\s.*\bharbor\.localhost\b' }
       Name = '/etc/hosts (harbor.localhost)'
       Run = @(, @('sh', '-c', 'echo "127.0.0.1 harbor.localhost" >> /etc/hosts')) }
)
$missing = @($steps | Where-Object { -not (& $_.Done) })
```

- Each step has a **`Done`** check, a **`Name`** and its **`Run`** commands. **`Test-SameFile`** compares file hashes, so a changed CA is installed again.
- **`install -D -m 0644`** copies the file and creates missing folders; **`update-ca-certificates`** rebuilds the system's combined list.
- **`$missing`** keeps the steps not yet done. The checks need no `sudo`, so a trusted machine never sees a password prompt.

The rest runs each missing command with `sudo`, which asks for your password once. With `-Auto`, two cases print a hint instead: when nobody can type (`[Console]::IsInputRedirected`), and when a command fails, for example a cancelled password prompt. The hint is `run pwsh deploy/k3d/trust.ps1 in a terminal`.

### Called from `up.ps1`, never failing

The last lines of `deploy/k3d/up.ps1` are:

```powershell
# Trust the root CA on this machine (Linux). Silent and container-free when already done; asks
# for sudo once on a new machine. A failure here never fails the cluster start.
try { & "$PSScriptRoot/trust.ps1" -Auto }
catch { Write-Step "Could not trust the root CA ($($_.Exception.Message)); run pwsh deploy/k3d/trust.ps1" }
```

The cluster is healthy by then, and a missing trust store is a comfort problem, so it never fails the start. On the project's laptop, `~/.tracestock/trusted` lists two stores: `~/.pki/nssdb` and the snap Firefox profile.

### Windows

`docs/new-machine.md` section 3 exports the certificate with the same `sops decrypt --extract` call, then runs, in an administrator Command Prompt:

```cmd
certutil -addstore -f Root %TEMP%\tracestock-root-ca.crt
(echo.& echo 127.0.0.1 harbor.localhost)>> C:\Windows\System32\drivers\etc\hosts
```

This `certutil` is Windows' own program of the same name; `-addstore -f Root` adds the CA to Trusted Root Certification Authorities. Then run `docker desktop restart`. Firefox has its own store on Windows too: Settings, Privacy & Security, Certificates, View Certificates, Authorities, Import.

## Why Argo CD shows no warning

A common question: "Grafana warned before I trusted the CA, but Argo CD never did. Why?" Because Argo CD is plain **HTTP**: `http://argocd.localhost:9080`. A browser warns about a certificate only when there is one. `deploy/tofu/values/argo-cd.yaml` sets `server.insecure: true` ("TLS ends at Traefik, so the server runs plain HTTP"), and its Ingress has no `tls` section and no annotation. That is acceptable only because the port listens on `127.0.0.1` (Article 9). Grafana and Harbor use 9443 with certificates.

## What went wrong while building this project

**A new CA on every rebuild.** At first, cert-manager created the CA itself, with a `selfSigned` issuer and a Certificate marked `isCA: true`. Every `up.ps1 -Recreate` then made a new CA, and the one I had trusted no longer matched: the warnings came back on every machine. The fix took two steps. Commit `e85cc41` moved the CA out of the cluster into `~/.tracestock/ca`, loaded by OpenTofu; that survived rebuilds, but a new machine needed the files copied by hand. Commit `b28d6db` (ADR 0005) moved it into `secrets/platform.enc.yaml`. A rebuild proved it: the CA's SHA-1 fingerprint was `FA19941F…3905` before and after.

**Windows `curl` failed with `CRYPT_E_NO_REVOCATION_CHECK`.** Browsers worked, but `curl` on Windows uses Windows' own TLS library, which also asks whether the certificate was **revoked** (cancelled early by its CA). A CA answers through a revocation list or an online service, and our private CA publishes neither. Browsers do not insist on this for a private CA. For scripts, `curl --ssl-no-revoke` skips the check. We would revoke nothing anyway: if the key leaks, we remove the whole CA.

**Chrome worked, Firefox still warned.** On the Ubuntu laptop I added the CA by hand to the system store, Docker and Chrome's `~/.pki/nssdb`. Firefox kept warning: it ignores the system store, and Ubuntu's snap Firefox keeps a database in each profile under `~/snap/firefox/common/.mozilla/firefox`. The first `trust.ps1` (commit `02c64aa`, "Adding the CA by hand missed Firefox") covered every store, but had to be run by hand and started containers on every run. The second (commit `a55cd28`) added the `trusted` file and the `-Auto` call from `up.ps1`.

**Chrome's store did not exist, and browsers read stores only at startup.** On a fresh machine `~/.pki/nssdb` did not exist, so the CA had nowhere to go until the database was created with `certutil -N`; `trust.ps1` now does that itself. Even then, Chrome showed "Your connection is not private" until I quit it completely, every window, and started it again. Browsers load their trust store at startup, so the script says "restart the browser to use it".

The push failure from Article 1, `x509: certificate signed by unknown authority`, was Docker not trusting our CA. On Linux, `/etc/docker/certs.d/harbor.localhost:9443/ca.crt` fixes it; on Windows, the Root store plus a Docker Desktop restart.

## A key that can sign any name

The CA's private key can sign a certificate for **any** name, not only `*.localhost`. Your machine trusts our root fully, so whoever has the key could make a certificate for your bank's website that your browser would accept.

So **the key lives only in SOPS**, and decrypted only in the cluster Secret and the local OpenTofu state; `trust.ps1` extracts only the certificate. Remember from Article 5 that the age key is committed: read access to the repository is access to this key, so the repository must stay private.

**Know how to remove the CA.** On Windows, open `certmgr.msc`, Trusted Root Certification Authorities, and delete "TraceStock local root CA". On Linux, undo each store, and run the `certutil` line once per browser store:

```bash
sudo rm /usr/local/share/ca-certificates/tracestock-root-ca.crt
sudo update-ca-certificates --fresh
sudo rm -r /etc/docker/certs.d/harbor.localhost:9443
rm ~/.tracestock/trusted
```

```powershell
. deploy/k3d/common.ps1
Invoke-Tool certutil @('-d', 'sql:/nss', '-D', '-n', 'tracestock') -Volumes @("$HOME/.pki/nssdb:/nss")
```

If the key ever leaks, remove the CA everywhere, create a new one as shown above, and let `up.ps1` trust it.

**Optionally, limit what the CA may sign.** A **name constraint** in the root says which names it may vouch for. Add one line to the creation command:

```bash
  -addext "nameConstraints=critical,permitted;DNS:localhost" \
```

`DNS:localhost` permits `localhost` and every name under it. With a test CA, `openssl verify` accepted a certificate for `harbor.localhost` and rejected one for `bank.example`. The project's CA has no constraint, and support differs between programs, so test your clients before relying on it.

## Try it yourself

With the cluster running, read the exported root (it is public):

```bash
openssl x509 -in ~/.tracestock/tracestock-root-ca.crt -noout -subject -dates -ext basicConstraints,keyUsage
openssl x509 -in ~/.tracestock/tracestock-root-ca.crt -noout -fingerprint -sha1
```

The fingerprint should start with `FA:19:94:1F` on the project's CA, and stay the same after `up.ps1 -Recreate`.

See the chain that Traefik serves for Grafana:

```bash
openssl s_client -connect 127.0.0.1:9443 -servername grafana.localhost -CAfile ~/.tracestock/tracestock-root-ca.crt </dev/null | grep -E 'subject=|issuer=|Verify return code'
curl -sI https://grafana.localhost:9443 | head -1
curl -sI http://argocd.localhost:9080 | head -1
```

- **`-servername`** tells Traefik which certificate to send, because many names share port 9443. Look for `issuer=CN = TraceStock local root CA` and `Verify return code: 0 (ok)`.
- The first `curl` works without `-k` once the system store trusts the CA. On Windows, use `curl.exe --ssl-no-revoke`.
- The last `curl` is plain HTTP: no certificate at all.

List the certificates cert-manager manages, and check one browser store:

```powershell
. deploy/k3d/common.ps1
Invoke-Tool kubectl @('get', 'clusterissuer,certificates', '-A')
Invoke-Tool certutil @('-d', 'sql:/nss', '-L') -Volumes @("$HOME/.pki/nssdb:/nss")
```

Every Certificate should be `READY True`, and the store should list `tracestock` with `C,,`. Finally, run `pwsh deploy/k3d/trust.ps1` on Linux: on a set-up machine it only reports that the CA is trusted, and starts no container.

## Summary

- A **certificate** binds a public key to a name, a **CA** signs certificates, a **root CA** signs itself, and a **trust store** lists the roots a program accepts.
- No public CA signs `*.localhost`, so the project has **its own root CA** (ECDSA P-256, ten years, `CA:TRUE`), created once with `openssl` and stored encrypted in `secrets/platform.enc.yaml`.
- **OpenTofu** loads it into the Secret `tracestock-root-ca`, the **`tracestock-ca` ClusterIssuer** lets **cert-manager** sign with it, and one **annotation** on an Ingress gets a certificate. The CA is the same on every rebuild and every machine.
- Linux has **no single trust store**. `trust.ps1` covers every NSS database, the system store, Docker and `/etc/hosts`, remembers its work in `~/.tracestock/trusted`, and runs at the end of `up.ps1` without ever failing it.
- Restart browsers after trusting; use `--ssl-no-revoke` with Windows `curl`; Argo CD on 9080 is plain HTTP.
- The CA key can **sign any name** your machine trusts: keep it in SOPS, know how to remove the CA, and consider a name constraint.

## Next

Every user interface now opens over HTTPS without a warning, including Grafana, which we have only logged in to so far. The next article puts it to work: the three kinds of records a running system produces (metrics, logs and traces), how OpenTelemetry sends them in a standard way, and how to follow one `GET /hello` request through Prometheus, Loki and Tempo in Grafana.
