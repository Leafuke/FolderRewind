[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($Directory) { $Directory = Resolve-FolderRewindPath -Path $Directory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $Directory -Filter 'core-tests.trx' -Recurse -File)
if ($files.Count -ne 4) { throw 'Expected exactly four complete core test reports.' }
foreach ($suite in @('abstractions','runtime','host','recovery')) {
    $match = @($files | Where-Object { $_.Directory.Name -ceq $suite })
    if ($match.Count -ne 1) { throw "Missing or duplicate test suite: $suite" }
    $trx = Get-CoreTestTrx $match[0].FullName
    $count = $trx.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
    [pscustomobject]@{suite=$suite;total=[int]$count.GetAttribute('total');passed=[int]$count.GetAttribute('passed');status='passed'}
}

} finally { Pop-Location }
