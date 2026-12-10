[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$PluginPackage,
    [string]$ExpectedSha256,
    [string]$BaselinePackage,
    [string]$BaselineSha256,
    [string]$SevenZip,
    [ValidateSet(0,5,20)][int[]]$BenchmarkIntervals = @(0,5,20),
    [ValidateSet('UiSeed','Semantics','Storage','Benchmark','Crash','All')][string]$Scenario = 'All'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
$repo = Get-FolderRewindRoot -Start $PSScriptRoot
$exe = (Resolve-Path -LiteralPath $Executable).Path
if (!$SevenZip) { $SevenZip = Join-Path $repo '7za.exe' }
$zip = (Resolve-Path -LiteralPath $SevenZip).Path

function Read-Package([string]$FileName, [string]$Expected) {
    $file = (Resolve-Path -LiteralPath $FileName).Path
    if ($Expected -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash -LiteralPath $file).Hash -ine $Expected) {
        throw "Unexpected plugin package SHA-256: $file"
    }
    return $file
}
if ($Scenario -ne 'UiSeed') { $PluginPackage = Read-Package $PluginPackage $ExpectedSha256 }
if ($Scenario -in 'Storage','All') { $BaselinePackage = Read-Package $BaselinePackage $BaselineSha256 }
$run = [IO.Path]::GetFullPath($RunDirectory)
if (Test-Path -LiteralPath $run) { throw "Choose a new isolated output directory: $run" }
$requests = [IO.Directory]::CreateDirectory((Join-Path $run 'requests')).FullName

function Invoke-Probe([string]$Name, [string]$Phase, [hashtable]$Extra = @{}) {
    $workspace = Join-Path $run $Name
    $request = [ordered]@{
        workspace = $workspace; phase = $Phase; sevenZip = $zip; package = $PluginPackage
        packageSha256 = $ExpectedSha256; baselinePackage = $BaselinePackage; baselineSha256 = $BaselineSha256
    }
    foreach ($key in $Extra.Keys) { $request[$key] = $Extra[$key] }
    $path = Join-Path $requests "$Name-$Phase.json"
    $request | ConvertTo-Json | Set-Content -LiteralPath $path -Encoding utf8
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $info.WorkingDirectory = [IO.Path]::GetDirectoryName($exe)
    $info.ArgumentList.Add('--textrewind-acceptance')
    $info.ArgumentList.Add($path)
    $probe = [Diagnostics.Process]::Start($info)
    try {
        if (!$probe.WaitForExit(7200000)) { $probe.Kill($true); throw "Timed out: $Name/$Phase" }
        if ($Phase -eq 'crash-capture') {
            $marker = Join-Path $workspace 'crash-reached'
            if ($probe.ExitCode -eq 0 -or !(Test-Path -LiteralPath $marker) -or (Get-Content $marker -Raw) -cne $Extra.crashAt) {
                throw "The requested crash point was not reached: $Name/$Phase"
            }
        } elseif ($probe.ExitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $workspace "$Phase-passed.json"))) {
            $details = Join-Path $workspace "$Phase-error.txt"
            if (Test-Path -LiteralPath $details) { Get-Content -LiteralPath $details -TotalCount 18 | Out-Host }
            throw "Failed $Name/$Phase (exit $($probe.ExitCode)); evidence: $workspace"
        }
    } finally { $probe.Dispose() }
    Write-Output "PASS $Name/$Phase"
}

if ($Scenario -in 'UiSeed','All') { Invoke-Probe ui seed }
if ($Scenario -in 'Semantics','All') {
    Invoke-Probe semantics seed
    Invoke-Probe semantics semantics
}
if ($Scenario -in 'Storage','All') {
    foreach ($phase in 'storage-seed','storage-upgrade','storage-uninstall','storage-reinstall','storage') {
        Invoke-Probe storage $phase @{ encrypted = $true }
    }
}
if ($Scenario -in 'Crash','All') {
    foreach ($stage in 'Prepared','PayloadsSealed','ArtifactGraphCommitted','HistoryPackCommitted','LocalStateApplied') {
        $name = "crash-$stage"
        $fault = @{ crashAt = "$($stage):after" }
        Invoke-Probe $name crash-seed
        Invoke-Probe $name crash-capture $fault
        Invoke-Probe $name crash-recover $fault
    }
}
if ($Scenario -in 'Benchmark','All') {
    $summaries = @()
    $reference = $null
    foreach ($interval in $BenchmarkIntervals) {
        $name = "small-$interval"
        Invoke-Probe $name benchmark @{ checkpointInterval = $interval; iterations = 21 }
        $report = Get-Content -LiteralPath (Join-Path $run "$name/benchmark-results.json") -Raw | ConvertFrom-Json
        $verified = @($report.rows | Where-Object { $_.treeDigest })
        if ($report.rows.Count -ne 22 -or $verified.Count -ne 4) { throw "Incomplete measurement: $name" }
        $digests = ($verified | ForEach-Object treeDigest) -join ','
        if ($null -ne $reference -and $digests -cne $reference) { throw "Benchmark workloads differ: $name" }
        $reference = $digests
        $summaries += [ordered]@{
            mode = @('Host Smart','TextRewind')[[int]($interval -gt 0)]
            checkpointInterval = $interval; fileCount = $report.fileCount; initialBytes = $report.initialBytes
            captures = $report.rows.Count; addedStorageBytes = $report.totalAddedStorageBytes
            finalDependencyBytes = $report.rows[-1].restoreDependencyBytes; totalCaptureMs = ($report.rows | Measure-Object captureMs -Sum).Sum
            finalRestoreMs = $report.rows[-1].restoreMs; verifiedSteps = @($verified | ForEach-Object step)
            finalDigest = $verified[-1].treeDigest; packageSha256 = $report.packageSha256
        }
    }
    $summaries | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'small-benchmark-summary.json') -Encoding utf8
}
