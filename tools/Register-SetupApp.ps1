<#
.SYNOPSIS
    Legt die zentrale Einrichtungs-App an (einmalig beim Herausgeber, z. B. bei der Fluctus IT GmbH).

.DESCRIPTION
    Die Einrichtungs-App ist eine mandantenfähige Anwendung ohne Geheimnis und nur mit delegierten Rechten.
    Sie wird EINMAL im Mandanten des Herausgebers registriert und funktioniert danach in jedem Mandanten:
    Der Administrator eines Kunden meldet sich im Assistenten an, stimmt einmal zu, und das Tool richtet alles ein.
    Am Ende entfernt der Assistent die App wieder aus dem Kundenmandanten.

    Das Skript
      1. meldet sich mit Microsoft Graph PowerShell an (Anwendungsadministrator oder Globaler Administrator),
      2. legt die App an oder bringt eine vorhandene auf den Sollstand (mehrfach ausführbar),
      3. lädt das Logo hoch,
      4. gibt die Client-ID aus und trägt sie auf Wunsch als GitHub-Variable SETUP_CLIENT_ID ein.
         Ab dem nächsten Release ist der Assistent dann in jedem MSI aktiv.

    Benötigt nur das Modul Microsoft.Graph.Authentication.

.EXAMPLE
    .\Register-SetupApp.ps1 -GitHubRepository SvenBalje/flu-smtp-for-m365
#>
[CmdletBinding()]
param(
    [string] $DisplayName = 'Fluctus SMTP for Microsoft 365 – Einrichtung',
    [string] $TenantId,
    [string] $GitHubRepository,
    [string] $MarketingUrl = 'https://github.com/SvenBalje/flu-smtp-for-m365',
    [string] $LogoPath = (Join-Path $PSScriptRoot 'SetupAppLogo.png')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$GraphAppId = '00000003-0000-0000-c000-000000000000'
$ExchangeAppId = '00000002-0000-0ff1-ce00-000000000000'
$RedirectUris = @('http://localhost/setup/callback', 'http://127.0.0.1/setup/callback')

if (-not (Get-Module -ListAvailable Microsoft.Graph.Authentication)) {
    throw 'Bitte zuerst installieren: Install-Module Microsoft.Graph.Authentication -Scope CurrentUser'
}
Import-Module Microsoft.Graph.Authentication

Write-Host '▸ Anmeldung bei Microsoft (Anwendungsadministrator oder Globaler Administrator) …' -ForegroundColor Cyan
$connect = @{ Scopes = 'Application.ReadWrite.All'; NoWelcome = $true }
if ($TenantId) { $connect.TenantId = $TenantId }
Connect-MgGraph @connect
$ctx = Get-MgContext
Write-Host "  ✓ Angemeldet als $($ctx.Account) im Mandanten $($ctx.TenantId)" -ForegroundColor Green

function Get-ScopeId([string] $ResourceAppId, [string] $Scope) {
    $sp = Invoke-MgGraphRequest -Method GET -Uri "https://graph.microsoft.com/v1.0/servicePrincipals(appId='$ResourceAppId')?`$select=displayName,oauth2PermissionScopes"
    $s = $sp.oauth2PermissionScopes | Where-Object { $_.value -eq $Scope }
    if (-not $s) { throw "Berechtigung $Scope bei $($sp.displayName) nicht gefunden." }
    return $s.id
}

$body = @{
    displayName            = $DisplayName
    signInAudience         = 'AzureADMultipleOrgs'
    isFallbackPublicClient = $false
    publicClient           = @{ redirectUris = $RedirectUris }
    info                   = @{ marketingUrl = $MarketingUrl }
    notes                  = 'Einrichtungs-App für Fluctus SMTP for Microsoft 365. Öffentlicher Client ohne Geheimnis, nur delegierte Rechte. Wird im Kundenmandanten nach der Einrichtung wieder entfernt.'
    requiredResourceAccess = @(
        @{
            resourceAppId  = $GraphAppId
            resourceAccess = @(
                @{ id = (Get-ScopeId $GraphAppId 'User.Read'); type = 'Scope' }
                @{ id = (Get-ScopeId $GraphAppId 'Application.ReadWrite.All'); type = 'Scope' }
            )
        }
        @{
            resourceAppId  = $ExchangeAppId
            resourceAccess = @(
                @{ id = (Get-ScopeId $ExchangeAppId 'Exchange.Manage'); type = 'Scope' }
            )
        }
    )
}

$filter = [uri]::EscapeDataString("displayName eq '$($DisplayName.Replace("'", "''"))'")
$existing = @((Invoke-MgGraphRequest -Method GET -Uri "https://graph.microsoft.com/v1.0/applications?`$filter=$filter&`$select=id,appId").value)
if ($existing.Count -gt 1) { throw "Es gibt mehrere Apps namens '$DisplayName'. Bitte bereinigen." }

if ($existing.Count -eq 1) {
    $app = $existing[0]
    Invoke-MgGraphRequest -Method PATCH -Uri "https://graph.microsoft.com/v1.0/applications/$($app.id)" -Body ($body | ConvertTo-Json -Depth 6) -ContentType 'application/json' | Out-Null
    Write-Host "  ✓ Vorhandene App auf den Sollstand gebracht." -ForegroundColor Green
} else {
    $app = Invoke-MgGraphRequest -Method POST -Uri 'https://graph.microsoft.com/v1.0/applications' -Body ($body | ConvertTo-Json -Depth 6) -ContentType 'application/json'
    Write-Host "  ✓ App angelegt." -ForegroundColor Green
}

$creds = Invoke-MgGraphRequest -Method GET -Uri "https://graph.microsoft.com/v1.0/applications/$($app.id)?`$select=passwordCredentials,keyCredentials"
if ($creds.passwordCredentials.Count -or $creds.keyCredentials.Count) {
    Write-Warning 'Die App hat Geheimnisse oder Zertifikate. Die Einrichtungs-App braucht keine, bitte entfernen.'
}

if (Test-Path $LogoPath) {
    Invoke-MgGraphRequest -Method PUT -Uri "https://graph.microsoft.com/v1.0/applications/$($app.id)/logo" `
        -Body ([IO.File]::ReadAllBytes($LogoPath)) -ContentType 'image/png' | Out-Null
    Write-Host '  ✓ Logo hochgeladen.' -ForegroundColor Green
}

Write-Host ''
Write-Host "Client-ID der Einrichtungs-App: $($app.appId)" -ForegroundColor Cyan

if ($GitHubRepository) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub CLI (gh) nicht gefunden.' }
    & gh variable set SETUP_CLIENT_ID --repo $GitHubRepository --body $app.appId
    if ($LASTEXITCODE) { throw 'GitHub-Variable konnte nicht gesetzt werden.' }
    Write-Host "  ✓ GitHub-Variable SETUP_CLIENT_ID in $GitHubRepository gesetzt. Ab dem nächsten Release ist der Assistent aktiv." -ForegroundColor Green
}

Write-Host ''
Write-Host 'Empfohlen: Herausgeberüberprüfung in Entra ID (Branding & Eigenschaften), dann zeigt die Zustimmungsseite'
Write-Host 'Ihren Firmennamen als verifizierten Herausgeber.'
