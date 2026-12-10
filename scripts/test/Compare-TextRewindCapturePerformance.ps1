[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CompressionOnlyExecutable,
    [Parameter(Mandatory)][string]$ReuseExecutable,
    [Parameter(Mandatory)][string]$PluginPackage,
    [Parameter(Mandatory)][string]$ExpectedSha256,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$SevenZip
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
$repo = Get-FolderRewindRoot -Start $PSScriptRoot
if (!$SevenZip) { $SevenZip = Join-Path $repo '7za.exe' }
$zip = (Resolve-Path -LiteralPath $SevenZip).Path
$package = (Resolve-Path -LiteralPath $PluginPackage).Path
$arms = @{ B = (Resolve-Path -LiteralPath $CompressionOnlyExecutable).Path; C = (Resolve-Path -LiteralPath $ReuseExecutable).Path }
$root = [IO.Path]::GetFullPath($RunDirectory)
if (Test-Path -LiteralPath $root) { throw "Choose a new comparison output directory: $root" }
if ((Get-FileHash -LiteralPath $package).Hash -ine $ExpectedSha256) { throw 'Plugin package identity mismatch.' }
[IO.Directory]::CreateDirectory($root) | Out-Null

function Get-Median([double[]]$Values) {
    if (!$Values.Length) { throw 'No measured samples.' }
    $sorted = @($Values | Sort-Object)
    $middle = [int][Math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$middle] }
    return ($sorted[$middle-1] + $sorted[$middle]) / 2
}

# Common to the prior Host Smart/Native study: ten ordinary modifications, without
# the extra add/delete, larger edits or either format's full/checkpoint steps.
$ordinary = @(1,2,4,7,9,11,13,14,16,17,19,21)
$data = [ordered]@{
    schemaVersion = 1; packageSha256 = $ExpectedSha256; sevenZipSha256 = (Get-FileHash $zip).Hash
    ordinarySteps = $ordinary; executables = @{}; runs = @(); pairs = @()
}
foreach ($arm in $arms.Keys) {
    $folder = Split-Path $arms[$arm]
    $data.executables[$arm] = @(foreach ($file in 'FolderRewind.exe','FolderRewind.dll','FolderRewind.Core.dll','FolderRewind.Plugin.Runtime.dll','FolderRewind.Plugin.Abstractions.dll') {
        @{ file = $file; sha256 = (Get-FileHash -LiteralPath (Join-Path $folder $file)).Hash }
    })
}
if ($data.executables.B[2].sha256 -eq $data.executables.C[2].sha256 -or $data.executables.B[3].sha256 -eq $data.executables.C[3].sha256) {
    throw 'Two distinct Core and Runtime builds are required.'
}
$expectedTrees = $null
foreach ($pair in 1..3) {
    $order = if ($pair -eq 2) { 'C','B' } else { 'B','C' }
    $paired = @{}
    foreach ($arm in $order) {
        $run = Join-Path $root "pair-$pair-$arm"
        & (Join-Path $PSScriptRoot 'Test-TextRewindIntegration.ps1') -Executable $arms[$arm] -RunDirectory $run -Scenario Benchmark `
            -BenchmarkIntervals 20 -PluginPackage $package -ExpectedSha256 $ExpectedSha256 -SevenZip $zip
        $fixture = Join-Path $run 'small-20'
        $report = Get-Content -Raw -LiteralPath (Join-Path $fixture 'benchmark-results.json') | ConvertFrom-Json
        $config = (Get-Content -Raw -LiteralPath (Join-Path $fixture 'appdata/FolderRewind/config.json') | ConvertFrom-Json).BackupConfigs[0]
        if ($report.fileCount -ne 1000 -or $report.initialBytes -ne 100000000 -or $report.compressionLevel -ne 1 -or $report.isEncrypted -or
            $report.packageSha256 -ine $ExpectedSha256 -or $config.Archive.Method -ne 'LZMA2' -or $config.Archive.CompressionLevel -ne 1) { throw 'Benchmark configuration mismatch.' }
        $trees = @($report.rows | Where-Object treeDigest)
        if (($trees.step -join ',') -cne '0,5,20,21') { throw 'Missing restore verifications.' }
        if ($null -ne $expectedTrees -and ($trees.treeDigest -join ',') -cne $expectedTrees) { throw 'Restored tree digest mismatch.' }
        $expectedTrees = $trees.treeDigest -join ','
        $logs = @(Get-ChildItem -LiteralPath (Join-Path $fixture 'appdata/FolderRewind/logs') -Filter 'app-*.log' | Sort-Object Name |
            ForEach-Object { Get-Content -LiteralPath $_.FullName } | Where-Object { $_ -cmatch 'event=history\.diagnostics; type=backup;.*; stage=capture' })
        if ($logs.Count -ne $report.rows.Count) { throw 'Capture timings could not be matched to individual diagnostics.' }
        $points = @(foreach ($step in $ordinary) {
            $row = $report.rows[$step]; $line = $logs[$step]
            if ($row.step -ne $step -or $row.checkpoint) { throw 'Unexpected benchmark step.' }
            $calls = @{}
            foreach ($command in 'a','l','x') {
                if ($line -cnotmatch "(?:counters=|,)7z-$command=(\d+)(?:,|;)") { throw "Missing 7-Zip $command counter." }
                $calls[$command] = [int]$Matches[1]
            }
            [pscustomobject]@{ step = $step; captureMs = $row.captureMs; createCalls = $calls.a; listCalls = $calls.l; extractCalls = $calls.x }
        })
        $sample = [pscustomobject]@{
            pair = $pair; arm = $arm; folder = $fixture; ordinary = $points; medianMs = (Get-Median $points.captureMs)
            captureTotalMs = ($report.rows.captureMs | Measure-Object -Sum).Sum; addedBytes = $report.totalAddedStorageBytes
            finalDependencyBytes = $report.rows[-1].restoreDependencyBytes; restores = @($trees | Select-Object step,restoreMs,treeDigest)
        }
        $paired[$arm] = $sample; $data.runs += $sample
        $data | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'comparison.json') -Encoding utf8
    }
    foreach ($i in 0..($ordinary.Count-1)) {
        $b = $paired.B.ordinary[$i]; $c = $paired.C.ordinary[$i]
        if ($b.createCalls -ne $c.createCalls -or $c.extractCalls -ne $b.extractCalls-1 -or $c.listCalls -ne $b.listCalls-1) {
            throw "Expected one fewer baseline list/extract at pair $pair step $($b.step)."
        }
    }
    $data.pairs += @{ pair = $pair; order = $order; compressionOnlyMedianMs = $paired.B.medianMs; reuseMedianMs = $paired.C.medianMs }
}
$data.compressionOnlyMedianMs = Get-Median @($data.runs | Where-Object arm -eq B | ForEach-Object { $_.ordinary.captureMs })
$data.reuseMedianMs = Get-Median @($data.runs | Where-Object arm -eq C | ForEach-Object { $_.ordinary.captureMs })
$data | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'comparison.json') -Encoding utf8
if ($data.reuseMedianMs -ge $data.compressionOnlyMedianMs) { throw 'The pooled ordinary Smart median did not improve.' }
Write-Output "PASS 36 matched Smart samples per arm. Median: $($data.compressionOnlyMedianMs) -> $($data.reuseMedianMs) ms."
