# Shared helpers for up.ps1 and sync.ps1. Every helper throws on the first failure.
# The host needs only Docker, PowerShell, git and ~/.tracestock/age.key; every other CLI
# (k3d, tofu, kubectl, helm, sops, age) runs in the toolbox image (ADR 0005).
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$ClusterName = 'tracestock'
$NetworkName = "k3d-$ClusterName"
$AppNamespace = 'tracestock'   # TraceStock's own services; their images come from Harbor
$RootApp = 'root'              # app of apps, made by deploy/tofu/main.tf
$RepoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$TraceStockHome = Join-Path $HOME '.tracestock'
$ToolboxDir = Join-Path $RepoRoot 'deploy/toolbox'
# Kubeconfig for the toolbox. On Linux the toolbox uses the host network and reaches the API at
# 127.0.0.1:6550; on Docker Desktop it goes through host.docker.internal.
$ToolboxKubeconfig = '/tb/.tracestock/kubeconfig'

# Pull-through caches outside the cluster, so a recreate pulls images from local disk.
$Caches = @(
    @{ Name = 'docker-io-cache';       Url = 'https://registry-1.docker.io'; Port = 5101 }
    @{ Name = 'quay-io-cache';         Url = 'https://quay.io';              Port = 5102 }
    @{ Name = 'ghcr-io-cache';         Url = 'https://ghcr.io';              Port = 5103 }
    @{ Name = 'registry-k8s-io-cache'; Url = 'https://registry.k8s.io';      Port = 5104 }
)

function Invoke-Native {
    param([Parameter(Mandatory)][string]$Exe, [string[]]$Arguments)
    $output = & $Exe @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $output | Select-Object -Last 5 | ForEach-Object { Write-Host "  $_" }
        throw "$Exe $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
    }
    $output
}

function Write-Step([string]$Message) {
    Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $Message)
}

# The image tag is a hash of the Dockerfile, so a changed Dockerfile builds a new image once.
function Get-ToolboxImage {
    $hash = (Get-FileHash (Join-Path $ToolboxDir 'Dockerfile') -Algorithm SHA256).Hash.Substring(0, 12).ToLower()
    $image = "tracestock-toolbox:$hash"
    docker image inspect $image *> $null
    if ($LASTEXITCODE -ne 0) {
        Write-Step "Building toolbox image $image"
        Invoke-Native docker @('build', '-q', '-t', $image, $ToolboxDir) | Out-Null
    }
    $image
}
$ToolboxImage = Get-ToolboxImage

# Runs one CLI in the toolbox, with the repo at /work and ~/.tracestock at /tb/.tracestock.
# k3d gets the host kubeconfig (so host tools keep working); everything else uses the toolbox one.
# -Volumes adds mounts, each as "<host path>:<container path>". -PassEnvironment adds variables, each
# as "NAME=value", or as "NAME" to pass the host's value without putting it on the command line.
function Invoke-Tool {
    param([Parameter(Mandatory)][string]$Tool, [string[]]$Arguments, [string]$WorkDir = '', [string[]]$Volumes = @(),
        [string[]]$PassEnvironment = @())
    New-Item -ItemType Directory -Force $TraceStockHome, (Join-Path $HOME '.kube') | Out-Null
    $run = @('run', '--rm', '-i',
        '-v', "${RepoRoot}:/work", '-w', "/work/$WorkDir",
        '-v', "${TraceStockHome}:/tb/.tracestock",
        '-v', "$(Join-Path $HOME '.kube'):/tb/.kube",
        '-v', '/var/run/docker.sock:/var/run/docker.sock',
        '-v', 'tracestock-tofu-plugins:/tb/.terraform.d/plugin-cache',
        '-e', 'SOPS_AGE_KEY_FILE=/tb/.tracestock/age.key')
    foreach ($volume in $Volumes) { $run += @('-v', $volume) }
    foreach ($variable in $PassEnvironment) { $run += @('-e', $variable) }
    if ($IsLinux) {
        # Own user, so written files stay yours; the socket's group, so Docker still works.
        $run += @('--network', 'host', '-u', "$(id -u):$(id -g)", '--group-add', "$(stat -c %g /var/run/docker.sock)")
    }
    else {
        # Docker Desktop: harbor.localhost:9443 is published on the host, reached through host-gateway.
        $run += @('--add-host', 'harbor.localhost:host-gateway')
    }
    if ($Tool -ne 'k3d') {
        $harborApi = if ($IsLinux) { 'https://127.0.0.1:9443' } else { 'https://host.docker.internal:9443' }
        $run += @('-e', "KUBECONFIG=$ToolboxKubeconfig", '-e', "TF_VAR_kubeconfig_path=$ToolboxKubeconfig",
            '-e', "TF_VAR_harbor_api_url=$harborApi")
    }
    Invoke-Native docker ($run + @($ToolboxImage, $Tool) + $Arguments)
}

function Update-ToolboxKubeconfig {
    $config = (Invoke-Tool k3d @('kubeconfig', 'get', $ClusterName)) -join "`n"
    if (-not $IsLinux) {
        $config = $config.Replace('https://127.0.0.1:6550', 'https://host.docker.internal:6550')
    }
    [IO.File]::WriteAllText((Join-Path $TraceStockHome 'kubeconfig'), $config + "`n")
}

function Test-ContainerRunning([string]$Name) {
    $state = docker inspect -f '{{.State.Running}}' $Name 2>$null
    $LASTEXITCODE -eq 0 -and $state -eq 'true'
}

function Test-ContainerExists([string]$Name) {
    docker inspect $Name *> $null
    $LASTEXITCODE -eq 0
}

# Creates missing caches. Starting stopped ones is left to Start-Caches, after the cluster,
# so a cache can never take the server's fixed IP.
function New-MissingCaches {
    foreach ($cache in $Caches) {
        if (Test-ContainerExists "k3d-$($cache.Name)") { continue }
        Write-Step "Creating cache $($cache.Name) for $($cache.Url)"
        Invoke-Tool k3d @('registry', 'create', $cache.Name,
            '--port', "127.0.0.1:$($cache.Port)",
            '--proxy-remote-url', $cache.Url,
            '--volume', "tracestock-$($cache.Name):/var/lib/registry") | Out-Null
    }
}

function Start-Caches {
    foreach ($cache in $Caches) {
        $name = "k3d-$($cache.Name)"
        if (-not (Test-ContainerRunning $name)) { Invoke-Native docker @('start', $name) | Out-Null }
    }
}

# Docker restarts containers in random order after a reboot, and a node or registry can then
# take the server's fixed IP. With auto-restart off, up.ps1 starts them in the right order.
function Disable-AutoRestart {
    $names = @(docker network inspect $NetworkName -f '{{range .Containers}}{{.Name}} {{end}}' 2>$null) -split ' ' |
        Where-Object { $_ }
    $names += $Caches | ForEach-Object { "k3d-$($_.Name)" }
    Invoke-Native docker (@('update', '--restart=no') + ($names | Select-Object -Unique)) | Out-Null
}

function Wait-Nodes([int]$TimeoutSeconds = 90) {
    Invoke-Tool kubectl @('wait', '--for=condition=Ready', 'nodes', '--all',
        "--timeout=$($TimeoutSeconds)s", '--request-timeout=10s') | Out-Null
}

# Waits until every Argo CD app is Synced and Healthy. With -Since, an app only counts after a
# reconcile that started after that time, so a stale "Healthy" from before a push is ignored.
# With -PlatformOnly, apps deployed to the tracestock namespace are skipped: their images live in
# Harbor, which is empty on a fresh cluster until the Release workflow pushes them.
# Root counts for sync, not health: its health is its children's, which can lag for minutes and
# would block -PlatformOnly on a tracestock app.
function Wait-Apps {
    param([int]$TimeoutSeconds = 180, [Nullable[datetime]]$Since = $null, [switch]$PlatformOnly)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $pending = @()
    do {
        $json = $null
        try { $json = Invoke-Tool kubectl @('-n', 'argocd', 'get', 'applications', '-o', 'json', '--request-timeout=10s') } catch { }
        if ($json) {
            $apps = ($json | ConvertFrom-Json).items
            if ($PlatformOnly) { $apps = $apps | Where-Object { $_.spec.destination.namespace -ne $AppNamespace } }
            $failed = $apps | Where-Object { $_.status.operationState.phase -in 'Failed', 'Error' }
            if ($failed) {
                $failed | ForEach-Object { Write-Host "  $($_.metadata.name): $($_.status.operationState.message)" }
                throw 'Argo CD sync failed'
            }
            $pending = $apps | Where-Object {
                $_.status.sync.status -ne 'Synced' -or
                ($_.metadata.name -ne $RootApp -and $_.status.health.status -ne 'Healthy') -or
                ($Since -and ([datetime]$_.status.reconciledAt).ToUniversalTime() -lt $Since)
            }
            if ($apps -and -not $pending) {
                Write-Step "All $($apps.Count) apps are Synced and Healthy"
                return
            }
        }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $deadline)

    $pending | ForEach-Object {
        Write-Host "  $($_.metadata.name): $($_.status.sync.status)/$($_.status.health.status) $($_.status.conditions.message)"
    }
    throw "Apps not ready after $TimeoutSeconds seconds"
}
