<#
.SYNOPSIS
    Prüft das MSI auf einem Wegwerf-System: Installation, Update, Deinstallation.

.DESCRIPTION
    Läuft in GitHub Actions auf windows-latest (Administrator). NICHT auf einem Produktivserver ausführen:
    Das Skript installiert und entfernt den Dienst FluSmtpForM365.

    -UpgradeMsi ist ein zweites Paket mit höherer Version aus demselben Stand. Damit wird geprüft, dass ein
    Update die eigenen Einstellungen in %ProgramData% behält.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Msi,
    [Parameter(Mandatory)] [string] $UpgradeMsi,
    [string] $LogDirectory = (Join-Path $PSScriptRoot '..\artifacts\installer-logs')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ServiceName = 'FluSmtpForM365'
$AdminGroup = 'Fluctus SMTP for Microsoft 365 Admins'
$FirewallRule = 'Fluctus SMTP for Microsoft 365 (SMTP)'
$InstallDir = Join-Path $env:ProgramFiles 'Fluctus\SmtpForM365'
$DataDir = Join-Path $env:ProgramData 'Fluctus\SmtpForM365'
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$failures = [System.Collections.Generic.List[string]]::new()

function Check([string] $Name, [scriptblock] $Test) {
    try {
        $ok = & $Test
        if ($ok) { Write-Host "  ✓ $Name" -ForegroundColor Green }
        else { Write-Host "  ✗ $Name" -ForegroundColor Red; $failures.Add($Name) }
    }
    catch { Write-Host "  ✗ $Name ($($_.Exception.Message))" -ForegroundColor Red; $failures.Add($Name) }
}

function Invoke-Msi([string] $Arguments, [string] $Log) {
    $p = Start-Process msiexec.exe -ArgumentList "$Arguments /qn /norestart /l*v `"$(Join-Path $LogDirectory $Log)`"" -Wait -PassThru
    if ($p.ExitCode -notin 0, 3010) { throw "msiexec $Arguments endete mit $($p.ExitCode). Siehe $Log." }
}

function Wait-Until([scriptblock] $Condition) {
    for ($i = 0; $i -lt 30; $i++) {
        if (& $Condition) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Wait-Service([string] $Status) {
    for ($i = 0; $i -lt 60; $i++) {
        $s = Get-Service $ServiceName -ErrorAction SilentlyContinue
        if ($s -and $s.Status -eq $Status) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Get-SmtpBanner {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $client.Connect('127.0.0.1', 25)
        $reader = [IO.StreamReader]::new($client.GetStream())
        return $reader.ReadLine()
    }
    finally { $client.Dispose() }
}

function Get-WebStatus([int] $Port, [switch] $UseDefaultCredentials) {
    # Die Verwaltung lauscht nur auf localhost; die Windows-Anmeldung (Negotiate) verlässt den Rechner nicht.
    $r = Invoke-WebRequest "http://localhost:$Port/api/status" -UseDefaultCredentials:$UseDefaultCredentials `
        -AllowUnencryptedAuthentication:$UseDefaultCredentials -SkipHttpErrorCheck -TimeoutSec 10
    return [int]$r.StatusCode
}

function Wait-Web([int] $Port) {
    for ($i = 0; $i -lt 60; $i++) {
        try { if ((Get-WebStatus $Port) -gt 0) { return $true } } catch { }
        Start-Sleep -Seconds 1
    }
    return $false
}

# ------------------------------------------------------------------ Installation
Write-Host "`n▸ Installation $Msi"
Invoke-Msi "/i `"$Msi`"" 'install.log'

Check 'Dienst läuft' { Wait-Service 'Running' }
$svc = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
Check "Dienstkonto NT SERVICE\$ServiceName" { $svc.StartName -eq "NT SERVICE\$ServiceName" }
Check 'Verzögerter Autostart' { (& sc.exe qc $ServiceName | Out-String) -match 'DELAYED' }
Check 'Dienst-SID unrestricted' { (& sc.exe qsidtype $ServiceName | Out-String) -match 'UNRESTRICTED' }
Check 'Neustart bei Absturz' { (& sc.exe qfailure $ServiceName | Out-String) -match 'RESTART' }
Check 'Programmdateien vorhanden' { Test-Path (Join-Path $InstallDir 'Flu.SmtpForM365.exe') }
Check 'Laufzeit enthalten (self-contained)' { Test-Path (Join-Path $InstallDir 'coreclr.dll') }
Check 'Einrichtungsskript unter Tools' { Test-Path (Join-Path $InstallDir 'Tools\Install-FluSmtpForM365.ps1') }
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Fluctus SMTP for Microsoft 365 – Verwaltung.lnk'
Check 'Startmenü-Eintrag öffnet die Verwaltung' {
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    (Test-Path $shortcut) -and $lnk.TargetPath -like '*\explorer.exe' -and $lnk.Arguments -eq 'http://localhost:9025/'
}

Check 'Datenverzeichnis nur für SYSTEM, Administratoren und Dienst' {
    $acl = Get-Acl $DataDir
    $sids = $acl.Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
    $service = ([Security.Principal.NTAccount]"NT SERVICE\$ServiceName").Translate([Security.Principal.SecurityIdentifier]).Value
    $acl.AreAccessRulesProtected -and (($sids -join ',') -eq ((@('S-1-5-18', 'S-1-5-32-544', $service) | Sort-Object) -join ','))
}
Check 'Dienst legt Warteschlange und Protokolle an' { Wait-Until { (Test-Path (Join-Path $DataDir 'queue')) -and (Test-Path (Join-Path $DataDir 'logs')) } }
Check 'Lokale Gruppe vorhanden' { [bool](Get-LocalGroup -Name $AdminGroup -ErrorAction SilentlyContinue) }
Check 'Firewall-Regel vorhanden' { [bool](Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue) }
Check 'Ereignisquelle vorhanden' { [Diagnostics.EventLog]::SourceExists($ServiceName) }

# Frische Installation: Die Freigabeliste ist leer, also weist der Dienst jede Verbindung mit 554 ab (auch 127.0.0.1).
Check 'SMTP antwortet auf Port 25 mit 554 (keine IP freigegeben)' { (Get-SmtpBanner) -match '^554 5\.7\.1 ' }
Check 'Verwaltung erreichbar' { Wait-Web 9025 }
Check 'Verwaltung ohne Anmeldung gesperrt (401)' { (Get-WebStatus 9025) -eq 401 }
Check 'Verwaltung mit Windows-Anmeldung als Administrator (200)' { (Get-WebStatus 9025 -UseDefaultCredentials) -eq 200 }

# ------------------------------------------------------------------ Update
Write-Host "`n▸ Update auf $UpgradeMsi (eigener Web-Port in appsettings.local.json, ADMINGROUPS)"
Set-Content -Path (Join-Path $DataDir 'appsettings.local.json') -Value '{ "Web": { "Port": 9026 } }' -Encoding UTF8
Invoke-Msi "/i `"$UpgradeMsi`" ADMINGROUPS=S-1-5-32-545" 'upgrade.log'

Check 'Dienst läuft nach Update' { Wait-Service 'Running' }
Check 'Nur eine Version installiert' {
    @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Fluctus SMTP for Microsoft 365' }).Count -eq 1
}
Check 'Eigener Web-Port bleibt erhalten (9026)' { Wait-Web 9026 }
Check 'ADMINGROUPS in appsettings.local.json eingetragen, übrige Werte bleiben' {
    $local = Get-Content (Join-Path $DataDir 'appsettings.local.json') -Raw | ConvertFrom-Json
    $local.Web.Port -eq 9026 -and @($local.Web.AdminGroups) -contains 'S-1-5-32-545'
}
Check 'Lokale Gruppe bleibt beim Update' { [bool](Get-LocalGroup -Name $AdminGroup -ErrorAction SilentlyContinue) }
Check 'Firewall-Regel bleibt beim Update' { [bool](Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue) }

# ------------------------------------------------------------------ Deinstallation
Write-Host "`n▸ Deinstallation"
Invoke-Msi "/x `"$UpgradeMsi`"" 'uninstall.log'

Check 'Dienst entfernt' { -not (Get-Service $ServiceName -ErrorAction SilentlyContinue) }
Check 'Programmordner entfernt' { -not (Test-Path (Join-Path $InstallDir 'Flu.SmtpForM365.exe')) }
Check 'Startmenü-Eintrag entfernt' { -not (Test-Path $shortcut) }
Check 'Lokale Gruppe entfernt' { -not (Get-LocalGroup -Name $AdminGroup -ErrorAction SilentlyContinue) }
Check 'Firewall-Regel entfernt' { -not (Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue) }
Check 'Daten und eigene Einstellungen bleiben erhalten' {
    (Test-Path (Join-Path $DataDir 'queue')) -and (Test-Path (Join-Path $DataDir 'appsettings.local.json'))
}

Write-Host ''
if ($failures.Count) { throw "$($failures.Count) Prüfungen fehlgeschlagen: $($failures -join '; ')" }
Write-Host 'Alle Prüfungen bestanden.' -ForegroundColor Green
