param(
    [Parameter(Mandatory = $true)]
    [string]$AssemblyPath,
    [int]$Iterations = 2000
)

$ErrorActionPreference = 'Stop'
$resolvedAssembly = (Resolve-Path -LiteralPath $AssemblyPath).Path
Add-Type -Path $resolvedAssembly

$deviceType = [type]::GetType('TAKT.App.Audio.AudioDeviceInfo, TAKT', $true)
$engineType = [type]::GetType('TAKT.App.Audio.RenderEngine, TAKT', $true)
$providerType = $engineType.GetNestedType('VoiceSampleProvider', [Reflection.BindingFlags]'NonPublic')
if ($null -eq $providerType) { throw 'VoiceSampleProvider was not found.' }

$device = [Activator]::CreateInstance($deviceType, @('scope-benchmark', 'Scope benchmark', 1))
$engine = [Activator]::CreateInstance($engineType, @($device, 3))
$provider = [Activator]::CreateInstance($providerType, @($engine, 48000, 1))
$block = New-Object 'single[]' 8192

function Invoke-Blocks([bool]$captureEnabled) {
    $engine.SetScopeCaptureEnabled($captureEnabled)
    for ($warmup = 0; $warmup -lt 2000; $warmup++) {
        $null = $provider.Read($block, 0, $block.Length)
    }

    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
    [GC]::Collect()
    $before = [Diagnostics.Process]::GetCurrentProcess().TotalProcessorTime
    for ($index = 0; $index -lt $Iterations; $index++) {
        $null = $provider.Read($block, 0, $block.Length)
    }
    return ([Diagnostics.Process]::GetCurrentProcess().TotalProcessorTime - $before).TotalMilliseconds
}

try {
    $off = @(1..5 | ForEach-Object { Invoke-Blocks $false })
    $on = @(1..5 | ForEach-Object { Invoke-Blocks $true })
    $offMedian = ($off | Sort-Object)[2]
    $onMedian = ($on | Sort-Object)[2]
    [pscustomobject]@{
        Iterations = $Iterations
        CaptureOffSamplesMilliseconds = ($off | ForEach-Object { $_.ToString('F3', [Globalization.CultureInfo]::InvariantCulture) }) -join ', '
        CaptureOnSamplesMilliseconds = ($on | ForEach-Object { $_.ToString('F3', [Globalization.CultureInfo]::InvariantCulture) }) -join ', '
        CaptureOffMedianMilliseconds = $offMedian.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
        CaptureOnMedianMilliseconds = $onMedian.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
        CaptureOffIsLower = $offMedian -lt $onMedian
    } | Format-List
}
finally {
    if ($null -ne $engine) { $engine.Dispose() }
}
