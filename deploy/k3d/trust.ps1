#Requires -Version 7
# Makes this Linux machine trust the TraceStock root CA, so https://*.localhost:9443 opens without
# warnings and `docker push harbor.localhost:9443/...` works. Linux has no single trust store, so
# the CA goes into each one: the system store (curl, git, .NET, Python), Docker, Chrome and every
# Firefox profile. Run once per machine; a second run changes nothing. The CA is stable across
# cluster rebuilds (ADR 0005), so a rebuild needs no new run, but a new Firefox profile does.
# Windows: follow docs/new-machine.md section 3 (it needs an admin prompt).
# Usage: pwsh deploy/k3d/trust.ps1

. "$PSScriptRoot/common.ps1"

if (-not $IsLinux) { throw 'trust.ps1 covers Linux; on Windows follow docs/new-machine.md section 3' }

$caName = 'tracestock'
$caFile = Join-Path $TraceStockHome 'tracestock-root-ca.crt'
$pem = (Invoke-Tool sops @('decrypt', '--extract', '["root_ca"]["crt"]', '/work/secrets/platform.enc.yaml')) -join "`n"
[IO.File]::WriteAllText($caFile, $pem.Trim() + "`n")

function Invoke-Sudo([string[]]$Arguments) {
    & sudo @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sudo $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

function Test-SameFile([string]$Path) {
    (Test-Path $Path) -and (Get-FileHash $Path).Hash -eq (Get-FileHash $caFile).Hash
}

# 1. Chrome and Firefox ignore the system store: each NSS database gets the CA. certutil runs in
#    the toolbox as your own user, so the databases keep their owner.
$nssDirs = @(Join-Path $HOME '.pki/nssdb')                                          # Chrome, Chromium
$nssDirs += @('snap/chromium/current/.pki/nssdb') | ForEach-Object { Join-Path $HOME $_ } | Where-Object { Test-Path $_ }
$firefoxRoots = @('.mozilla/firefox',                                               # deb / tarball
    'snap/firefox/common/.mozilla/firefox',                                         # snap (Ubuntu default)
    '.var/app/org.mozilla.firefox/.mozilla/firefox') |                              # flatpak
    ForEach-Object { Join-Path $HOME $_ } | Where-Object { Test-Path $_ }
$nssDirs += $firefoxRoots | ForEach-Object { Get-ChildItem -Directory $_ } |
    Where-Object { Test-Path (Join-Path $_.FullName 'cert9.db') } | ForEach-Object FullName

foreach ($dir in $nssDirs) {
    New-Item -ItemType Directory -Force $dir | Out-Null
    $mount = @("${dir}:/nss")
    if (-not (Test-Path (Join-Path $dir 'cert9.db'))) {
        Invoke-Tool certutil @('-d', 'sql:/nss', '-N', '--empty-password') -Volumes $mount | Out-Null
    }
    $listed = (Invoke-Tool certutil @('-d', 'sql:/nss', '-L') -Volumes $mount) -match "^$caName\s"
    if (-not $listed) {
        Write-Step "Adding the CA to $dir"
        Invoke-Tool certutil @('-d', 'sql:/nss', '-A', '-t', 'C,,', '-n', $caName,
            '-i', "/tb/.tracestock/$(Split-Path -Leaf $caFile)") -Volumes $mount | Out-Null
    }
}

# 2. System store: curl, git, .NET, Python and most other programs read it.
$systemCa = "/usr/local/share/ca-certificates/$caName-root-ca.crt"
if (-not (Test-SameFile $systemCa)) {
    Write-Step 'Adding the CA to the system store (sudo)'
    Invoke-Sudo @('install', '-D', '-m', '0644', $caFile, $systemCa)
    Invoke-Sudo @('update-ca-certificates')
}

# 3. Docker reads a CA per registry host:port, without a restart.
$dockerCa = '/etc/docker/certs.d/harbor.localhost:9443/ca.crt'
if (-not (Test-SameFile $dockerCa)) {
    Write-Step 'Adding the CA for Docker pushes to Harbor (sudo)'
    Invoke-Sudo @('install', '-D', '-m', '0644', $caFile, $dockerCa)
}

# 4. Browsers and curl resolve *.localhost themselves; the Docker daemon needs a hosts line.
if (-not (Select-String -Quiet -Path /etc/hosts -Pattern '^\s*127\.0\.0\.1\s.*\bharbor\.localhost\b')) {
    Write-Step 'Adding harbor.localhost to /etc/hosts (sudo)'
    Invoke-Sudo @('sh', '-c', 'echo "127.0.0.1 harbor.localhost" >> /etc/hosts')
}

Write-Step "The CA is trusted by the system, Docker and $($nssDirs.Count) browser store(s)"
Write-Step 'Quit Chrome and Firefox completely and start them again; they read their stores at startup'
