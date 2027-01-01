# 15. A Signed Release Pipeline: Build Without Docker, Sign with Cosign, Deploy Through Git

*Part 15 of the series "Building a Production-Grade Platform on Your Laptop". How one GitHub Actions workflow tests a .NET service, builds its image without Docker, waits for the registry's scan, signs the image with our own key, and deploys it by committing one line to Git.*

**Note:** this article shows the pipeline as it was at the end of Phase 1, at commit `010b8af`. Later work added a second service (`erp-mock`), a separate test job and a retry on the deploy push, so `release.yml` on `main` is larger. The shared `sign-image` and `trust-ca` steps are unchanged.

## The last missing piece

The platform now has almost everything. Harbor stores and scans images (Article 12). Runners inside the cluster take GitHub Actions jobs (Article 13). The `ingestion-api` service has a chart and a hardened pod (Article 14). Argo CD deploys whatever Git describes (Article 8).

What is missing is the path between them. After a push, something must test the code, turn it into an image, put the image in Harbor, and tell Git which image to run. It must also leave proof that the image came from our pipeline, because Harbor refuses to serve images without it. That path is one workflow file, `.github/workflows/release.yml`, plus a shared step it calls. We read all of it.

## Three words first

**A digest.** Article 1 showed that a tag (here, names like `sha-19a47b2-r9`) can be moved to another image, while a digest (like `sha256:6639...`) is the hash of the image's content. The pipeline signs and refers to images by digest.

**A signature.** Signing uses a **key pair**: a private key only the signer has, and a public key anyone may see. The signer computes a signature over the digest with the private key. Anyone with the public key can check that the signature belongs to that digest and was made with the matching private key. **Cosign** signs container images this way and stores the signature in the registry, next to the image.

**A transparency log.** Cosign belongs to the Sigstore project, which runs a public, append-only log called **Rekor**. By default, signatures are recorded there, so anyone can later see them. For a project that wants to keep its image names to itself, that means publishing them, a problem we come back to at the end.

```mermaid
sequenceDiagram
    participant GH as GitHub
    participant R as Runner pod (in the cluster)
    participant H as Harbor
    participant A as Argo CD
    GH->>R: release job (after a push to main)
    R->>R: dotnet test
    R->>H: dotnet publish pushes the image
    R->>H: poll until the scan is done
    R->>H: cosign sign (by digest)
    R->>GH: bot commit: new tag in values.yaml
    A->>GH: fetch, see the new tag
    A->>A: apply the new Deployment
```

A release takes about 1.5 minutes, plus about 12 seconds for Argo CD's rollout.

## The workflow, line by line

### When it runs

```yaml
on:
  push:
    branches: [main]
    paths:
      - "src/**"
      - "tests/**"
      - "Directory.Build.props"
      # ... the other build files
      - ".github/workflows/release.yml"
      - ".github/actions/trust-ca/**"
      - ".github/actions/sign-image/**"
  # Weekly rebuild picks up the patched base image even when our code is unchanged (ADR 0009).
  schedule:
    - cron: "0 3 * * 1"
  workflow_dispatch:

concurrency:
  group: release
  cancel-in-progress: false

permissions:
  contents: write
```

- **`push: branches: [main]`** with **`paths:`** starts a release only when a push to `main` changes code, build settings or the pipeline itself. A change to the chart's `values.yaml` does not, which matters later. Pull requests use `ci.yml`, which only builds and tests on GitHub's own machines.
- **`schedule: cron: "0 3 * * 1"`** runs it every Monday at 03:00 UTC, so the image picks up fixes in its base image even when our code has not changed (Article 16).
- **`workflow_dispatch:`** adds a "Run workflow" button.
- **`concurrency: group: release`** runs one release at a time; **`cancel-in-progress: false`** lets a running release finish instead of being cancelled by the next push.
- **`permissions: contents: write`** allows the job's automatic token, `GITHUB_TOKEN`, to push a commit.

The workflow also sets three variables for the steps: `SERVICE: ingestion-api`, `PROJECT: src/Ingestion.Api` and `CHART_VALUES: deploy/helm/ingestion-api/values.yaml`.

### The first steps

```yaml
jobs:
  release:
    # HARBOR_* and COSIGN_* / TRACESTOCK_ROOT_CA come from the runner pod's Secrets.
    runs-on: tracestock-k3d
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
      - uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        with:
          global-json-file: global.json

      - name: Build and test
        run: dotnet test --solution TraceStock.slnx

      - uses: ./.github/actions/trust-ca
```

- **`runs-on: tracestock-k3d`** sends the job to the runners in our cluster (Article 13). GitHub's machines cannot reach Harbor on a laptop; a pod in the cluster can.
- **`actions/checkout@3d3c42e...`** is pinned by **commit hash**, for the same reason we sign by digest: a tag like `v7` can be moved, a hash cannot. The comment names the version.
- **`setup-dotnet`** installs the SDK version from `global.json`, the one developers use.
- **`dotnet test`** runs the tests. If one fails, nothing is built.
- **`trust-ca`** is a small shared step. Harbor's certificate is signed by our own CA (Article 10). The step writes that CA together with the public CAs into one file and points the variable `SSL_CERT_FILE` at it. .NET and cosign read that variable, and the scan wait passes the same file to curl.

### Building the image without Docker

```yaml
      - name: Build and push the image
        id: image
        run: |
          # Run number makes every build unique, so a rebuild of the same commit still deploys.
          tag="sha-${GITHUB_SHA::7}-r${GITHUB_RUN_NUMBER}"
          digest=$(DOTNET_CONTAINER_REGISTRY_UNAME="$HARBOR_USERNAME" DOTNET_CONTAINER_REGISTRY_PWORD="$HARBOR_PASSWORD" \
            dotnet publish "$PROJECT" -c Release /t:PublishContainer \
            -p:ContainerRegistry="$HARBOR_REGISTRY" -p:ContainerImageTags="$tag" \
            -getProperty:GeneratedContainerDigest)
          [[ "$digest" == sha256:* ]] || { echo "No digest from publish: $digest"; exit 1; }
          echo "tag=$tag" >> "$GITHUB_OUTPUT"
          echo "ref=$HARBOR_REGISTRY/tracestock/$SERVICE@$digest" >> "$GITHUB_OUTPUT"
```

There is no Dockerfile and no Docker daemon here. The .NET SDK builds the image itself: it compiles the app, downloads the base image's layers, adds a layer with our app, and pushes the result. The image name and base come from `ContainerRepository` and `ContainerFamily` in the project file (Article 14).

- **`id: image`** names the step, so later steps can read its outputs.
- **`tag="sha-${GITHUB_SHA::7}-r${GITHUB_RUN_NUMBER}"`** builds the tag from the first 7 characters of the commit hash and the workflow's run counter, for example `sha-19a47b2-r9`. The `-r` part fixes a real problem, told below.
- **`DOTNET_CONTAINER_REGISTRY_UNAME/PWORD`** are the variables the SDK reads for registry credentials, set for this one command. The values belong to Harbor's CI robot account (Article 12).
- **`dotnet publish ... /t:PublishContainer`** runs the SDK's target that builds and pushes the image, to **`ContainerRegistry`** `harbor.localhost:9443` with our tag in **`ContainerImageTags`**.
- **`-getProperty:GeneratedContainerDigest`** makes MSBuild print one value: the digest it pushed. `$(...)` captures it.
- **`[[ "$digest" == sha256:* ]] || ...`** stops the job if the output is not a digest.
- **`echo ... >> "$GITHUB_OUTPUT"`** saves the tag and the **reference by digest**, such as `harbor.localhost:9443/tracestock/ingestion-api@sha256:6639...`.

Services the SDK cannot build, such as the Python ones Phase 2 added, use another shared step, `.github/actions/build-image`, which sends a Dockerfile to a rootless BuildKit service in the cluster (ADR 0011). That also needs no Docker in the runner.

### Waiting for the scan

```yaml
      - uses: ./.github/actions/sign-image
        with:
          image-ref: ${{ steps.image.outputs.ref }}
          repository: ${{ env.SERVICE }}
```

`sign-image` is a **composite action**: steps kept in their own file, `.github/actions/sign-image/action.yml`, so every release workflow can share them. Its first step downloads cosign 3.1.6 and checks the published checksum, as the toolbox does (Article 3). The second waits for Harbor's scan, because Harbor serves no image while it is being scanned, and cosign must read the image to sign it:

```bash
url="https://$HARBOR_REGISTRY/api/v2.0/projects/$PROJECT/repositories/$REPOSITORY/artifacts/${REF#*@}?with_scan_overview=true"
# curl maps every *.localhost name to 127.0.0.1 itself; in a pod that is the pod, so pin
# the address the cluster DNS gives (the rewrite to Traefik, ADR 0006).
host="${HARBOR_REGISTRY%%:*}"; port="${HARBOR_REGISTRY##*:}"
ip=$(getent hosts "$host" | awk '{print $1; exit}')
[[ -n "$ip" ]] || { echo "Cannot resolve $host"; exit 1; }
for i in $(seq 1 90); do
  if json=$(curl -fsS --max-time 30 --cacert "$SSL_CERT_FILE" --resolve "$host:$port:$ip" "$url"); then
    status=$(jq -r '[.scan_overview[]?.scan_status][0] // "None"' <<< "$json")
  else
    status=Unreachable
  fi
  echo "Scan: $status"
  case "$status" in
    Success) exit 0 ;;
    Error|Stopped) echo "Harbor scan ended with $status"; exit 1 ;;
  esac
  # No scan at all after a minute: Harbor dropped scan-on-push (Trivy did not answer at
  # push time, as on a busy slow disk). Ask for one; Harbor answers 202 when it starts.
  if [[ "$status" == None && "$i" == 6 ]]; then
    echo "No scan was started; requesting one"
    curl -fsS --max-time 30 --cacert "$SSL_CERT_FILE" --resolve "$host:$port:$ip" \
      -u "$HARBOR_USERNAME:$HARBOR_PASSWORD" -X POST "${url%%\?*}/scan" || echo "Scan request failed"
  fi
  sleep 10
done
echo "Scan not done after 15 minutes"; exit 1
```

- **`url=...`** is Harbor's API address for one image. **`${REF#*@}`** keeps only what follows the `@`: the digest.
- **`host=`** and **`port=`** split `harbor.localhost:9443` at the colon.
- **`getent hosts "$host"`** asks the system's resolver, which in a pod is the cluster DNS. It answers with the address of Traefik, the cluster's ingress (Article 9).
- **`seq 1 90`** with **`sleep 10`** polls for up to 15 minutes. The first scan on a fresh cluster also downloads the scanner's database, which takes minutes.
- **`--max-time 30`** gives up on a call after 30 seconds, so a hung Harbor cannot stretch the 15 minutes.
- **`--cacert "$SSL_CERT_FILE"`** trusts our CA. **`--resolve "$host:$port:$ip"`** tells curl which address to connect to for that name, while it still sends `harbor.localhost` for the certificate check and Traefik's routing.
- **`else status=Unreachable`** makes a failed call visible in the log.
- **`jq ... // "None"`** reads the first scan status, or `None` if Harbor has no scan for the image at all. A scan that has started reports `Pending` or `Running`.
- **`case`**: `Success` ends the wait, `Error` or `Stopped` fails the job, anything else tries again.
- **`"$status" == None && "$i" == 6`**: after a minute with no scan, the step asks for one with a `POST` to the image's `/scan` address, logged in as the CI robot. Harbor normally scans every push by itself, but it can drop that scan; "What went wrong" below tells when. The robot may do this because `deploy/tofu/harbor/main.tf` gives it `create` on `scan`, besides `push` and `pull` on `repository`.
- **`${url%%\?*}`** cuts the address at the `?`, removing `with_scan_overview=true`.

### Signing and verifying

```bash
# Key-based, no public transparency log: the empty signing config lists no log servers.
"$RUNNER_TEMP/cosign" sign --yes --key env://COSIGN_PRIVATE_KEY \
  --signing-config deploy/cosign/signing-config.json \
  --registry-username "$HARBOR_USERNAME" --registry-password "$HARBOR_PASSWORD" "$REF"
"$RUNNER_TEMP/cosign" verify --key deploy/cosign/cosign.pub --insecure-ignore-tlog "$REF" > /dev/null
```

- **`sign --yes`** skips the confirmation prompt.
- **`--key env://COSIGN_PRIVATE_KEY`** reads the private key from an environment variable, so it is never written to disk. The key is encrypted with a password, which cosign reads from `COSIGN_PASSWORD`.
- **`--signing-config`** names the Sigstore services to use. Ours, below, lists none.
- **`--registry-username/--registry-password`** let cosign upload the signature as the CI robot.
- **`"$REF"`** is the reference by digest, so the signature can only ever match this content.
- **`verify --key deploy/cosign/cosign.pub`** checks the new signature with the committed public key, so a broken signature stops the job before anything is deployed. **`--insecure-ignore-tlog`** says "do not expect a transparency log entry"; the signature itself is still checked.

```json
{
  "mediaType": "application/vnd.dev.sigstore.signingconfig.v0.2+json",
  "caUrls": [],
  "oidcUrls": [],
  "rekorTlogUrls": [],
  "tsaUrls": [],
  "rekorTlogConfig": { "selector": "ANY" },
  "tsaConfig": { "selector": "ANY" }
}
```

`deploy/cosign/signing-config.json` lists no certificate authority or login service (`caUrls`, `oidcUrls`, used by keyless signing), no transparency log (`rekorTlogUrls`) and no timestamp service (`tsaUrls`). With nothing listed, cosign contacts no public service.

### Deploying through Git

```yaml
      - name: Deploy through Git
        # A GITHUB_TOKEN push does not trigger workflows, so this cannot loop.
        run: |
          tag="${{ steps.image.outputs.tag }}"
          sed -i "s/^  tag: .*/  tag: $tag/" "$CHART_VALUES"
          git config user.name "github-actions[bot]"
          git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
          git commit -am "Deploy $SERVICE $tag"
          git pull --rebase origin main
          git push origin HEAD:main
```

The pipeline never talks to the cluster. It changes one line in Git.

- **`sed -i "s/^  tag: .*/  tag: $tag/"`** replaces the indented `tag:` line in the chart's values (Article 7), which becomes `tag: sha-19a47b2-r9`.
- **`git config`** commits as GitHub's standard Actions bot, so the history shows which commits a machine made.
- **`git commit -am "Deploy $SERVICE $tag"`** commits the change.
- **`git pull --rebase origin main`** replays our commit on top of any push that arrived during the job.
- **`git push origin HEAD:main`** pushes with `GITHUB_TOKEN`.

This push cannot start the release again, for two reasons: GitHub does not start workflows from `GITHUB_TOKEN` pushes, and `values.yaml` is not in the `paths` list. Argo CD sees the new tag within 30 seconds and rolls out the new version. When the node asks Harbor for the image, Harbor finds a signature and no Critical finding, and serves it.

## The key pair: a one-time step

You create the key pair once, by hand, with the cosign in the toolbox (Article 3):

```powershell
. deploy/k3d/common.ps1
$env:COSIGN_PASSWORD = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
Invoke-Tool cosign @('generate-key-pair', '--output-key-prefix', '/tb/.tracestock/cosign') -PassEnvironment @('COSIGN_PASSWORD')
```

- **`$env:COSIGN_PASSWORD`** is a random password. `generate-key-pair` uses it instead of asking interactively.
- **`--output-key-prefix /tb/.tracestock/cosign`** writes `cosign.key` (the private key, encrypted with the password) and `cosign.pub` into `~/.tracestock` on your machine, outside the repository, so the private key cannot be committed by accident.

Next, the private key and password go into the encrypted secrets file (Article 5) as `cosign.private_key` and `cosign.password`. `sops set` changes one value without an editor; the value must be JSON, so `ConvertTo-Json` encodes it, and `--value-file` keeps it out of the process list:

```powershell
$dir = Join-Path $HOME '.tracestock'
Get-Content -Raw (Join-Path $dir 'cosign.key') | ConvertTo-Json | Set-Content (Join-Path $dir 'cosign-key.json')
$env:COSIGN_PASSWORD | ConvertTo-Json | Set-Content (Join-Path $dir 'cosign-password.json')
Invoke-Tool sops @('set', '--value-file', '/work/secrets/platform.enc.yaml', '["cosign"]["private_key"]', '/tb/.tracestock/cosign-key.json')
Invoke-Tool sops @('set', '--value-file', '/work/secrets/platform.enc.yaml', '["cosign"]["password"]', '/tb/.tracestock/cosign-password.json')
Copy-Item (Join-Path $dir 'cosign.pub') deploy/cosign/cosign.pub
Remove-Item (Join-Path $dir 'cosign.key'), (Join-Path $dir 'cosign.pub'), (Join-Path $dir 'cosign-*.json')
git add deploy/cosign/cosign.pub secrets/platform.enc.yaml
```

The public key is committed as `deploy/cosign/cosign.pub`; it is meant to be shared. The private key now exists only encrypted in Git.

The key reaches the job without ever being a GitHub secret:

1. OpenTofu decrypts `secrets/platform.enc.yaml` with the age key (`deploy/tofu/secrets.tf`, Article 6).
2. `deploy/tofu/arc.tf` creates the Secret `ci-signing` in the `arc-runners` namespace, with the keys `COSIGN_PRIVATE_KEY`, `COSIGN_PASSWORD` and `TRACESTOCK_ROOT_CA`.
3. The runner pod template, `deploy/gitops/platform/arc/runners.yaml`, loads it, and the robot's Secret, as environment variables:

   ```yaml
   envFrom:
     - secretRef:
         name: harbor-robot-ci
     - secretRef:
         name: ci-signing
   ```

   **`envFrom`** turns every key of a Secret into a variable of the same name.
4. The job finds `COSIGN_PRIVATE_KEY` in its environment, and `--key env://COSIGN_PRIVATE_KEY` uses it.

Each job gets a fresh runner pod, so a new key is used by the next job once `up.ps1` or `tofu apply` has updated the Secret. To rotate the key (ADR 0008): generate a new pair, update SOPS and `cosign.pub`, and re-sign the running images.

There is a cost. Every job on these runners can read the key, so a malicious step in a release job could sign a bad image. That is acceptable because only this repository's own workflows run there, started by a push to `main` or by hand by people with write access (pull requests, including ones from forks, run on GitHub's machines); ADR 0009 plans to move signing into a service that signs on request, so a job never sees the key.

## What happens, step by step

Here is run 9, after commit `19a47b2`:

1. The push changes files in the `paths` list, so GitHub queues `Release` for `tracestock-k3d`.
2. A runner pod starts in the cluster, with the robot's credentials and the signing key in its environment.
3. The job checks out the code, installs the SDK and runs the tests.
4. `dotnet publish` pushes `ingestion-api:sha-19a47b2-r9` to Harbor and prints its digest.
5. Harbor scans the image. The job polls until the status is `Success`.
6. Cosign signs the digest, stores the signature in Harbor, and verifies it with `cosign.pub`.
7. The job pushes the commit `f0b47a9 Deploy ingestion-api sha-19a47b2-r9`.
8. Argo CD sees it, renders the chart and updates the Deployment.
9. Harbor finds the signature and serves the image; the new pod becomes ready and the old one stops.

## What went wrong while building this project

**Signing failed because Harbor was still scanning.** On a freshly built cluster, the release pushed the image, then failed at signing:

```text
Error: signing [harbor.localhost:9443/tracestock/ingestion-api@sha256:663971730ab0...]: accessing image:
GET https://harbor.localhost:9443/v2/tracestock/ingestion-api/manifests/sha256:663971730ab0...:
PROJECTPOLICYVIOLATION: The image's vulnerability scan is in "Running" status and cannot be pulled
due to configured policy 'Prevent images with vulnerability severity of "Critical" or higher from running.'
```

Our project refuses images with Critical findings (Article 12). While the scan runs, Harbor cannot know yet, so it refuses to serve the image at all, and cosign could not read it. The first scan on a new cluster is slow because the scanner downloads its database. Commit `96db79b` added the wait.

**The wait never saw the scan finish.** Its first version called plain `curl "$url"`. The next run waited the full 15 minutes:

```text
curl: (7) Failed to connect to harbor.localhost port 9443 after 0 ms: Couldn't connect to server
Scan:
...
Scan not done after 15 minutes
```

curl treats every name ending in `.localhost` as `127.0.0.1` without asking DNS. On the laptop that is right; in a pod, `127.0.0.1` is the pod itself. .NET and cosign had reached Harbor, because they ask DNS. The empty `Scan:` also hid the failure: curl was piped into `jq`, which printed nothing for empty input without failing. Commit `75ba3be` added `getent` and `--resolve`, and the `Unreachable` status. Article 9 met the same curl behaviour from the network side.

**The wait waited for a scan that never started.** After a reboot of the slow laptop, a release sat at "Wait for the Harbor scan" until it was cancelled after 21 minutes. The image was in Harbor, but it had no scan at all, and the first version of the wait read "no scan" as `Pending`, the same as "scan running". Harbor's log explained it: at the moment of the push, `harbor-core` asked Trivy for its metadata and got `context deadline exceeded`. Trivy was busy, the disk was busy with the build, and Harbor gave up on the scan-on-push without retrying. A minute later Trivy answered in 0.15 seconds, but nothing asked again. And because the first version's `curl` had no time limit, the "15 minutes" of polling could last longer. Commit `eca22aa` changed three things: the wait tells `None` from `Pending`, it asks Harbor for a scan when none has started after a minute, and every `curl` has `--max-time 30`. The CI robot got `create` on `scan` for that request, applied with the second OpenTofu stage (Article 12). The lesson: **an automatic trigger can be lost, so a wait should check that the thing it waits for has started.**

**A colon made a workflow invisible.** An earlier smoke-test workflow for the runners (Article 13) had this line:

```yaml
run: curl -sk -o /dev/null -w "Harbor /v2/: HTTP %{http_code}\n" https://harbor.localhost:9443/v2/
```

In YAML, a colon followed by a space starts a key, and YAML knows nothing about the shell's quotes. The file failed to parse, so GitHub saw no triggers at all; starting it by hand gave `Workflow does not have 'workflow_dispatch' trigger`. The fix was a block value, `run: |`, with the command on the next, indented line. Everything in a block is plain text, colons included.

**A weekly rebuild of the same commit would change nothing.** The first pipeline tagged images `sha-<commit>`. When the weekly rebuild was added (commit `a1d2908`), that was no longer enough: a Monday rebuild of an unchanged `main` computes the same tag, `sed` writes the same line, and `git commit` fails with "nothing to commit". Argo CD would see no change either, so the patched image would never run. The run number makes every tag unique.

**Keyless signing would have published our image names.** Cosign's best-known mode is **keyless**: the job proves its identity to Sigstore's public certificate service instead of holding a key, and the signature goes into the public Rekor log, image name included. That would publish every image name and digest in a permanent public log, so ADR 0008 chose our own key pair. Cosign 3 still uploads to the log by default when you sign with a key; the empty signing config is what stops it.

**After a release, your next push is rejected.** Each code push produces a second commit on `main`: the bot's deploy commit. Your local `main` lacks it, so your next `git push` is refused. Run `git pull --rebase` before pushing, exactly as the workflow does before its own push.

## Try it yourself

With the platform running and at least one release done, look at the bot's commits:

```bash
git pull --rebase
git log --oneline --author='github-actions' -4
```

On the reference project, after run 11:

```text
c6f9544 Deploy ingestion-api sha-eca22aa-r11
f0b47a9 Deploy ingestion-api sha-19a47b2-r9
3a26f76 Deploy ingestion-api sha-75ba3be-r8
e59209b Deploy ingestion-api sha-fe938e6-r5
```

Each tag names the commit built and the run that built it. The missing runs are the failures told above: 6 failed while signing, 7 waited in vain for the scan, and 10 was cancelled while it waited for a scan that never started.

Then verify the deployed image's signature yourself, with the public key:

```powershell
. deploy/k3d/common.ps1
$tag = (Select-String '^\s+tag:\s*(\S+)' deploy/helm/ingestion-api/values.yaml).Matches[0].Groups[1].Value
Invoke-Tool cosign @('verify', '--key', '/work/deploy/cosign/cosign.pub', '--insecure-ignore-tlog',
    "harbor.localhost:9443/tracestock/ingestion-api:$tag") -PassEnvironment @('SSL_CERT_FILE=/tb/.tracestock/tracestock-root-ca.crt')
```

- **`$tag`** is read from the chart's values file.
- **`/work/deploy/cosign/cosign.pub`** is the committed public key, seen from inside the toolbox.
- **`SSL_CERT_FILE`** points at our CA in `~/.tracestock`. On Linux, `trust.ps1`, which `up.ps1` runs, writes it there (Article 10). On Windows, run the `sops decrypt` command from `docs/new-machine.md`, but end it with `Set-Content -NoNewline (Join-Path $HOME '.tracestock/tracestock-root-ca.crt')`, so the file lands in `~/.tracestock` instead of the temp folder.
- cosign looks up the tag's digest and checks the signature of that digest. If the check fails, it exits with an error and `Invoke-Tool` stops.

Success prints a `WARNING` that skipping the transparency log is insecure, then `The signatures were verified against the specified public key` and one line of JSON with the image's `docker-manifest-digest`. PowerShell shows the warning in red because cosign writes it to stderr; it is expected, since we chose not to use the public log. On a slow disk the call takes up to a minute, because the toolbox container starts first.

To see a failure, set `$env:COSIGN_PASSWORD` and generate a throwaway pair as in "The key pair" above, but with `--output-key-prefix /tb/.tracestock/throwaway`. Run the same verify with `--key /tb/.tracestock/throwaway.pub`. It exits with `no matching attestations ... Found: 0, Expected 1`: the signature exists, but not from that key. Then delete `throwaway.key` and `throwaway.pub` from `~/.tracestock`.

## Summary

- **`release.yml`** runs on code pushes, every Monday, and by hand: test, build, push, wait for the scan, sign, deploy.
- The **.NET SDK builds and pushes the image** (`/t:PublishContainer`), with no Dockerfile and no Docker in the runner. Everything after the build uses the **digest**.
- Harbor serves no image while it scans, so the job **waits for the scan**. In a pod, curl needs **`getent` plus `--resolve`**, because it maps `*.localhost` to `127.0.0.1` itself.
- **Cosign signs by digest with our own key**, an **empty signing config** keeps names out of public logs, and the job **verifies** with the committed `cosign.pub`.
- The private key lives in **SOPS** and reaches the job through **OpenTofu**, the Secret `ci-signing` and **`envFrom`**, never through GitHub.
- The job deploys by **committing the new tag**, `sha-<commit>-r<run>`, and Argo CD does the rest.
- Use **`run: |`** in workflows, and **`git pull --rebase`** before you push.

## Next

The pipeline now proves where an image came from, but not that it is safe. A signed image can still contain a library with a known vulnerability; Harbor's scans of our service once listed 37 Medium findings in its base image. And the runners that built it used to run a privileged Docker container. The next article is about supply-chain security: how a scanner reads an image, why we kept the Ubuntu chiseled base image and added a weekly rebuild and a daily re-scan, and how removing Docker from the runners closed the biggest hole in the build system.
