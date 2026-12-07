<#
.SYNOPSIS
    Entfernt Fluctus SMTP for Microsoft 365.

.PARAMETER RemoveData
    Löscht auch %ProgramData%\Fluctus\SmtpForM365 (Konfiguration, Warteschlange, Protokolle).

.DESCRIPTION
    Am Ende listet das Skript, was es nicht entfernt hat und was von Hand zu entfernen ist (Entra ID, Exchange Online,
    Zertifikat). Ohne -RemoveMicrosoft365 bleiben Anwendung, Rechte und Anmeldezertifikat bestehen.

.PARAMETER RemoveMicrosoft365
    Entfernt Anmeldezertifikat, Exchange-RBAC-Zuweisungen, Verwaltungsbereich und die Anwendung in Entra ID.
    Das Zertifikat wird an beiden möglichen Orten gesucht: LocalMachine\My (Installationsskript) und der Speicher
    CurrentUser\My des Dienstkontos NT SERVICE\FluSmtpForM365 (Assistent in der Verwaltung).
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
$ServiceAccount = "NT SERVICE\$ServiceName"
$FirewallRule = 'Fluctus SMTP for Microsoft 365 (SMTP)'

$config = $null
if (Test-Path $ConfigFile) { $config = Get-Content $ConfigFile -Raw | ConvertFrom-Json }
function Get-Cfg([string] $Section, [string] $Name) {
    # Properties[...] statt Properties.Name: Bei einem leeren Objekt bricht Properties.Name unter StrictMode ab.
    if (-not $config -or $null -eq $config.PSObject.Properties[$Section]) { return $null }
    $obj = $config.$Section
    if ($obj -and $null -ne $obj.PSObject.Properties[$Name]) { return $obj.$Name } else { return $null }
}
$appId = Get-Cfg 'graph' 'clientId'
$thumb = Get-Cfg 'graph' 'certificateThumbprint'
$senderGroup = Get-Cfg 'graph' 'senderGroup'
$sendingMailbox = Get-Cfg 'delivery' 'sendingMailbox'

# SID des virtuellen Dienstkontos. Windows bildet sie aus dem Dienstnamen (wie „sc.exe showsid“), so klappt es auch,
# wenn der Dienst schon gelöscht ist. Unter dieser SID liegen Profil und Zertifikatspeicher des Dienstkontos.
$sha1 = [Security.Cryptography.SHA1]::Create()
$sidHash = $sha1.ComputeHash([Text.Encoding]::Unicode.GetBytes($ServiceName.ToUpperInvariant()))
$ServiceSid = 'S-1-5-80-' + ((0, 4, 8, 12, 16 | ForEach-Object { [BitConverter]::ToUInt32($sidHash, $_) }) -join '-')

# Was am Ende noch von Hand zu entfernen ist.
$manual = New-Object System.Collections.Generic.List[string]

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
& netsh.exe advfirewall firewall delete rule name="$FirewallRule" | Out-Null
if ($LASTEXITCODE -eq 0) { Write-Host "✓ Firewall-Regel `„$FirewallRule`“ entfernt." }

$m365Removed = $false
if ($RemoveMicrosoft365 -and $appId) {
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
        Write-Host "✓ Verwaltungsbereich `„$scopeName`“ entfernt."
    }
    Disconnect-ExchangeOnline -Confirm:$false | Out-Null

    Import-Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications
    $connect = @{ Scopes = 'Application.ReadWrite.All'; NoWelcome = $true; ContextScope = 'Process' }
    if ($TenantId) { $connect.TenantId = $TenantId }
    Connect-MgGraph @connect
    $app = Get-MgApplication -Filter "appId eq '$appId'" -ErrorAction SilentlyContinue
    if ($app) { Remove-MgApplication -ApplicationId $app.Id; Write-Host '✓ Anwendung in Entra ID gelöscht.' }
    Disconnect-MgGraph | Out-Null

    $m365Removed = $true

    # Zertifikat aus dem Installationsskript: LocalMachine\My.
    if ($thumb -and (Test-Path "Cert:\LocalMachine\My\$thumb")) {
        Remove-Item "Cert:\LocalMachine\My\$thumb" -DeleteKey
        Write-Host "✓ Anmeldezertifikat $thumb aus LocalMachine\My gelöscht."
    }

    # Zertifikat aus dem Assistenten: CurrentUser\My des Dienstkontos. Zertifikat (Registry-Zweig HKEY_USERS\<SID>) und
    # Schlüssel (Profilordner) liegen im Profil des Dienstkontos. Das Profil gehört nur diesem Dienst und wird gelöscht.
    $svcProfile = Get-CimInstance -ClassName Win32_UserProfile -Filter "SID = '$ServiceSid'" -ErrorAction SilentlyContinue
    for ($i = 0; $svcProfile -and $svcProfile.Loaded -and $i -lt 15; $i++) {
        Start-Sleep -Seconds 2   # Nach dem Beenden des Dienstes gibt Windows das Profil mit etwas Verzögerung frei.
        $svcProfile = Get-CimInstance -ClassName Win32_UserProfile -Filter "SID = '$ServiceSid'" -ErrorAction SilentlyContinue
    }
    if ($svcProfile) {
        $profilePath = $svcProfile.LocalPath
        $profileRemoved = $false
        if (-not $svcProfile.Loaded -and $PSCmdlet.ShouldProcess($profilePath, 'Profil des Dienstkontos samt Zertifikatspeicher löschen')) {
            try {
                $svcProfile | Remove-CimInstance
                $profileRemoved = $true
                Write-Host "✓ Profil des Dienstkontos ($profilePath) mit Zertifikatspeicher und Schlüssel gelöscht."
            } catch {
                Write-Warning "Profil des Dienstkontos konnte nicht gelöscht werden: $($_.Exception.Message)"
            }
        }
        if (-not $profileRemoved) {
            # Wenigstens das Zertifikat entfernen, wenn der Registry-Zweig des Dienstkontos geladen ist.
            $certKey = "Registry::HKEY_USERS\$ServiceSid\Software\Microsoft\SystemCertificates\My\Certificates\$thumb"
            if ($thumb -and (Test-Path $certKey)) {
                Remove-Item $certKey -Recurse
                Write-Host "✓ Anmeldezertifikat $thumb aus dem Speicher des Dienstkontos gelöscht (der Schlüssel liegt noch im Profil)."
            }
            $manual.Add("Profil des Dienstkontos $ServiceAccount ($profilePath) nach einem Neustart löschen; es enthält den privaten Schlüssel des Anmeldezertifikats. " +
                        "Befehl: Get-CimInstance Win32_UserProfile -Filter ""SID = '$ServiceSid'"" | Remove-CimInstance")
        }
    }
}

if ($RemoveData -and (Test-Path $DataPath)) { Remove-Item $DataPath -Recurse -Force; Write-Host "✓ $DataPath gelöscht." }

if (Get-LocalGroup -Name 'Fluctus SMTP for Microsoft 365 Admins' -ErrorAction SilentlyContinue) {
    Remove-LocalGroup -Name 'Fluctus SMTP for Microsoft 365 Admins'
    Write-Host '✓ Lokale Gruppe entfernt.'
}

# ---------------------------------------------------------------- Was von Hand bleibt
if (-not $m365Removed) {
    $appText = if ($appId) { " (App-ID $appId)" } else { '' }
    $manual.Add("Entra ID > App-Registrierungen: `„Fluctus SMTP for Microsoft 365 ($env:COMPUTERNAME)`“$appText löschen.")
    $manual.Add("Exchange Online: Rollenzuweisungen `„Application Mail.Send`“ und `„Application Mail.ReadWrite`“ der Anwendung (Remove-ManagementRoleAssignment), " +
                "ihren Dienstprinzipal (Remove-ServicePrincipal) und den Verwaltungsbereich `„Fluctus SMTP for Microsoft 365 $env:COMPUTERNAME`“ (Remove-ManagementScope) entfernen.")
    $thumbText = if ($thumb) { " $thumb" } else { '' }
    $manual.Add("Anmeldezertifikat$thumbText löschen: in LocalMachine\My (Installationsskript) oder im Profil des Dienstkontos $ServiceAccount " +
                "(Assistent; Befehl: Get-CimInstance Win32_UserProfile -Filter ""SID = '$ServiceSid'"" | Remove-CimInstance). " +
                "Solange Anwendung und Zertifikat bestehen, kann sich damit weiter jemand als Relay anmelden.")
}
if ($sendingMailbox) {
    $manual.Add("Exchange Online: `„Senden als`“-Rechte des Versandpostfachs $sendingMailbox prüfen und entfernen, wenn sie nur für das Relay vergeben wurden " +
                "(Get-RecipientPermission -Trustee $sendingMailbox, dann Remove-RecipientPermission).")
}
if ($senderGroup) {
    $manual.Add("Exchange Online: Absendergruppe $senderGroup löschen, wenn sie nur für das Relay angelegt wurde.")
}
$manual.Add("Entra ID > Unternehmensanwendungen: `„Fluctus SMTP – Einrichtung`“ löschen, falls vorhanden (bleibt, wenn der Assistent sie nicht entfernt hat oder abgebrochen ist).")
if (-not $config) {
    $manual.Add('Keine config.json gefunden: App-ID, Zertifikat, Versandpostfach und Absendergruppe sind unbekannt. Bitte in Entra ID und Exchange Online nach „Fluctus SMTP“ suchen.')
}

Write-Host "`nVon Hand zu entfernen:" -ForegroundColor Yellow
foreach ($item in $manual) { Write-Host "  - $item" -ForegroundColor Yellow }
Write-Host 'Fertig.'
