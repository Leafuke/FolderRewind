[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputPath, [string]$SevenZipRelease, [string]$SevenZipSha256)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
if (-not $SevenZipRelease -and -not $SevenZipSha256) {
    $asset = & "$PSScriptRoot/../build/Get-SevenZipRelease.ps1" -Platforms x64
    $SevenZipRelease = $asset.tag
    $SevenZipSha256 = $asset.sha256
}
$inputs = Get-CoreTestInputs (Join-Path $PSScriptRoot '../..') $SevenZipRelease $SevenZipSha256
$output = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
@{ schemaVersion = 1; run = Get-CoreTestWorkflowRun; inputs = $inputs } |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $output -Encoding utf8
