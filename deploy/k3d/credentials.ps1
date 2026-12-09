#Requires -Version 7
# Prints URL, user and password of a platform UI. Passwords change on every recreate.
# Usage: pwsh deploy/k3d/credentials.ps1 argocd|grafana|harbor   (no name = all three)
param(
    [ValidateSet('argocd', 'grafana', 'harbor')]
    [string[]]$App = @('argocd', 'grafana', 'harbor')
)

. "$PSScriptRoot/common.ps1"

function Get-SecretValue([string]$Namespace, [string]$Name, [string]$Key) {
    $b64 = Invoke-Tool kubectl @('-n', $Namespace, 'get', 'secret', $Name, '-o', "jsonpath={.data.$($Key.Replace('.', '\.'))}")
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("$b64".Trim()))
}

$sources = @{
    argocd  = @{ Url = 'http://argocd.localhost:9080'
                 Password = { Get-SecretValue 'argocd' 'argocd-initial-admin-secret' 'password' } }
    grafana = @{ Url = 'https://grafana.localhost:9443'
                 Password = { Get-SecretValue 'observability' 'grafana-admin' 'admin-password' } }
    harbor  = @{ Url = 'https://harbor.localhost:9443'
                 Password = { "$(Invoke-Tool tofu @('output', '-raw', 'harbor_admin_password') -WorkDir 'deploy/tofu')".Trim() } }
}

foreach ($name in $App) {
    $source = $sources[$name]
    [pscustomobject]@{
        App      = $name
        Url      = $source.Url
        User     = 'admin'
        Password = & $source.Password
    }
}
