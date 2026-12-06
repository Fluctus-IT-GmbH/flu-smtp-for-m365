<#
.SYNOPSIS
    Testet, baut und paketiert Fluctus SMTP for Microsoft 365.

.DESCRIPTION
    Ergebnis: artifacts\FluSmtpForM365-<Version>.zip mit
      app\                         Programmdateien (framework-abhängig, win-x64)
      Install-FluSmtpForM365.ps1
      Uninstall-FluSmtpForM365.ps1
      LIESMICH.md
      SHA256SUMS.txt

    Mit -SigningThumbprint werden alle eigenen Dateien und Skripte per Authenticode signiert
    (Code-Signing-Zertifikat der Fluctus IT GmbH im Speicher CurrentUser\My).

    Mit -SetupClientId wird die Client-ID der Fluctus-Einrichtungs-App in appsettings.json eingetragen.
    Damit ist der Einrichtungsassistent in der Verwaltung aktiv.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $SigningThumbprint,
    [string] $SetupClientId,
    [string] $TimestampServer = 'http://timestamp.digicert.com',
    [switch] $SkipTests
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'artifacts'
$stage = Join-Path $out 'stage'

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'FluSmtpForM365.slnx') -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Tests fehlgeschlagen.' }
}

Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish (Join-Path $root 'src\Flu.SmtpForM365') -c $Configuration -o (Join-Path $stage 'app') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Veröffentlichen fehlgeschlagen.' }
Remove-Item (Join-Path $stage 'app\appsettings.Development.json') -ErrorAction SilentlyContinue
Get-ChildItem (Join-Path $stage 'app') -Filter *.pdb | Remove-Item

if ($SetupClientId) {
    if (-not [guid]::TryParse($SetupClientId, [ref][guid]::Empty)) { throw '-SetupClientId muss eine GUID sein.' }
    $settingsFile = Join-Path $stage 'app\appsettings.json'
    $text = Get-Content $settingsFile -Raw
    $text = $text -replace '"ClientId":\s*"[^"]*"', ('"ClientId": "' + $SetupClientId + '"')
    Set-Content -Path $settingsFile -Value $text -Encoding UTF8 -NoNewline
    Write-Host "✓ Einrichtungsassistent aktiv (Client-ID $SetupClientId)."
}

Copy-Item (Join-Path $root 'deploy\*.ps1') $stage
Copy-Item (Join-Path $root 'README.md') (Join-Path $stage 'LIESMICH.md')

if ($SigningThumbprint) {
    $cert = Get-Item "Cert:\CurrentUser\My\$SigningThumbprint"
    $files = @(Get-ChildItem $stage -Recurse -Include 'Flu.SmtpForM365.dll', 'Flu.SmtpForM365.exe', '*.ps1')
    foreach ($f in $files) {
        $r = Set-AuthenticodeSignature -FilePath $f.FullName -Certificate $cert -TimestampServer $TimestampServer -HashAlgorithm SHA256
        if ($r.Status -ne 'Valid') { throw "Signieren fehlgeschlagen: $($f.Name) ($($r.Status))" }
    }
    Write-Host "✓ $($files.Count) Dateien signiert."
}

$version = (Get-Item (Join-Path $stage 'app\Flu.SmtpForM365.dll')).VersionInfo.ProductVersion.Split('+')[0]
Get-ChildItem $stage -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object {
    $h = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $($_.FullName.Substring($stage.Length + 1))"
} | Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Encoding UTF8

$zip = Join-Path $out "FluSmtpForM365-$version.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host "✓ Paket: $zip"
Write-Host "  SHA256: $((Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant())"
