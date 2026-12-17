#Requires -Version 7
# Brings the local cluster to a working state with the least work:
#   healthy  -> checks only (seconds)
#   broken   -> stop + start, server first (about a minute)
#   missing  -> create + tofu apply (minutes; images come from the local caches)
# Usage: pwsh deploy/k3d/up.ps1 [-Recreate]
param([switch]$Recreate)

. "$PSScriptRoot/common.ps1"
$started = Get-Date

# The age key is committed in secrets/age.key (ADR 0005), so a fresh clone sets itself up.
$ageKey = Join-Path $TraceStockHome 'age.key'
if (-not (Test-Path $ageKey)) {
    New-Item -ItemType Directory -Force $TraceStockHome | Out-Null
    Copy-Item (Join-Path $RepoRoot 'secrets/age.key') $ageKey
    Write-Step "Copied secrets/age.key to $ageKey"
}

# On a Linux host the cluster shares the host kernel. Without br_netfilter, a pod that calls a
# pod on the same node through a Service gets no answer, so DNS and Harbor time out while every
# pod looks Running (found 2026-12-17 after a reboot). Docker Desktop's VM loads it itself.
if ($IsLinux -and (Get-Content '/proc/sys/net/bridge/bridge-nf-call-iptables' -ErrorAction SilentlyContinue) -ne '1') {
    throw ('The kernel module br_netfilter is not loaded, so Services inside the cluster do not work. Run: ' +
        'sudo modprobe br_netfilter && echo br_netfilter | sudo tee /etc/modules-load.d/br_netfilter.conf')
}

New-MissingCaches

if ($Recreate) {
    Write-Step "Deleting cluster $ClusterName"
    Invoke-Tool k3d @('cluster', 'delete', $ClusterName) | Out-Null
}

$exists = @((Invoke-Tool k3d @('cluster', 'list', '-o', 'json') | ConvertFrom-Json).name) -contains $ClusterName
$nodes = "k3d-$ClusterName-server-0", "k3d-$ClusterName-agent-0", "k3d-$ClusterName-serverlb"

function Test-ApiReady {
    try { (Invoke-Tool kubectl @('get', '--raw', '/readyz', '--request-timeout=5s')) -eq 'ok' } catch { $false }
}

if (-not $exists) {
    Write-Step "Creating cluster $ClusterName"
    Invoke-Tool k3d @('cluster', 'create', '--config', '/work/deploy/k3d/cluster.yaml', '--timeout', '180s') | Out-Null
    Update-ToolboxKubeconfig
    Disable-AutoRestart
    Wait-Nodes
    Write-Step 'Bootstrapping Argo CD with OpenTofu'
    Invoke-Tool tofu @('init', '-input=false', '-no-color') -WorkDir 'deploy/tofu' | Out-Null
    Invoke-Tool tofu @('apply', '-auto-approve', '-input=false', '-no-color') -WorkDir 'deploy/tofu' | Out-Null
    $appTimeout = 900
}
else {
    Update-ToolboxKubeconfig
    if (($nodes | Where-Object { -not (Test-ContainerRunning $_) }) -or -not (Test-ApiReady)) {
        # Right after a Docker restart the server can be stopped mid-start, so one retry is allowed.
        foreach ($attempt in 1, 2) {
            Write-Step "Restarting cluster $ClusterName, server first (attempt $attempt)"
            Invoke-Tool k3d @('cluster', 'stop', $ClusterName) | Out-Null
            try {
                Invoke-Tool k3d @('cluster', 'start', $ClusterName, '--timeout', '120s') | Out-Null
                break
            }
            catch {
                if ($attempt -eq 2) { throw }
            }
        }
        Disable-AutoRestart
        Wait-Nodes
        $appTimeout = 300
    }
    else {
        Write-Step "Cluster $ClusterName is running"
        $appTimeout = 60
    }
}

Start-Caches

# Harbor exists only after the platform syncs, so its project and CI robot come from a second
# OpenTofu stage. Skipped when its output already exists, to keep the healthy path fast.
$robotSecret = try { Invoke-Tool kubectl @('-n', 'arc-runners', 'get', 'secret', 'harbor-robot-ci', '-o', 'name') } catch { $null }
$configureHarbor = -not $exists -or -not $robotSecret
# The TraceStock services wait for their images, which come from Harbor: the platform comes first.
Wait-Apps -TimeoutSeconds $appTimeout -PlatformOnly
if ($configureHarbor) {
    Write-Step 'Configuring Harbor project and CI robot'
    Invoke-Tool tofu @('init', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
    Invoke-Tool tofu @('apply', '-auto-approve', '-input=false', '-no-color') -WorkDir 'deploy/tofu/harbor' | Out-Null
}

# Each machine has its own Harbor, and a release pushes only to one of them: build any deployed
# tag this Harbor lacks (ADR 0010). On a fresh cluster this fills the empty Harbor.
& "$PSScriptRoot/images.ps1"

Wait-Apps -TimeoutSeconds $appTimeout

# Trust the root CA on this machine (Linux). Silent and container-free when already done; asks
# for sudo once on a new machine. A failure here never fails the cluster start.
try { & "$PSScriptRoot/trust.ps1" -Auto }
catch { Write-Step "Could not trust the root CA ($($_.Exception.Message)); run pwsh deploy/k3d/trust.ps1" }
Write-Step ("Done in {0:mm\:ss}" -f ((Get-Date) - $started))
