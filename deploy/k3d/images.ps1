#Requires -Version 7
# Makes this machine's Harbor hold every image tag that Git deploys. Each machine has its own
# Harbor, but the Release workflow pushes only to the Harbor of the cluster whose runner took the
# job, so after switching machines a tag can be missing here (ADR 0010). A missing tag is rebuilt
# from its commit, pushed under the same tag, scanned and signed, as release.yml does.
# up.ps1 runs this; the healthy path is one anonymous Harbor call per chart.
# Usage: pwsh deploy/k3d/images.ps1

. "$PSScriptRoot/common.ps1"

$registry = 'harbor.localhost:9443'
$sdkImage = 'mcr.microsoft.com/dotnet/sdk:10.0'
$caFile = Join-Path $TraceStockHome 'tracestock-root-ca.crt'

function Get-Secret([string]$Namespace, [string]$Name) {
    $data = (Invoke-Tool kubectl @('-n', $Namespace, 'get', 'secret', $Name, '-o', 'json') | ConvertFrom-Json).data
    $values = @{}
    $data.PSObject.Properties | ForEach-Object { $values[$_.Name] = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_.Value)) }
    $values
}

# Chart deploy/helm/<name>: .NET image from src/<Name.In.Pascal.Case> (ingestion-api -> Ingestion.Api).
# Manifest under deploy/gitops/platform naming tracestock/<name>: image from python/<name>/Dockerfile.
function Get-DeployedImages {
    foreach ($chart in Get-ChildItem (Join-Path $RepoRoot 'deploy/helm') -Directory) {
        $valuesFile = Join-Path $chart.FullName 'values.yaml'
        if (-not (Test-Path $valuesFile)) { continue }
        $values = Get-Content $valuesFile
        $repository = ($values | Select-String "^\s+repository:\s*$([regex]::Escape($registry))/(\S+)").Matches.Groups[1].Value
        $tag = ($values | Select-String '^\s+tag:\s*(sha-([0-9a-f]{7})-r\d+)\s*$').Matches
        if (-not $repository -or -not $tag) { continue }
        $project = 'src/' + (($chart.Name -split '-' | ForEach-Object { $_.Substring(0, 1).ToUpper() + $_.Substring(1) }) -join '.')
        if (-not (Test-Path (Join-Path $RepoRoot $project))) { throw "Chart $($chart.Name) has no project $project" }
        [pscustomobject]@{ Kind = 'dotnet'; Repository = $repository; Tag = $tag[0].Groups[1].Value
            Commit = $tag[0].Groups[2].Value; Project = $project }
    }
    $pattern = "image:\s*$([regex]::Escape($registry))/(tracestock/([a-z0-9-]+)):(sha-([0-9a-f]{7})-r\d+)\s*$"
    $manifests = Get-ChildItem (Join-Path $RepoRoot 'deploy/gitops/platform') -Recurse -Filter *.yaml
    foreach ($match in ($manifests | Select-String $pattern).Matches) {
        $name = $match.Groups[2].Value
        if (-not (Test-Path (Join-Path $RepoRoot "python/$name/Dockerfile"))) { throw "Image $name has no python/$name/Dockerfile" }
        [pscustomobject]@{ Kind = 'dockerfile'; Repository = $match.Groups[1].Value; Tag = $match.Groups[3].Value
            Commit = $match.Groups[4].Value; Project = $name }
    }
}

# The commit goes in as a tar on stdin, so the build writes nothing to the host. Restored
# packages stay in the tracestock-nuget volume for the next build. Returns the pushed digest.
function Build-DotnetImage($Image, [string]$Commit) {
    $network = if ($IsLinux) { @('--network', 'host') } else { @('--add-host', 'harbor.localhost:host-gateway') }
    $build = 'mkdir /src && tar -x -C /src && cd /src && ' +
        'cat /etc/ssl/certs/ca-certificates.crt /ca/tracestock-root-ca.crt > /tmp/ca-bundle.crt && ' +
        'SSL_CERT_FILE=/tmp/ca-bundle.crt dotnet publish "$PROJECT" -c Release /t:PublishContainer -v q ' +
        '-p:ContainerRegistry="$HARBOR_REGISTRY" -p:ContainerImageTags="$TAG" -getProperty:GeneratedContainerDigest'
    $env:DOTNET_CONTAINER_REGISTRY_UNAME = $robot.HARBOR_USERNAME
    $env:DOTNET_CONTAINER_REGISTRY_PWORD = $robot.HARBOR_PASSWORD
    try {
        $run = @('run', '--rm', '-i') + $network + @(
            '-v', 'tracestock-nuget:/root/.nuget/packages', '-v', "${TraceStockHome}:/ca:ro",
            '-e', 'DOTNET_CONTAINER_REGISTRY_UNAME', '-e', 'DOTNET_CONTAINER_REGISTRY_PWORD',
            '-e', "HARBOR_REGISTRY=$registry", '-e', "PROJECT=$($Image.Project)", '-e', "TAG=$($Image.Tag)",
            '-e', 'DOTNET_CLI_TELEMETRY_OPTOUT=1', '-e', 'DOTNET_NOLOGO=1',
            $sdkImage, 'sh', '-c', $build)
        $digest = (git -C $RepoRoot archive --format=tar $Commit | docker @run 2>&1 | Select-Object -Last 1).ToString().Trim()
        if ($LASTEXITCODE -ne 0 -or $digest -notlike 'sha256:*') { throw "Image build for $($Image.Repository) failed: $digest" }
        $digest
    }
    finally {
        Remove-Item Env:DOTNET_CONTAINER_REGISTRY_UNAME, Env:DOTNET_CONTAINER_REGISTRY_PWORD -ErrorAction SilentlyContinue
    }
}

# Context: the commit's python/ folder as a tar on stdin. No attestations: they make the push an index
# whose inner manifest Harbor refuses as unsigned (412). The login lives in a throwaway Docker config.
function Build-DockerfileImage($Image, [string]$Commit) {
    $ref = "$registry/$($Image.Repository):$($Image.Tag)"
    $git = @('-C', $RepoRoot, 'archive', '--format=tar', "${Commit}:python")
    git @git | docker build -q --provenance=false --sbom=false -t $ref -f "$($Image.Project)/Dockerfile" - | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Image build for $ref failed" }
    $config = Join-Path $TraceStockHome 'docker-push'
    $previous = $env:DOCKER_CONFIG
    $env:DOCKER_CONFIG = $config
    try {
        # The login goes straight into this throwaway config instead of through `docker login`:
        # with no auth in the file, Docker Desktop's CLI uses its credential helper, which cannot
        # reach the Windows credential store from an SSH session.
        New-Item -ItemType Directory -Force $config | Out-Null
        $auth = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($robot.HARBOR_USERNAME):$($robot.HARBOR_PASSWORD)"))
        $json = @{ auths = @{ $registry = @{ auth = $auth } } } | ConvertTo-Json -Depth 3
        [IO.File]::WriteAllText((Join-Path $config 'config.json'), $json)
        Invoke-Native docker @('push', '-q', $ref) | Out-Null
    }
    finally {
        $env:DOCKER_CONFIG = $previous
        Remove-Item $config -Recurse -Force -ErrorAction SilentlyContinue
    }
    $repoDigest = docker image inspect $ref --format '{{index .RepoDigests 0}}'
    $digest = ($repoDigest -split '@')[1]
    if ($digest -notlike 'sha256:*') { throw "No digest for $ref after push: $repoDigest" }
    $digest
}

# The tracestock project is public (pull is anonymous), so the check needs no secret. Only 404
# means "missing"; any other failure stops, so a Harbor that is still starting never triggers a build.
# Right after a restart Harbor answers 503 or fails TLS for a while: curl retries those for up to
# 3 minutes (--retry-all-errors covers the TLS failure; a 404 is never retried without --fail).
function Get-Artifact([string]$Repository, [string]$Reference) {
    $project, $name = $Repository -split '/', 2
    $path = "/api/v2.0/projects/$project/repositories/$([uri]::EscapeDataString($name))/artifacts/${Reference}?with_scan_overview=true&with_accessory=true"
    $body = Join-Path $TraceStockHome 'harbor-artifact.json'
    $code = Invoke-Native curl @('-s', '-k', '-o', $body, '-w', '%{http_code}',
        '--retry', '60', '--retry-delay', '3', '--retry-max-time', '180', '--retry-all-errors',
        '--resolve', 'harbor.localhost:9443:127.0.0.1', "https://harbor.localhost:9443$path")
    switch ("$code") {
        '200' { Get-Content $body -Raw | ConvertFrom-Json }
        '404' { $null }
        default { throw "Harbor answered $code for $Repository@$Reference" }
    }
}

$missing = @(Get-DeployedImages | Where-Object {
        $artifact = Get-Artifact $_.Repository $_.Tag
        -not $artifact -or 'signature.cosign' -notin @($artifact.accessories | ForEach-Object type)
    })
if (-not $missing) { return }

# The same robot and signing key as release.yml (Secrets from deploy/tofu, ADR 0008).
$robot = Get-Secret 'arc-runners' 'harbor-robot-ci'
$signing = Get-Secret 'arc-runners' 'ci-signing'
[IO.File]::WriteAllText($caFile, $signing.TRACESTOCK_ROOT_CA.Trim() + "`n")

foreach ($image in $missing) {
    $ref = "$registry/$($image.Repository):$($image.Tag)"
    Write-Step "Harbor has no signed $ref (released on another machine): building it from $($image.Commit)"
    # Fetch only when the commit is missing: over SSH on Windows, git cannot reach the stored
    # GitHub login, and a clone kept in step with git push needs no fetch.
    git -C $RepoRoot cat-file -e "$($image.Commit)^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) { Invoke-Native git @('-C', $RepoRoot, 'fetch', '-q', 'origin') | Out-Null }
    $commit = (Invoke-Native git @('-C', $RepoRoot, 'rev-parse', "$($image.Commit)^{commit}")).Trim()

    $digest = if ($image.Kind -eq 'dotnet') { Build-DotnetImage $image $commit } else { Build-DockerfileImage $image $commit }

    # Harbor refuses to serve an image while its scan runs, and cosign must read the manifest.
    Write-Step "Pushed $ref; waiting for the Harbor scan"
    $deadline = (Get-Date).AddMinutes(15)
    do {
        Start-Sleep -Seconds 5
        $scan = (Get-Artifact $image.Repository $digest).scan_overview.PSObject.Properties.Value | Select-Object -First 1
        if ($scan.scan_status -in 'Error', 'Stopped') { throw "Harbor scan of $ref ended with $($scan.scan_status)" }
    } until ($scan.scan_status -eq 'Success' -or (Get-Date) -gt $deadline)
    if ($scan.scan_status -ne 'Success') { throw "Harbor scan of $ref not done after 15 minutes" }

    # Same key and same no-transparency-log signing config as release.yml.
    $digestRef = "$registry/$($image.Repository)@$digest"
    $env:COSIGN_PRIVATE_KEY = $signing.COSIGN_PRIVATE_KEY
    $env:COSIGN_PASSWORD = $signing.COSIGN_PASSWORD
    try {
        $tls = @('SSL_CERT_FILE=/tb/.tracestock/tracestock-root-ca.crt')
        Invoke-Tool cosign @('sign', '--yes', '--key', 'env://COSIGN_PRIVATE_KEY',
            '--signing-config', '/work/deploy/cosign/signing-config.json',
            '--registry-username', $robot.HARBOR_USERNAME, '--registry-password', $robot.HARBOR_PASSWORD,
            $digestRef) -PassEnvironment (@('COSIGN_PRIVATE_KEY', 'COSIGN_PASSWORD') + $tls) | Out-Null
        Invoke-Tool cosign @('verify', '--key', '/work/deploy/cosign/cosign.pub', '--insecure-ignore-tlog',
            '--registry-username', $robot.HARBOR_USERNAME, '--registry-password', $robot.HARBOR_PASSWORD,
            $digestRef) -PassEnvironment $tls | Out-Null
    }
    finally {
        Remove-Item Env:COSIGN_PRIVATE_KEY, Env:COSIGN_PASSWORD -ErrorAction SilentlyContinue
    }
    Write-Step "Signed $ref ($($scan.severity), $($scan.summary.total) findings)"
}

# Pods that gave up pulling wait up to 5 minutes before the next try, so start them again now.
$pods = (Invoke-Tool kubectl @('get', 'pods', '-A', '--field-selector=status.phase=Pending', '-o', 'json',
        '--request-timeout=10s') | ConvertFrom-Json).items |
    Where-Object { $_.spec.containers.image -like "$registry/tracestock/*" }
foreach ($pod in $pods) {
    Invoke-Tool kubectl @('-n', $pod.metadata.namespace, 'delete', 'pod', $pod.metadata.name, '--wait=false',
        '--request-timeout=10s') | Out-Null
}
