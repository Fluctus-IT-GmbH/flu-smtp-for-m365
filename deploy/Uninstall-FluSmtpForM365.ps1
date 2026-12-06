<#
.SYNOPSIS
    Entfernt Fluctus SMTP for Microsoft 365.

.PARAMETER RemoveData
    Löscht auch %ProgramData%\Fluctus\SmtpForM365 (Konfiguration, Warteschlange, Protokolle).

.PARAMETER RemoveMicrosoft365
    Entfernt Anmeldezertifikat, Exchange-RBAC-Zuweisungen, Verwaltungsbereich und die Anwendung in Entra ID.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch] $RemoveData,
    [switch] $RemoveMicrosoft365,
    [string] $TenantId,
    [string] $InstallPath = (Join-Path $env:ProgramFiles 'Fluctus\SmtpForM365')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ServiceName = 'FluSmtpForM365'
$DataPath = Join-Path $env:ProgramData 'Fluctus\SmtpForM365'
$ConfigFile = Join-Path $DataPath 'config.json'

$config = $null
if (Test-Path $ConfigFile) { $config = Get-Content $ConfigFile -Raw | ConvertFrom-Json }

$pending = @(Get-ChildItem (Join-Path $DataPath 'queue') -Filter *.eml -ErrorAction SilentlyContinue).Count
if ($pending -gt 0) {
    Write-Warning "$pending Mails liegen noch in der Warteschlange und werden nicht mehr zugestellt."
    if (-not $PSCmdlet.ShouldContinue('Trotzdem entfernen?', 'Fluctus SMTP for Microsoft 365')) { return }
}

if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    & sc.exe delete $ServiceName | Out-Null
    Write-Host '✓ Dienst entfernt.'
}
if (Test-Path $InstallPath) { Remove-Item $InstallPath -Recurse -Force; Write-Host "✓ $InstallPath gelöscht." }

if ($RemoveMicrosoft365 -and $config -and $config.graph.clientId) {
    $appId = $config.graph.clientId
    Import-Module ExchangeOnlineManagement
    $exo = @{ ShowBanner = $false }; if ($TenantId) { $exo.Organization = $TenantId }
    Connect-ExchangeOnline @exo
    $sp = Get-ServicePrincipal -Identity $appId -ErrorAction SilentlyContinue
    if ($sp) {
        Get-ManagementRoleAssignment -RoleAssignee $sp.Identity -ErrorAction SilentlyContinue | Remove-ManagementRoleAssignment -Confirm:$false
        Remove-ServicePrincipal -Identity $sp.Identity -Confirm:$false
        Write-Host '✓ Exchange-RBAC-Zuweisungen und Dienstprinzipal entfernt.'
    }
    $scopeName = "Fluctus SMTP for Microsoft 365 $env:COMPUTERNAME"
    if (Get-ManagementScope -Identity $scopeName -ErrorAction SilentlyContinue) {
        Remove-ManagementScope -Identity $scopeName -Confirm:$false
        Write-Host "✓ Verwaltungsbereich „$scopeName“ entfernt."
    }
    Disconnect-ExchangeOnline -Confirm:$false | Out-Null

    Import-Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications
    $connect = @{ Scopes = 'Application.ReadWrite.All'; NoWelcome = $true; ContextScope = 'Process' }
    if ($TenantId) { $connect.TenantId = $TenantId }
    Connect-MgGraph @connect
    $app = Get-MgApplication -Filter "appId eq '$appId'" -ErrorAction SilentlyContinue
    if ($app) { Remove-MgApplication -ApplicationId $app.Id; Write-Host '✓ Anwendung in Entra ID gelöscht.' }
    Disconnect-MgGraph | Out-Null

    $thumb = $config.graph.certificateThumbprint
    if ($thumb -and (Test-Path "Cert:\LocalMachine\My\$thumb")) {
        Remove-Item "Cert:\LocalMachine\My\$thumb" -DeleteKey
        Write-Host '✓ Anmeldezertifikat gelöscht.'
    }
}

if ($RemoveData -and (Test-Path $DataPath)) { Remove-Item $DataPath -Recurse -Force; Write-Host "✓ $DataPath gelöscht." }

if (Get-LocalGroup -Name 'Fluctus SMTP for Microsoft 365 Admins' -ErrorAction SilentlyContinue) {
    Remove-LocalGroup -Name 'Fluctus SMTP for Microsoft 365 Admins'
    Write-Host '✓ Lokale Gruppe entfernt.'
}
Write-Host 'Fertig.'
