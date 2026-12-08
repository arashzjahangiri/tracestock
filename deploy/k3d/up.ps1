#Requires -Version 7
# Brings the local cluster to a working state with the least work:
#   healthy  -> checks only (seconds)
#   broken   -> stop + start, server first (about a minute)
#   missing  -> create + tofu apply (minutes; images come from the local caches)
# Usage: pwsh deploy/k3d/up.ps1 [-Recreate]
param([switch]$Recreate)

. "$PSScriptRoot/common.ps1"
$started = Get-Date

New-MissingCaches

if ($Recreate) {
    Write-Step "Deleting cluster $ClusterName"
    Invoke-Native k3d @('cluster', 'delete', $ClusterName) | Out-Null
}

$exists = @((Invoke-Native k3d @('cluster', 'list', '-o', 'json') | ConvertFrom-Json).name) -contains $ClusterName
$nodes = "k3d-$ClusterName-server-0", "k3d-$ClusterName-agent-0", "k3d-$ClusterName-serverlb"

if (-not $exists) {
    Write-Step "Creating cluster $ClusterName"
    Invoke-Native k3d @('cluster', 'create', '--config', "$PSScriptRoot/cluster.yaml", '--timeout', '180s') | Out-Null
    Disable-AutoRestart
    Wait-Nodes
    Write-Step 'Bootstrapping Argo CD with OpenTofu'
    Invoke-Native tofu @("-chdir=$RepoRoot/deploy/tofu", 'apply', '-auto-approve', '-no-color') | Out-Null
    $appTimeout = 900
}
elseif (($nodes | Where-Object { -not (Test-ContainerRunning $_) }) -or
        -not ((& $Kubectl get --raw /readyz --request-timeout=5s 2>$null) -eq 'ok')) {
    # Right after a Docker restart the server can be stopped mid-start, so one retry is allowed.
    foreach ($attempt in 1, 2) {
        Write-Step "Restarting cluster $ClusterName, server first (attempt $attempt)"
        Invoke-Native k3d @('cluster', 'stop', $ClusterName) | Out-Null
        try {
            Invoke-Native k3d @('cluster', 'start', $ClusterName, '--timeout', '120s') | Out-Null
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

Start-Caches
Wait-Apps -TimeoutSeconds $appTimeout
Write-Step ("Done in {0:mm\:ss}" -f ((Get-Date) - $started))
