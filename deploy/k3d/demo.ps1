#Requires -Version 7
# P1 demo and end-to-end check: a release on GitHub becomes a signed image in Harbor, Argo CD
# deploys it, /hello serves the new build, and its trace is in Tempo. Guide: docs/demos/p1-platform.md
# Usage: pwsh deploy/k3d/demo.ps1

. "$PSScriptRoot/common.ps1"
$started = Get-Date

$service = 'ingestion-api'
$valuesFile = 'deploy/helm/ingestion-api/values.yaml'
$helloUrl = 'http://127.0.0.1:9080/hello'

function Get-Hello {
    Invoke-RestMethod $helloUrl -Headers @{ Host = 'ingestion.localhost' } -TimeoutSec 10
}

# Calls an HTTPS UI on the loopback ingress. -k: local, read-only calls; certificate trust differs per OS.
function Invoke-LocalApi([string]$HostName, [string]$Path, [string]$Credential) {
    $json = Invoke-Native curl @('-s', '-f', '-k', '--resolve', "${HostName}:9443:127.0.0.1",
        '-u', $Credential, "https://${HostName}:9443$Path")
    ($json -join "`n") | ConvertFrom-Json
}

function Wait-Until([scriptblock]$Condition, [int]$TimeoutSeconds, [string]$What) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $result = try { & $Condition } catch { $null }
        if ($result) { return $result }
        Start-Sleep -Seconds 3
    }
    throw "Timed out after $TimeoutSeconds s waiting for $What"
}

Write-Step '1/7 Platform'
Wait-Apps -TimeoutSeconds 60
$before = (Get-Hello).version
Write-Step "      /hello serves build $before"

Write-Step '2/7 Start a release on GitHub (release.yml, workflow_dispatch)'
$dispatchedAt = (Get-Date).ToUniversalTime().AddSeconds(-5)
Invoke-Native gh @('workflow', 'run', 'release.yml', '--ref', 'main') | Out-Null
$runId = Wait-Until -TimeoutSeconds 60 -What 'the release run to appear' {
    $runs = Invoke-Native gh @('run', 'list', '--workflow', 'release.yml', '--event', 'workflow_dispatch',
        '--limit', '5', '--json', 'databaseId,createdAt') | ConvertFrom-Json
    ($runs | Where-Object { ([datetime]$_.createdAt).ToUniversalTime() -ge $dispatchedAt } | Select-Object -First 1).databaseId
}

Write-Step "3/7 CI on the in-cluster runner: test, build, push, sign (run $runId)"
Invoke-Native gh @('run', 'watch', "$runId", '--exit-status', '--interval', '10') | Out-Null

Write-Step '4/7 The release committed the new tag to Git'
Invoke-Native git @('-C', $RepoRoot, 'fetch', '-q', 'origin', 'main') | Out-Null
$values = Invoke-Native git @('-C', $RepoRoot, 'show', "origin/main:$valuesFile")
$tag = ($values | Select-String '^\s+tag:\s*(\S+)').Matches[0].Groups[1].Value
if ($tag -eq $before) { throw "Tag in Git is still $before; the release did not commit a new one" }
Write-Step "      new build $tag"

Write-Step '5/7 Harbor: signed, scanned, SBOM'
$harborAdmin = "admin:$((& "$PSScriptRoot/credentials.ps1" harbor).Password)"
$artifactPath = "/api/v2.0/projects/tracestock/repositories/$service/artifacts/${tag}?with_scan_overview=true&with_accessory=true"
$artifact = Wait-Until -TimeoutSeconds 120 -What 'the Harbor scan' {
    $a = Invoke-LocalApi 'harbor.localhost' $artifactPath $harborAdmin
    $scan = $a.scan_overview.PSObject.Properties.Value | Select-Object -First 1
    if ($scan.scan_status -eq 'Success') { $a }
}
$scan = $artifact.scan_overview.PSObject.Properties.Value | Select-Object -First 1
$accessories = @($artifact.accessories | ForEach-Object type)
if ('signature.cosign' -notin $accessories) { throw "Image $tag has no cosign signature" }
Write-Step "      accessories: $($accessories -join ', '); highest severity: $($scan.severity); findings: $($scan.summary.total)"

Write-Step '6/7 Argo CD rolls out the new build'
Invoke-Tool kubectl @('-n', 'argocd', 'annotate', 'applications', '--all',
    'argocd.argoproj.io/refresh=normal', '--overwrite') | Out-Null
Wait-Until -TimeoutSeconds 180 -What "the Deployment to use $tag" {
    (Invoke-Tool kubectl @('-n', 'tracestock', 'get', 'deploy', $service,
        '-o', 'jsonpath={.spec.template.spec.containers[0].image}')) -like "*:$tag"
} | Out-Null
Invoke-Tool kubectl @('-n', 'tracestock', 'rollout', 'status', "deploy/$service", '--timeout=120s') | Out-Null
# Traefik can still route to the old pod for a moment after the rollout, so retry until the new build answers.
$hello = Wait-Until -TimeoutSeconds 30 -What "/hello to serve $tag" {
    $response = Get-Hello
    if ($response.version -eq $tag) { $response }
}
Write-Step "      /hello serves build $($hello.version), trace $($hello.traceId)"

Write-Step '7/7 The request trace in Tempo (through Grafana)'
$grafanaAdmin = "admin:$((& "$PSScriptRoot/credentials.ps1" grafana).Password)"
$trace = Wait-Until -TimeoutSeconds 60 -What 'the trace in Tempo' {
    Invoke-LocalApi 'grafana.localhost' "/api/datasources/proxy/uid/tempo/api/v2/traces/$($hello.traceId)" $grafanaAdmin
}
$spans = @($trace.trace.resourceSpans.scopeSpans.spans).Count
$pane = @{ t = @{ datasource = 'tempo'; queries = @(@{ refId = 'A'; datasource = @{ type = 'tempo'; uid = 'tempo' };
            queryType = 'traceql'; query = $hello.traceId }); range = @{ from = 'now-1h'; to = 'now' } } } | ConvertTo-Json -Depth 6 -Compress
Write-Step "      trace found with $spans span(s)"
Write-Step "      open: https://grafana.localhost:9443/explore?schemaVersion=1&panes=$([uri]::EscapeDataString($pane))"

Write-Step ("Done in {0:mm\:ss}: {1} -> {2}. Run 'git pull' to get the release's deploy commit." -f ((Get-Date) - $started), $before, $tag)
