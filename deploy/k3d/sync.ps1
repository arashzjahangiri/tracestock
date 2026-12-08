#Requires -Version 7
# Run after `git push`: makes Argo CD read the new commit now, then waits until every app has
# reconciled it and is Synced and Healthy. Fails fast on a sync error, with the app's message.
# Usage: pwsh deploy/k3d/sync.ps1 [-TimeoutSeconds 180]
param([int]$TimeoutSeconds = 180)

. "$PSScriptRoot/common.ps1"
$started = Get-Date

Invoke-Native git @('-C', $RepoRoot, 'fetch', '-q', 'origin', 'main') | Out-Null
$head = (Invoke-Native git @('-C', $RepoRoot, 'rev-parse', 'HEAD')).Trim()
$remote = (Invoke-Native git @('-C', $RepoRoot, 'rev-parse', 'origin/main')).Trim()
if ($head -ne $remote) {
    throw "HEAD $($head.Substring(0, 7)) is not origin/main $($remote.Substring(0, 7)); push first"
}

$since = (Get-Date).ToUniversalTime().AddSeconds(-1)
Write-Step "Refreshing all apps for $($head.Substring(0, 7))"
Invoke-Native $Kubectl @('-n', 'argocd', 'annotate', 'applications', '--all',
    'argocd.argoproj.io/refresh=normal', '--overwrite', '--request-timeout=10s') | Out-Null

Wait-Apps -TimeoutSeconds $TimeoutSeconds -Since $since
Write-Step ("Done in {0:mm\:ss}" -f ((Get-Date) - $started))
