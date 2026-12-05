[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportPath, [Parameter(Mandatory)][string]$AssetsDirectory,
      [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$SourceRevision,
      [Parameter(Mandatory)][ValidatePattern('^\d+$')][string]$RunId)
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($ReportPath) { $ReportPath = Resolve-FolderRewindPath -Path $ReportPath -Root $folderRewindScriptRoot }
if ($AssetsDirectory) { $AssetsDirectory = Resolve-FolderRewindPath -Path $AssetsDirectory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$public = @(& "$PSScriptRoot/../release/Get-SetupReleaseAssets.ps1" -Directory $AssetsDirectory -Version $Version)
$report = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json -AsHashtable
if ($report.schemaVersion -ne 3 -or $report.version -cne $Version -or $report.sourceRevision -cne $SourceRevision -or
    $report.sourceDirty -or $report.runId -cne $RunId -or $report.installerExperience -cne 'not-run') { throw 'Release report identity differs.' }
if ($report.Contains('manualInstallerApproval')) { throw 'Manual approval is not supported by the automated release report.' }
if (@($report.assets).Count -ne 2 -or @($report.checks).Count -ne 2 -or @($report.tests).Count -ne 4) { throw 'Incomplete release report.' }
$testEvidence = $report.testEvidence
$testRun = $testEvidence.run
if ($testEvidence.artifactId -cnotmatch '^[1-9]\d*$' -or $testRun.runId -cnotmatch '^[1-9]\d*$' -or
    $testRun.attempt -cnotmatch '^[1-9]\d*$' -or $testRun.sourceRevision -cne $SourceRevision -or
    $testRun.repository -cnotmatch '^[\w.-]+/[\w.-]+$' -or $testRun.repositoryId -cnotmatch '^\d+$') {
    throw 'Invalid core test provenance in the release report.'
}
switch -CaseSensitive ($testRun.event) {
    'push' {
        if ($testRun.workflow -cne '.github/workflows/plugin-v3-hardening.yml' -or $testRun.ref -cnotmatch '^refs/heads/.+$' -or $testRun.runId -ceq $RunId) {
            throw 'The reused tests must come from the trusted branch workflow.'
        }
    }
    'workflow_dispatch' {
        if ($testRun.workflow -cne '.github/workflows/release-setup.yml' -or $testRun.runId -cne $RunId -or -not $testRun.ref) {
            throw 'Fallback tests must come from the current release run.'
        }
    }
    default { throw 'Unexpected core test evidence source.' }
}
$inputs = Get-CoreTestInputs $folderRewindScriptRoot $report.sevenZip.tag $report.sevenZip.x64
if ($report.sevenZip.arm64 -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid ARM64 7-Zip digest.' }
Assert-CoreTestMatch $testEvidence.inputs $inputs 'Release test inputs'
Assert-CoreTestToolDigests $testEvidence.tools
$requiredReports = @('abstractions','runtime','host-a','host-b','recovery')
if (@($testEvidence.reports).Count -ne $requiredReports.Count) { throw 'Incomplete core test report digests.' }
foreach ($name in $requiredReports) {
    $rows = @($testEvidence.reports | Where-Object { $_.report -ceq $name })
    if ($rows.Count -ne 1 -or $rows[0].attempt -cnotmatch '^[1-9]\d*$' -or [int]$rows[0].attempt -gt [int]$testRun.attempt -or
        $rows[0].sha256 -cnotmatch '^[a-f0-9]{64}$') { throw "Invalid core test report digest: $name" }
}
foreach ($architecture in @('x64','arm64')) {
    $name = "FolderRewind_${Version}_Setup_$architecture.exe"
    $asset = @($report.assets | Where-Object { $_.name -ceq $name -and $_.architecture -ceq $architecture })
    $checks = @($report.checks | Where-Object architecture -CEQ $architecture)
    $hash = (Get-FileHash -LiteralPath (Join-Path $AssetsDirectory $name)).Hash.ToLowerInvariant()
    if ($asset.Count -ne 1 -or $asset[0].sha256 -cne $hash -or $checks.Count -ne 1) { throw "Missing or mismatched package: $architecture" }
    $check = $checks[0]
    if ($check.runId -cne $RunId -or $check.sourceRevision -cne $SourceRevision -or $check.version -cne $Version -or
        $check.sevenZipRelease -cne $report.sevenZip.tag -or $check.sevenZipInstallerSha256 -cne $report.sevenZip[$architecture] -or
        $check.packageSha256 -cne $hash -or -not $check.evidence) { throw 'Checks are not bound to this package and run.' }
    $required = @('build','resources','resource-negative','ice','production-identity','migration-payload')
    if ($architecture -eq 'x64') { $required += @('native','release-policy') }
    if (@($check.results).Count -ne $required.Count) { throw 'Unexpected package check set.' }
    foreach ($id in $required) {
        $row = @($check.results | Where-Object id -CEQ $id)
        if ($row.Count -ne 1 -or $row[0].status -cne 'passed') { throw "Required check did not pass: $architecture/$id" }
    }
}
foreach ($suite in @('abstractions','runtime','host','recovery')) {
    $rows = @($report.tests | Where-Object suite -CEQ $suite)
    if ($rows.Count -ne 1 -or $rows[0].status -cne 'passed' -or $rows[0].total -le 0 -or $rows[0].passed -ne $rows[0].total) { throw "Incomplete core test suite: $suite" }
}
Write-Host 'Automated release checks and exact candidate bytes accepted; installer experience was not run.'

} finally { Pop-Location }
