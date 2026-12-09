#Requires -Version 7
# Makes this Linux machine trust the TraceStock root CA, so https://*.localhost:9443 opens without
# warnings and `docker push harbor.localhost:9443/...` works. Linux has no single trust store, so
# the CA goes into each one: Chrome, every Firefox profile, the system store (curl, git, .NET,
# Python) and Docker. A second run changes nothing. The CA is stable across cluster rebuilds
# (ADR 0005), so a rebuild needs nothing new; a new Firefox profile is picked up on the next run.
# up.ps1 runs this with -Auto at the end. Windows: follow docs/new-machine.md section 3.
# Usage: pwsh deploy/k3d/trust.ps1
param(
    # From up.ps1: skip Windows quietly, and warn instead of failing when sudo is not possible.
    [switch]$Auto
)

. "$PSScriptRoot/common.ps1"

if (-not $IsLinux) {
    if (-not $Auto) { throw 'trust.ps1 covers Linux; on Windows follow docs/new-machine.md section 3' }
    return
}

$caName = 'tracestock'
$caFile = Join-Path $TraceStockHome 'tracestock-root-ca.crt'
$stateFile = Join-Path $TraceStockHome 'trusted'   # secrets hash, then one NSS store per line

# The CA is exported again only when the encrypted secrets change, so the healthy path starts no
# container: up.ps1 stays fast.
$secretsHash = (Get-FileHash (Join-Path $RepoRoot 'secrets/platform.enc.yaml')).Hash
$state = @(if (Test-Path $stateFile) { Get-Content $stateFile })
if (-not (Test-Path $caFile) -or $state.Count -eq 0 -or $state[0] -ne $secretsHash) {
    $pem = (Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml')) -join "`n"
    [IO.File]::WriteAllText($caFile, $pem.Trim() + "`n")
    $state = @($secretsHash)
}
$trustedStores = @($state | Select-Object -Skip 1)

function Test-SameFile([string]$Path) {
    (Test-Path $Path) -and (Get-FileHash $Path).Hash -eq (Get-FileHash $caFile).Hash
}

# 1. Chrome and Firefox ignore the system store: each NSS database gets the CA. certutil runs in
#    the toolbox as your own user, so the databases keep their owner. No sudo needed.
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

# 2-4. Machine-wide stores need sudo, so each is checked first: a trusted machine never prompts.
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
if (-not $missing) {
    if (-not $Auto) { Write-Step "The root CA is trusted by the system, Docker and $($nssDirs.Count) browser store(s)" }
    return
}

$hint = 'run pwsh deploy/k3d/trust.ps1 in a terminal'
if ($Auto -and [Console]::IsInputRedirected) {
    Write-Step "Root CA not yet trusted by: $(($missing | ForEach-Object Name) -join ', '); $hint"
    return
}
Write-Step "Trusting the root CA in: $(($missing | ForEach-Object Name) -join ', ') (sudo asks once)"
try {
    foreach ($step in $missing) {
        foreach ($command in $step.Run) {
            & sudo @command | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "sudo $($command -join ' ') failed with exit code $LASTEXITCODE" }
        }
    }
    Write-Step "The root CA is trusted by the system, Docker and $($nssDirs.Count) browser store(s)"
}
catch {
    if (-not $Auto) { throw }
    Write-Step "Could not trust the root CA ($($_.Exception.Message)); $hint"
}
