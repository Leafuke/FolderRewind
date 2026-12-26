[CmdletBinding()]
param([string]$ResultsDirectory = 'artifacts/core-tests', [string]$SevenZipRelease,
      [ValidateSet('All','host-a','host-b','support')][string]$Slice = 'All',
      [ValidateSet('All','Prepare','Test')][string]$Phase = 'All', [string]$InputsPath)
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($ResultsDirectory) { $ResultsDirectory = Resolve-FolderRewindPath -Path $ResultsDirectory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")

$suites = @(Get-CoreTestSliceReports $Slice)
$preparationPath = Join-Path $ResultsDirectory 'preparation.json'
$testInput = $null
if ($InputsPath) {
    $testInput = Get-Content -LiteralPath (Resolve-FolderRewindPath -Path $InputsPath -Root $root) -Raw | ConvertFrom-Json -AsHashtable
    if ($testInput.schemaVersion -ne 1 -or $Slice -eq 'All') { throw 'Expected version 1 inputs for a core test slice.' }
    Assert-CoreTestRunForCurrentAttempt $testInput.run
    $expectedInputs = Get-CoreTestInputs $root $testInput.inputs.sevenZipRelease $testInput.inputs.sevenZipSha256
    Assert-CoreTestMatch $testInput.inputs $expectedInputs 'Core test inputs'
}

if ($Phase -ne 'Test') {
    # Invalidate only this slice's previous results before any prerequisite can fail.
    $previousFiles = @($suites | ForEach-Object { Join-Path $ResultsDirectory "$_/core-tests.trx" })
    foreach ($path in @($previousFiles; $preparationPath; (Join-Path $ResultsDirectory 'timings.json'))) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }

    # Localization contract tests inspect WinUI metadata from the application restore.
    & "$PSScriptRoot/Test-RepositoryLayout.ps1" | Out-Host
    dotnet restore (Join-Path $root 'FolderRewind.slnx') -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw 'Restore Host solution failed.' }
    $assetsPath = Join-Path $root 'src/FolderRewind/obj/project.assets.json'
    if (-not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) { throw "Missing application restore metadata: $assetsPath" }

    if ($testInput) {
        if ($env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64' -or (dotnet --version) -cne $expectedInputs.sdk) {
            throw 'Core test runner platform or SDK differs from the resolved inputs.'
        }
        $tools = & "$PSScriptRoot/Initialize-CoreTestEnvironment.ps1" -SevenZipRelease $expectedInputs.sevenZipRelease `
            -SevenZipInstallerSha256 $expectedInputs.sevenZipSha256 -PassThru
        [void][IO.Directory]::CreateDirectory($ResultsDirectory)
        @{ schemaVersion = 1; slice = $Slice; run = Get-CoreTestWorkflowRun; inputs = $expectedInputs; tools = $tools } |
            ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $preparationPath -Encoding utf8
    } else {
        & "$PSScriptRoot/Initialize-CoreTestEnvironment.ps1" -SevenZipRelease $SevenZipRelease
    }
}
if ($Phase -eq 'Prepare') { return }
if ($testInput) {
    $prepared = Get-Content -LiteralPath $preparationPath -Raw | ConvertFrom-Json -AsHashtable
    if ($prepared.schemaVersion -ne 1 -or $prepared.slice -cne $Slice) { throw 'Wrong core test slice preparation.' }
    Assert-CoreTestMatch $prepared.run (Get-CoreTestWorkflowRun) 'Core test preparation run'
    Assert-CoreTestMatch $prepared.inputs $expectedInputs 'Core test preparation inputs'
}

$projects = @{
    abstractions='tests/FolderRewind.Plugin.Abstractions.Tests/FolderRewind.Plugin.Abstractions.Tests.csproj'
    runtime='tests/FolderRewind.Plugin.Runtime.Tests/FolderRewind.Plugin.Runtime.Tests.csproj'
    host='tests/FolderRewind.Tests/FolderRewind.Tests.csproj'
    recovery='tests/FolderRewind.Core.Recovery.Tests/FolderRewind.Core.Recovery.Tests.csproj'
}
$timings = @()
# Release acceptance covers functional suites; performance measurements are local opt-in runs.
foreach ($suite in $suites) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $filter = 'TestCategory!=PerformanceBenchmark'
    $project = $projects[$suite]
    if ($suite -in @('host-a','host-b')) {
        $project = $projects.host
        $classes = Get-CoreTestHostShardClasses
        $partition = if ($suite -eq 'host-a') { ($classes | ForEach-Object { "ClassName=$_" }) -join '|' }
                     else { ($classes | ForEach-Object { "ClassName!=$_" }) -join '&' }
        $filter += "&($partition)"
    }
    $variant = @(if ($suite -eq 'recovery') { '-p:FolderRewindFaultInjection=true' } else { '--no-restore' })
    $destination = Join-Path $ResultsDirectory $suite
    dotnet test $project -c Release --filter $filter @variant --logger 'trx;LogFileName=core-tests.trx' --results-directory $destination --blame-hang-timeout 2m --blame-hang-dump-type none
    if ($LASTEXITCODE) { throw "Core test suite failed: $suite" }
    $null = Get-CoreTestTrx (Join-Path $destination 'core-tests.trx')
    $timings += @{suite=$suite;seconds=[math]::Round($timer.Elapsed.TotalSeconds,2)}
}
if ($Slice -eq 'All') { & "$PSScriptRoot/Get-SetupTestResults.ps1" -Directory $ResultsDirectory | Out-Host }
$timings | ConvertTo-Json | Set-Content (Join-Path $ResultsDirectory 'timings.json') -Encoding utf8
if ($env:GITHUB_STEP_SUMMARY) {
    "### Core tests`n`n| Suite | Seconds |`n| --- | ---: |" | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    foreach ($row in $timings) { "| $($row.suite) | $($row.seconds) |" | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8 }
}

} finally { Pop-Location }
