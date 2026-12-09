# Run against a local TAKT verification ZIP to exercise the release producer's staging CLI.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageZip,
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$work = Join-Path $tempRoot ('takt-stage-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    & $DotNet build "$root/tools/ReleasePackage/ReleasePackage.csproj" -c Release -p:SkipSimHubDeploy=true -o "$work/tool"
    if ($LASTEXITCODE) { throw 'Could not build the package tool.' }
    Expand-Archive -LiteralPath $PackageZip -DestinationPath "$work/extracted"
    $package = (Get-ChildItem -LiteralPath "$work/extracted" -Directory).FullName
    $tool = "$work/tool/ReleasePackage.dll"
    $inputs = @('stage', $package, "$package/App", "$package/App", "$package/SimHubPlugin")
    & $DotNet $tool @inputs "$work/good"
    if ($LASTEXITCODE) { throw 'The original package should stage successfully.' }

    Copy-Item -LiteralPath "$package/App/TAKT.exe" -Destination "$package/App/TAKT.dll" -Force
    # Redirect diagnostics to a file so Windows PowerShell does not translate native stderr
    # into a terminating error before the exit code and diagnostic can both be checked.
    $ErrorActionPreference = 'Continue'
    & $DotNet $tool @inputs "$work/substituted" 2> "$work/diagnostic.txt"
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -ne 1 -or (Get-Content "$work/diagnostic.txt" -Raw) -notmatch 'App/TAKT\.dll') {
        throw "Expected rejection naming App/TAKT.dll for the substituted native apphost, got exit code $code."
    }
    Write-Host 'Valid package accepted. Native apphost rejected from the managed DLL slot.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolved) -eq $tempRoot -and
        [IO.Path]::GetFileName($resolved) -match '^takt-stage-test-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
