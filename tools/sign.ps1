<#
.SYNOPSIS
    Signs TAKT executables and libraries in a staged package using a CurrentUser\My certificate.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$Thumbprint = $env:TAKT_SIGN_THUMBPRINT,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$Thumbprint = ($Thumbprint -replace '\s', '')
if ($Thumbprint -notmatch '^[0-9A-Fa-f]{40}$') {
    throw 'Set TAKT_SIGN_THUMBPRINT to the code-signing certificate thumbprint in CurrentUser\My.'
}
$signtool = $env:TAKT_SIGNTOOL
if (-not $signtool) {
    $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
}
if (-not $signtool) {
    $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem -Path "$sdk\*\x64\signtool.exe" -File -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $signtool) {
    throw 'Install Windows SDK signing tools or set TAKT_SIGNTOOL to signtool.exe.'
}

$targets = @(Get-ChildItem -LiteralPath $Path -Recurse -File |
    Where-Object { $_.BaseName -match '^TAKT(\.|$)' -and $_.Extension -in '.exe', '.dll' } |
    Sort-Object FullName)
if ($targets.Count -eq 0) { throw "No TAKT binaries found in $Path" }

& $signtool sign /s My /sha1 $Thumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 @($targets.FullName)
if ($LASTEXITCODE -ne 0) { throw "Signing failed ($LASTEXITCODE)." }
& $signtool verify /pa /all /tw @($targets.FullName)
if ($LASTEXITCODE -ne 0) { throw "Signature or timestamp verification failed ($LASTEXITCODE)." }
foreach ($file in $targets) {
    $signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $Thumbprint -or
        $null -eq $signature.TimeStamperCertificate) {
        throw "Expected a valid, timestamped signature by the selected certificate on $($file.FullName)."
    }
}
Write-Host "Verified timestamped signatures on $($targets.Count) TAKT files."
