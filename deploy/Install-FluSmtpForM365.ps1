<#
.SYNOPSIS
    Installiert oder aktualisiert Fluctus SMTP for Microsoft 365 und richtet die Anbindung an Microsoft 365 ein.

.DESCRIPTION
    Das Skript
      1. kopiert die Programmdateien und richtet den Windows-Dienst "FluSmtpForM365" ein.
         Der Dienst läuft unter dem eigenen virtuellen Konto "NT SERVICE\FluSmtpForM365", nicht als LocalSystem.
      2. beschränkt das Datenverzeichnis (%ProgramData%\Fluctus\SmtpForM365) auf SYSTEM, Administratoren und den Dienst.
      3. erzeugt ein Zertifikat mit NICHT exportierbarem Schlüssel im Speicher LocalMachine\My.
         Nur der Dienst und Administratoren dürfen den Schlüssel lesen. Es gibt kein Client-Secret.
      4. registriert eine Anwendung in Entra ID OHNE tenant-weite API-Rechte.
      5. vergibt die Rechte über Exchange-RBAC für Anwendungen – nur für die Postfächer in der angegebenen Gruppe:
         "Application Mail.Send" und bei -AllowLargeMessages zusätzlich "Application Mail.ReadWrite".

    Für Schritt 4 und 5 meldet sich ein Administrator interaktiv an (Microsoft Graph PowerShell und
    Exchange Online PowerShell, beides Anwendungen von Microsoft). Es bleibt keine Fremd-App im Tenant zurück.

.PARAMETER SenderGroup
    E-Mail-Adresse einer E-Mail-aktivierten Sicherheitsgruppe. Nur über Postfächer in dieser Gruppe darf das Relay senden.

.PARAMETER AllMailboxes
    Keine Absendergruppe: Das Relay darf über jedes Postfach senden (Exchange-RBAC ohne Bereich).
    Bitte dann in der Verwaltung erlaubte Absender eintragen (z. B. @firma.de). Nicht zusammen mit -SenderGroup.

.PARAMETER AllowList
    IP-Adressen oder Netze (CIDR), die Mails einliefern dürfen, z. B. "192.168.10.25","192.168.20.0/24".

.PARAMETER AllowLargeMessages
    Mails über ca. 3 MB erlauben. Vergibt zusätzlich "Application Mail.ReadWrite" (im selben Bereich wie das Senden).

.PARAMETER SkipMicrosoft365
    Nur Programm und Dienst installieren oder aktualisieren, Entra ID und Exchange nicht anfassen.

.PARAMETER Microsoft365Only
    Programm nicht installieren, sondern eine vorhandene Installation (z. B. per MSI) verwenden und nur
    Datenverzeichnis, Zertifikat, Entra ID und Exchange einrichten. Für MSI-Installationen ohne Assistent.

.PARAMETER RenewCertificate
    Neues Anmeldezertifikat erzeugen, bei der Anwendung hinterlegen und das alte entfernen.

.PARAMETER RequireSignature
    Installation nur, wenn die Programmdateien gültig von der Fluctus IT GmbH signiert sind.

.EXAMPLE
    .\Install-FluSmtpForM365.ps1 -TenantId contoso.onmicrosoft.com -SenderGroup relay-absender@contoso.de -AllowList 192.168.10.0/24

.EXAMPLE
    .\Install-FluSmtpForM365.ps1 -SkipMicrosoft365     # Update auf neue Version

.EXAMPLE
    # Nach der Installation per MSI: nur Microsoft 365 einrichten
    & "$env:ProgramFiles\Fluctus\SmtpForM365\Tools\Install-FluSmtpForM365.ps1" -Microsoft365Only -TenantId contoso.onmicrosoft.com -SenderGroup relay-absender@contoso.de
#>
[CmdletBinding()]
param(
    [string]   $TenantId,
    [string]   $SenderGroup,
    [switch]   $AllMailboxes,
    [string[]] $AllowList,
    [int]      $Port = 25,
    [switch]   $AllowLargeMessages,
    [switch]   $SkipMicrosoft365,
    [switch]   $Microsoft365Only,
    [switch]   $RenewCertificate,
    [switch]   $RequireSignature,
    [string]   $SourcePath = (Join-Path $PSScriptRoot 'app'),
    [string]   $InstallPath = (Join-Path $env:ProgramFiles 'Fluctus\SmtpForM365'),
    [string]   $AppName = "Fluctus SMTP for Microsoft 365 ($env:COMPUTERNAME)",
    [int]      $CertificateYears = 2
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ServiceName    = 'FluSmtpForM365'
$ServiceAccount = "NT SERVICE\$ServiceName"
$AdminGroup     = 'Fluctus SMTP for Microsoft 365 Admins'
$DataPath       = Join-Path $env:ProgramData 'Fluctus\SmtpForM365'
$ConfigFile     = Join-Path $DataPath 'config.json'
$ExePath        = Join-Path $InstallPath 'Flu.SmtpForM365.exe'

function Write-Step([string] $Text) { Write-Host "`n▸ $Text" -ForegroundColor Cyan }
function Write-Ok([string] $Text)   { Write-Host "  ✓ $Text" -ForegroundColor Green }
function Write-Note([string] $Text) { Write-Host "  • $Text" }
function Write-Warn([string] $Text) { Write-Host "  ! $Text" -ForegroundColor Yellow }

# ---------------------------------------------------------------- Voraussetzungen
Write-Step 'Voraussetzungen prüfen'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Bitte die PowerShell als Administrator starten.'
}
if ($Microsoft365Only) {
    if ($SkipMicrosoft365) { throw '-Microsoft365Only und -SkipMicrosoft365 schließen sich aus.' }
    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) -or -not (Test-Path $ExePath)) {
        throw "Keine Installation gefunden (Dienst $ServiceName, $ExePath). Bitte zuerst das MSI installieren."
    }
    Write-Ok 'Administratorrechte vorhanden, vorhandene Installation gefunden.'
} else {
    if (-not (Test-Path (Join-Path $SourcePath 'Flu.SmtpForM365.dll'))) {
        throw "Programmdateien nicht gefunden: $SourcePath"
    }
    $runtimes = & dotnet --list-runtimes 2>$null
    if (-not ($runtimes -match '^Microsoft\.AspNetCore\.App 10\.')) {
        throw 'Die ASP.NET Core Runtime 10 fehlt. Bitte installieren: https://dotnet.microsoft.com/download/dotnet/10.0 (Hosting Bundle oder ASP.NET Core Runtime x64). Über Microsoft Update wird sie danach automatisch aktuell gehalten.'
    }
    Write-Ok 'Administratorrechte und ASP.NET Core Runtime 10 vorhanden.'
}

if ($RequireSignature -and -not $Microsoft365Only) {
    $sig = Get-AuthenticodeSignature (Join-Path $SourcePath 'Flu.SmtpForM365.dll')
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Fluctus IT GmbH') {
        throw "Signaturprüfung fehlgeschlagen ($($sig.Status)). Installation abgebrochen."
    }
    Write-Ok "Signatur gültig: $($sig.SignerCertificate.Subject)"
}

if ($AllMailboxes -and $SenderGroup) {
    throw '-AllMailboxes und -SenderGroup schließen sich aus.'
}
if (-not $SkipMicrosoft365 -and -not $RenewCertificate -and -not (Test-Path $ConfigFile) -and -not $SenderGroup -and -not $AllMailboxes) {
    throw 'Für die Ersteinrichtung bitte -SenderGroup (E-Mail-aktivierte Sicherheitsgruppe mit den Absenderpostfächern) oder -AllMailboxes angeben.'
}

# ---------------------------------------------------------------- Programmdateien und Dienst
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') {
    Stop-Service -Name $ServiceName -Force
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    Write-Note 'Dienst angehalten.'
}
if (-not $Microsoft365Only) {
Write-Step 'Programm installieren'
New-Item -ItemType Directory -Force -Path $InstallPath | Out-Null
# appsettings.json beim Update behalten, falls dort der Web-Port angepasst wurde
$keep = Join-Path $InstallPath 'appsettings.json'
$keepContent = if (Test-Path $keep) { Get-Content $keep -Raw } else { $null }
Get-ChildItem $InstallPath -Exclude 'appsettings.json' | Remove-Item -Recurse -Force
Copy-Item (Join-Path $SourcePath '*') $InstallPath -Recurse -Force
if ($keepContent) { Set-Content -Path $keep -Value $keepContent -Encoding UTF8 }
Write-Ok "Dateien nach $InstallPath kopiert."

if (-not $svc) {
    New-Service -Name $ServiceName -BinaryPathName "`"$ExePath`"" -DisplayName 'Fluctus SMTP for Microsoft 365' `
        -Description 'Nimmt E-Mails per SMTP an und stellt sie über Microsoft Graph zu.' -StartupType Automatic | Out-Null
    Write-Ok 'Dienst angelegt.'
}
& sc.exe config $ServiceName obj= $ServiceAccount binPath= "`"$ExePath`"" start= delayed-auto | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null
& sc.exe sidtype $ServiceName unrestricted | Out-Null
Write-Ok "Dienst läuft unter $ServiceAccount, Neustart bei Absturz aktiv."
}

if (-not [Diagnostics.EventLog]::SourceExists($ServiceName)) {
    [Diagnostics.EventLog]::CreateEventSource($ServiceName, 'Application')
    Write-Ok 'Ereignisquelle für die Windows-Ereignisanzeige angelegt.'
}

# ---------------------------------------------------------------- Verwaltungsgruppe
if (-not (Get-LocalGroup -Name $AdminGroup -ErrorAction SilentlyContinue)) {
    New-LocalGroup -Name $AdminGroup -Description 'Darf die Verwaltung von Fluctus SMTP for Microsoft 365 öffnen (http://localhost:9025).' | Out-Null
    Write-Ok "Lokale Gruppe „$AdminGroup“ angelegt."
}
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
if (-not (Get-LocalGroupMember -Group $AdminGroup -ErrorAction SilentlyContinue | Where-Object Name -eq $me)) {
    Add-LocalGroupMember -Group $AdminGroup -Member $me
    Write-Ok "$me zur Gruppe hinzugefügt (wirksam nach Ab- und Anmelden)."
}

# ---------------------------------------------------------------- Datenverzeichnis absichern
Write-Step 'Datenverzeichnis absichern'
New-Item -ItemType Directory -Force -Path $DataPath | Out-Null
& icacls.exe $DataPath /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "${ServiceAccount}:(OI)(CI)M" /T /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Rechte für $DataPath konnten nicht gesetzt werden." }
Write-Ok "Zugriff auf $DataPath nur für SYSTEM, Administratoren und den Dienst."

# ---------------------------------------------------------------- Konfiguration laden
$config = $null
if (Test-Path $ConfigFile) { $config = Get-Content $ConfigFile -Raw | ConvertFrom-Json }
if (-not $config) { $config = [pscustomobject]@{} }
foreach ($section in 'smtp', 'graph', 'delivery', 'notifications') {
    if (-not ($config.PSObject.Properties.Name -contains $section)) {
        $config | Add-Member -NotePropertyName $section -NotePropertyValue ([pscustomobject]@{})
    }
}
function Set-Cfg($obj, [string] $name, $value) {
    if ($obj.PSObject.Properties.Name -contains $name) { $obj.$name = $value }
    else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}
function Get-Cfg($obj, [string] $name) {
    if ($obj.PSObject.Properties.Name -contains $name) { return $obj.$name } else { return $null }
}

if ($PSBoundParameters.ContainsKey('Port')) { Set-Cfg $config.smtp 'port' $Port }
if ($AllowList) { Set-Cfg $config.smtp 'allowList' @($AllowList) }
if ($AllowLargeMessages) { Set-Cfg $config.delivery 'largeMessagesEnabled' $true }

# ---------------------------------------------------------------- Zertifikat
function Grant-KeyAccess([Security.Cryptography.X509Certificates.X509Certificate2] $Cert) {
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Cert)
    $keyName = $rsa.Key.UniqueName
    $keyFile = Get-ChildItem -Path (Join-Path $env:ProgramData 'Microsoft\Crypto\Keys'), (Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys') -Filter $keyName -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $keyFile) { throw "Schlüsseldatei $keyName nicht gefunden." }
    & icacls.exe $keyFile.FullName /grant "${ServiceAccount}:R" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Leserecht auf den privaten Schlüssel konnte nicht vergeben werden.' }
}

$thumb = Get-Cfg $config.graph 'certificateThumbprint'
$cert = $null
if ($thumb) { $cert = Get-Item "Cert:\LocalMachine\My\$thumb" -ErrorAction SilentlyContinue }
$oldCert = $null
if (-not $SkipMicrosoft365 -or $RenewCertificate) {
    Write-Step 'Anmeldezertifikat'
    if (-not $cert -or $RenewCertificate) {
        $oldCert = $cert
        $cert = New-SelfSignedCertificate -Subject "CN=Fluctus SMTP for Microsoft 365 $env:COMPUTERNAME" `
            -CertStoreLocation 'Cert:\LocalMachine\My' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
            -KeyExportPolicy NonExportable -KeyUsage DigitalSignature `
            -Provider 'Microsoft Software Key Storage Provider' -NotAfter (Get-Date).AddYears($CertificateYears) `
            -FriendlyName 'Fluctus SMTP for Microsoft 365 – Anmeldezertifikat'
        Write-Ok "Neues Zertifikat $($cert.Thumbprint), gültig bis $($cert.NotAfter.ToString('dd.MM.yyyy')), Schlüssel nicht exportierbar."
    } else {
        Write-Ok "Vorhandenes Zertifikat $($cert.Thumbprint) wird weiter genutzt (gültig bis $($cert.NotAfter.ToString('dd.MM.yyyy')))."
    }
    Grant-KeyAccess $cert
    Write-Ok "Nur Administratoren und $ServiceAccount können den Schlüssel verwenden."
}

# ---------------------------------------------------------------- Entra ID
if (-not $SkipMicrosoft365) {
    Write-Step 'Anwendung in Entra ID'
    foreach ($m in 'Microsoft.Graph.Authentication', 'Microsoft.Graph.Applications', 'ExchangeOnlineManagement') {
        if (-not (Get-Module -ListAvailable -Name $m)) {
            throw "PowerShell-Modul $m fehlt. Installation: Install-Module $m -Scope AllUsers"
        }
    }
    Import-Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications

    $connect = @{ Scopes = 'Application.ReadWrite.All'; NoWelcome = $true; ContextScope = 'Process' }
    if ($TenantId) { $connect.TenantId = $TenantId }
    Connect-MgGraph @connect
    $ctx = Get-MgContext
    Write-Ok "Angemeldet als $($ctx.Account) im Mandanten $($ctx.TenantId)."

    $clientId = Get-Cfg $config.graph 'clientId'
    $app = $null
    if ($clientId) { $app = Get-MgApplication -Filter "appId eq '$clientId'" -ErrorAction SilentlyContinue }
    if (-not $app) { $app = Get-MgApplication -Filter "displayName eq '$AppName'" -ErrorAction SilentlyContinue | Select-Object -First 1 }

    $keyCred = @{
        Type        = 'AsymmetricX509Cert'
        Usage       = 'Verify'
        Key         = $cert.RawData
        DisplayName = "CN=Fluctus SMTP for Microsoft 365 $env:COMPUTERNAME"
        EndDateTime = $cert.NotAfter.ToUniversalTime()
    }
    if (-not $app) {
        $app = New-MgApplication -DisplayName $AppName -SignInAudience 'AzureADMyOrg' -KeyCredentials @($keyCred) `
            -Notes 'Fluctus SMTP for Microsoft 365. Rechte ausschließlich über Exchange-RBAC für Anwendungen (keine API-Berechtigungen in Entra ID).'
        Write-Ok "Anwendung „$AppName“ angelegt ($($app.AppId))."
    } else {
        $existing = @($app.KeyCredentials | Where-Object { $_.CustomKeyIdentifier -and ([Convert]::ToBase64String($_.CustomKeyIdentifier) -eq [Convert]::ToBase64String($cert.GetCertHash())) })
        if ($existing.Count -eq 0) {
            Update-MgApplication -ApplicationId $app.Id -KeyCredentials @($keyCred)
            Write-Ok 'Zertifikat bei der Anwendung hinterlegt (alte Zertifikate entfernt).'
        } else {
            Write-Ok "Anwendung „$($app.DisplayName)“ ist eingerichtet ($($app.AppId))."
        }
    }

    if ($app.RequiredResourceAccess.Count -gt 0) {
        Write-Warn 'Die Anwendung hat API-Berechtigungen in Entra ID. Für das Relay werden keine benötigt – bitte entfernen, sonst gelten sie tenant-weit.'
    }

    $sp = Get-MgServicePrincipal -Filter "appId eq '$($app.AppId)'" -ErrorAction SilentlyContinue
    if (-not $sp) {
        $sp = New-MgServicePrincipal -AppId $app.AppId
        Write-Ok 'Unternehmensanwendung (Dienstprinzipal) angelegt.'
    }

    Set-Cfg $config.graph 'tenantId' $ctx.TenantId
    Set-Cfg $config.graph 'clientId' $app.AppId
    Set-Cfg $config.graph 'certificateThumbprint' $cert.Thumbprint

    # ------------------------------------------------------------ Exchange-RBAC
    if (-not $AllMailboxes -and -not $SenderGroup -and (Get-Cfg $config.graph 'allMailboxes')) { $AllMailboxes = [switch]$true }
    if ($AllMailboxes) { Write-Step 'Rechte über Exchange-RBAC (alle Postfächer, ohne Bereich)' }
    else { Write-Step 'Rechte über Exchange-RBAC (nur Postfächer der Gruppe)' }
    Import-Module ExchangeOnlineManagement
    $exo = @{ ShowBanner = $false }
    if ($TenantId) { $exo.Organization = $TenantId }
    Connect-ExchangeOnline @exo

    $exoSp = Get-ServicePrincipal -Identity $sp.Id -ErrorAction SilentlyContinue
    if (-not $exoSp) {
        $exoSp = New-ServicePrincipal -AppId $app.AppId -ObjectId $sp.Id -DisplayName $AppName
        Write-Ok 'Dienstprinzipal in Exchange Online angelegt.'
    }

    $scopeName = $null
    if (-not $AllMailboxes) {
        if (-not $SenderGroup) { $SenderGroup = Get-Cfg $config.graph 'senderGroup' }
        if (-not $SenderGroup) { throw 'Bitte -SenderGroup oder -AllMailboxes angeben.' }
        $group = Get-DistributionGroup -Identity $SenderGroup -ErrorAction Stop
        if ($group.RecipientTypeDetails -ne 'MailUniversalSecurityGroup') {
            Write-Warn "„$SenderGroup“ ist keine E-Mail-aktivierte Sicherheitsgruppe ($($group.RecipientTypeDetails)). Empfohlen ist eine Sicherheitsgruppe."
        }
        Write-Ok "Gruppe: $($group.DisplayName) ($($group.PrimarySmtpAddress))"

        $scopeName = "Fluctus SMTP for Microsoft 365 $env:COMPUTERNAME"
        $filter = "MemberOfGroup -eq '$($group.DistinguishedName)'"
        $scope = Get-ManagementScope -Identity $scopeName -ErrorAction SilentlyContinue
        if (-not $scope) {
            $scope = New-ManagementScope -Name $scopeName -RecipientRestrictionFilter $filter
            Write-Ok "Verwaltungsbereich „$scopeName“ angelegt."
        } elseif ($scope.RecipientFilter -ne $filter) {
            Set-ManagementScope -Identity $scopeName -RecipientRestrictionFilter $filter
            Write-Ok 'Verwaltungsbereich auf die Gruppe aktualisiert.'
        }
    } else {
        Write-Warn 'Das Relay darf über jedes Postfach senden. Bitte in der Verwaltung erlaubte Absender eintragen (z. B. @firma.de).'
    }

    $ourRoles = @('Application Mail.Send', 'Application Mail.ReadWrite')
    $roles = @('Application Mail.Send')
    $largeEnabled = [bool](Get-Cfg $config.delivery 'largeMessagesEnabled')
    if ($AllowLargeMessages -or $largeEnabled) {
        $roles += 'Application Mail.ReadWrite'
        if ($AllMailboxes) { Write-Warn 'Große Mails: Das Relay darf damit alle Postfächer lesen und ändern (Mail.ReadWrite).' }
    }
    $assigned = @(Get-ManagementRoleAssignment -RoleAssignee $exoSp.Identity -ErrorAction SilentlyContinue)
    $sameScope = { param($a) if ($scopeName) { $a.CustomResourceScope -eq $scopeName } else { -not $a.CustomResourceScope } }
    foreach ($role in $roles) {
        if (-not ($assigned | Where-Object { $_.Role -eq $role -and (& $sameScope $_) })) {
            $assign = @{ App = $exoSp.Identity; Role = $role }
            if ($scopeName) { $assign.CustomResourceScope = $scopeName }
            New-ManagementRoleAssignment @assign | Out-Null
            Write-Ok "Rolle „$role“ vergeben."
        } else {
            Write-Ok "Rolle „$role“ ist bereits vergeben."
        }
    }
    # Beim Wechsel zwischen Gruppe und allen Postfächern die Rechte mit dem alten Bereich entfernen.
    foreach ($old in $assigned | Where-Object { $_.Role -in $ourRoles -and -not (& $sameScope $_) }) {
        Remove-ManagementRoleAssignment -Identity $old.Name -Confirm:$false
        $oldScope = if ($old.CustomResourceScope) { $old.CustomResourceScope } else { 'alle Postfächer' }
        Write-Ok "Alte Rolle „$($old.Role)“ ($oldScope) entfernt."
    }
    foreach ($extra in $assigned | Where-Object { $_.Role -notin $ourRoles }) {
        Write-Warn "Zusätzliche Rolle gefunden: $($extra.Role) ($($extra.CustomResourceScope)). Bitte prüfen, ob sie nötig ist."
    }

    if ($AllMailboxes) { Set-Cfg $config.graph 'senderGroup' '' } else { Set-Cfg $config.graph 'senderGroup' $SenderGroup }
    Set-Cfg $config.graph 'allMailboxes' ([bool]$AllMailboxes)
    Write-Note 'Hinweis: Neue RBAC-Rechte können bis zu 2 Stunden brauchen, bis Exchange sie überall anwendet.'

    Disconnect-ExchangeOnline -Confirm:$false | Out-Null
    Disconnect-MgGraph | Out-Null
}
elseif ($RenewCertificate) {
    throw '-RenewCertificate braucht die Anmeldung an Entra ID. Bitte ohne -SkipMicrosoft365 ausführen.'
}

# ---------------------------------------------------------------- Konfiguration schreiben, starten
Write-Step 'Konfiguration speichern und Dienst starten'
$config | ConvertTo-Json -Depth 6 | Set-Content -Path $ConfigFile -Encoding UTF8
Write-Ok "Konfiguration: $ConfigFile"

Start-Service -Name $ServiceName
(Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
Write-Ok 'Dienst läuft.'

if ($oldCert -and $oldCert.Thumbprint -ne $cert.Thumbprint) {
    Remove-Item "Cert:\LocalMachine\My\$($oldCert.Thumbprint)" -DeleteKey
    Write-Ok "Altes Zertifikat $($oldCert.Thumbprint) gelöscht."
}

Write-Host "`nFertig. Verwaltung: http://localhost:9025 (nur auf diesem Server, Windows-Anmeldung)." -ForegroundColor Green
if (-not (Get-Cfg $config.graph 'clientId')) {
    Write-Note 'Microsoft 365 ist noch nicht verbunden: In der Verwaltung den Reiter „Microsoft 365“ öffnen und den Assistenten starten.'
}
if (-not (Get-Cfg $config.smtp 'allowList')) {
    Write-Warn 'Noch keine IP-Freigaben eingetragen – das Relay nimmt erst Mails an, wenn Freigaben gesetzt sind.'
}
