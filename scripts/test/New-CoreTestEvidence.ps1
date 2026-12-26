[CmdletBinding()]
param([Parameter(Mandatory)][string]$InputsPath, [Parameter(Mandatory)][string]$SlicesDirectory,
      [Parameter(Mandatory)][string]$OutputDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$source = Get-Content -LiteralPath $InputsPath -Raw | ConvertFrom-Json -AsHashtable
if ($source.schemaVersion -ne 1) { throw 'Unsupported core test inputs version.' }
Assert-CoreTestRunForCurrentAttempt $source.run
$run = Get-CoreTestWorkflowRun
$inputs = Get-CoreTestInputs (Join-Path $PSScriptRoot '../..') $source.inputs.sevenZipRelease $source.inputs.sevenZipSha256
Assert-CoreTestMatch $source.inputs $inputs 'Core test inputs'

$tools = $null
$reports = foreach ($slice in @('host-a','host-b','support')) {
    $directory = Join-Path $SlicesDirectory "core-test-slice-$slice"
    $stamp = Get-Content -LiteralPath (Join-Path $directory 'preparation.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($stamp.schemaVersion -ne 1 -or $stamp.slice -cne $slice) { throw "Core test slice differs: $slice" }
    Assert-CoreTestRunForCurrentAttempt $stamp.run
    Assert-CoreTestMatch $stamp.inputs $inputs 'Core test slice inputs'
    Assert-CoreTestToolDigests $stamp.tools
    if ($tools) { Assert-CoreTestMatch $stamp.tools $tools 'Core test slice tools' }
    $tools = $stamp.tools

    foreach ($name in @(Get-CoreTestSliceReports $slice)) {
        $path = Join-Path $directory "$name/core-tests.trx"
        $destination = Join-Path $OutputDirectory $name
        [void][IO.Directory]::CreateDirectory($destination)
        Copy-Item -LiteralPath $path -Destination (Join-Path $destination 'core-tests.trx')
        [ordered]@{ report = $name; attempt = $stamp.run.attempt; sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() }
    }
}
@{ schemaVersion = 1; run = $run; inputs = $inputs; tools = $tools; reports = @($reports) } |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'evidence.json') -Encoding utf8
$verified = Read-CoreTestEvidence $OutputDirectory $run $inputs
$verified.tests | Format-Table -AutoSize | Out-Host
if ($env:GITHUB_STEP_SUMMARY) {
    "### Core tests`n`n| Suite | Passed |`n| --- | ---: |" >> $env:GITHUB_STEP_SUMMARY
    foreach ($suite in $verified.tests) { "| $($suite.suite) | $($suite.passed) |" >> $env:GITHUB_STEP_SUMMARY }
}
