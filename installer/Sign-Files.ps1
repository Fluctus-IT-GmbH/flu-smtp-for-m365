<#
.SYNOPSIS
    Signiert Dateien mit dem Code-Signing-Zertifikat aus den GitHub-Secrets (nur für build.yml).

.DESCRIPTION
    Zertifikat (SIGNING_CERT_PFX_BASE64) und Kennwort (SIGNING_CERT_PASSWORD) kommen aus der Umgebung des
    aufrufenden Schritts. Die PFX-Datei liegt nur für die Dauer dieses Aufrufs auf der Platte.
#>
param(
    [Parameter(Mandatory)] [string[]] $Path,
    [string] $Description
)

$ErrorActionPreference = 'Stop'
if (-not $env:SIGNING_CERT_PFX_BASE64) { throw 'SIGNING_CERT_PFX_BASE64 fehlt.' }

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1
if (-not $signtool) { throw 'signtool.exe nicht gefunden.' }

$pfx = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGNING_CERT_PFX_BASE64))
    $arguments = @('sign', '/f', $pfx, '/p', $env:SIGNING_CERT_PASSWORD, '/fd', 'SHA256', '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256')
    if ($Description) { $arguments += @('/d', $Description) }
    & $signtool.FullName @arguments @Path
    if ($LASTEXITCODE) { throw 'Signieren fehlgeschlagen.' }
}
finally {
    Remove-Item $pfx -Force -ErrorAction SilentlyContinue
}
