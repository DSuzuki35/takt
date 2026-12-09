<#
.SYNOPSIS
    Builds and verifies a framework-dependent TAKT release ZIP and SHA-256 checksum.
.DESCRIPTION
    Signs the staged binaries before packaging. Use -UnsignedVerification with an explicit
    output directory for a local rehearsal. Existing release assets are never replaced.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$SimHubDirectory,
    [string]$DotNet = 'dotnet',
    [switch]$UnsignedVerification
)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
    if ($UnsignedVerification) { throw 'Specify an isolated -OutputDirectory for unsigned verification.' }
    $OutputDirectory = Join-Path $source 'publish'
}
if (-not $UnsignedVerification -and -not $env:TAKT_SIGN_THUMBPRINT) {
    throw 'Set TAKT_SIGN_THUMBPRINT before building a signed release.'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$version = ([xml](Get-Content -LiteralPath "$source/Directory.Build.props" -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$zip = "TAKT-$version.zip"
foreach ($asset in @($zip, "$zip.sha256")) {
    if (Test-Path -LiteralPath (Join-Path $destination $asset)) { throw "Release asset already exists: $asset" }
}

$buildOptions = @('-c', 'Release', '-p:SkipSimHubDeploy=true')
if ($SimHubDirectory) {
    $simHubPath = (Resolve-Path -LiteralPath $SimHubDirectory).ProviderPath
    $buildOptions += "-p:SimHubDir=$simHubPath"
}
function Invoke-DotNet {
    & $DotNet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
}

$destination = [IO.Directory]::CreateDirectory($destination).FullName
$work = Join-Path $destination ('.takt-package-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    Invoke-DotNet publish "$source/src/TAKT.App/TAKT.App.csproj" @buildOptions --no-self-contained -o "$work/app-build"
    Invoke-DotNet publish "$source/src/TAKT.Updater/TAKT.Updater.csproj" @buildOptions --no-self-contained -o "$work/helper-build"
    Invoke-DotNet build "$source/src/TAKT.Plugin.ShakeItAdapter/TAKT.Plugin.ShakeItAdapter.csproj" @buildOptions -o "$work/plugin-build"
    Invoke-DotNet build "$source/tools/ReleasePackage/ReleasePackage.csproj" @buildOptions -o "$work/tool"
    $tool = Join-Path $work 'tool/ReleasePackage.dll'
    $payload = Join-Path $work 'payload'
    Invoke-DotNet $tool stage $source "$work/app-build" "$work/helper-build" "$work/plugin-build" $payload
    if ($UnsignedVerification) {
        Write-Host 'Unsigned verification package.'
    } else {
        & "$PSScriptRoot/sign.ps1" -Path $payload
    }
    Invoke-DotNet $tool pack $version $payload $work
    [IO.File]::Move("$work/$zip.sha256", "$destination/$zip.sha256")
    try {
        [IO.File]::Move("$work/$zip", "$destination/$zip")
    } catch {
        [IO.File]::Delete("$destination/$zip.sha256")
        throw
    }
    Write-Host "Created $destination/$zip and $zip.sha256"
} finally {
    $tempPath = (Resolve-Path -LiteralPath $work).ProviderPath
    if ([IO.Path]::GetDirectoryName($tempPath).TrimEnd('\', '/') -eq $destination.TrimEnd('\', '/') -and
        [IO.Path]::GetFileName($tempPath) -match '^\.takt-package-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $tempPath -Recurse -Force
    }
}
