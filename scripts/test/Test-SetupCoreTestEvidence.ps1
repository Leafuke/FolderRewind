[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultDirectory, [Parameter(Mandatory)][string]$SourceRevision,
      [Parameter(Mandatory)][string]$ReleaseRunId, [Parameter(Mandatory)][hashtable]$SevenZip)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$inputs = Get-CoreTestInputs (Join-Path $PSScriptRoot '../..') $SevenZip.tag $SevenZip.x64
$fixtureBranch = 'dev'
$releaseRun = @{
    repository='example/FolderRewind'; repositoryId='42'; workflow='.github/workflows/release-setup.yml'
    event='workflow_dispatch'; ref="refs/heads/$fixtureBranch"; sourceRevision=$SourceRevision; runId=$ReleaseRunId; attempt='2'
}
$pushRun = $releaseRun.Clone()
$pushRun.workflow='.github/workflows/plugin-v3-hardening.yml'; $pushRun.event='push'; $pushRun.runId='456'
$tools = @{sevenZipExecutableSha256=('a' * 64);rcloneExecutableSha256=('b' * 64);openListExecutableSha256=('c' * 64)}
$root = Join-Path $ResultDirectory 'core-evidence'
$envNames = @('REPOSITORY','REPOSITORY_ID','WORKFLOW_REF','EVENT_NAME','REF','SHA','RUN_ID','RUN_ATTEMPT','STEP_SUMMARY')
$previous = @{}
foreach ($name in $envNames) { $previous[$name] = [Environment]::GetEnvironmentVariable("GITHUB_$name") }

function Set-FixtureRun($Run) {
    $env:GITHUB_REPOSITORY = $Run.repository
    $env:GITHUB_REPOSITORY_ID = $Run.repositoryId
    $env:GITHUB_WORKFLOW_REF = "$($Run.repository)/$($Run.workflow)@$($Run.ref)"
    $env:GITHUB_EVENT_NAME = $Run.event
    $env:GITHUB_REF = $Run.ref
    $env:GITHUB_SHA = $Run.sourceRevision
    $env:GITHUB_RUN_ID = $Run.runId
    $env:GITHUB_RUN_ATTEMPT = $Run.attempt
    $env:GITHUB_STEP_SUMMARY = ''
}

function New-FixtureEvidence($Run, [string]$Destination) {
    Set-FixtureRun $Run
    $sliceRoot = Join-Path $Destination 'slices'
    $inputDir = Join-Path $Destination 'input'
    [void][IO.Directory]::CreateDirectory($inputDir)
    $inputRun = $Run.Clone(); $inputRun.attempt = '1'
    $inputPath = Join-Path $inputDir 'inputs.json'
    @{schemaVersion=1;run=$inputRun;inputs=$inputs} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $inputPath
    foreach ($slice in @('host-a','host-b','support')) {
        $slicePath = Join-Path $sliceRoot "core-test-slice-$slice"
        $sliceRun = if ($slice -eq 'host-a') { $inputRun } else { $Run }
        foreach ($name in @(Get-CoreTestSliceReports $slice)) {
            $directory = Join-Path $slicePath $name
            [void][IO.Directory]::CreateDirectory($directory)
            $class = if ($name -eq 'host-a') { 'FolderRewind.Tests.HistoryRestoreProtocolCrashTests' } else { 'FolderRewind.Tests.FixtureTest' }
            @"
<TestRun><Results><UnitTestResult testId="$name" testName="Fixture" outcome="Passed" /></Results><TestDefinitions>
<UnitTest id="$name"><TestMethod className="$class" name="Fixture" /></UnitTest></TestDefinitions>
<ResultSummary outcome="Completed"><Counters total="1" passed="1" /></ResultSummary></TestRun>
"@ | Set-Content -LiteralPath (Join-Path $directory 'core-tests.trx')
        }
        @{schemaVersion=1;slice=$slice;run=$sliceRun;inputs=$inputs;tools=$tools} | ConvertTo-Json -Depth 8 |
            Set-Content -LiteralPath (Join-Path $slicePath 'preparation.json')
    }
    $output = Join-Path $Destination 'results'
    & "$PSScriptRoot/New-CoreTestEvidence.ps1" -InputsPath $inputPath -SlicesDirectory $sliceRoot -OutputDirectory $output
    $output
}

try {
    $localEvidence = New-FixtureEvidence $releaseRun (Join-Path $root 'local')
    $verified = Read-CoreTestEvidence $localEvidence $releaseRun $inputs
    if (@($verified.reports | Where-Object { $_.report -eq 'host-a' })[0].attempt -ne '1' -or $verified.tests[2].total -ne 2) {
        throw 'Expected both Host reports, including a shard from a previous successful attempt.'
    }
    $pushEvidence = New-FixtureEvidence $pushRun (Join-Path $root 'push')
    Set-FixtureRun $releaseRun

    $artifactFiles = @{}
    function New-MockArtifact([string]$Id, [string]$Name, [string]$Directory) {
        $file = Join-Path $root "$Id.zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($Directory, $file)
        $artifactFiles[$Id] = $file
        @{
            id=$Id; name=$Name; expired=$false; digest='sha256:'+(Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()
            workflow_run=@{id=$pushRun.runId;head_sha=$SourceRevision;repository_id=$pushRun.repositoryId;head_repository_id=$pushRun.repositoryId}
        }
    }
    $inputArtifact = New-MockArtifact '901' 'core-test-inputs' (Join-Path $root 'push/input')
    $resultArtifact = New-MockArtifact '902' 'core-test-evidence-2' $pushEvidence
    $failureArtifact = New-MockArtifact '903' 'core-test-slice-host-b' (Join-Path $root 'push/slices/core-test-slice-host-b')
    $mock = @{ status='in_progress'; visibility='ready'; queryCount=0; inputs=$inputArtifact; results=$resultArtifact }

    function Invoke-RestMethod($Uri, $Headers, $TimeoutSec) {
        switch -Wildcard ($Uri) {
            '*/workflows/plugin-v3-hardening.yml/runs?*' {
                if ($Uri -cnotmatch "[?&]branch=$fixtureBranch(&|$)") { throw "Wrong push branch in $Uri" }
                $runs = @(if ($mock.visibility -ne 'missing') {
                    @{id=$pushRun.runId;run_attempt=$pushRun.attempt;created_at='2026-01-01T00:00:00Z';event='push';path=$pushRun.workflow;
                      head_sha=$SourceRevision;head_branch=$fixtureBranch;repository=@{id=$pushRun.repositoryId};head_repository=@{id=$pushRun.repositoryId}}
                })
                return @{workflow_runs=$runs}
            }
            '*/runs/456' { return @{run_attempt=$pushRun.attempt;status=$mock.status} }
            '*/attempts/2/jobs?*' {
                $mock.queryCount++
                $jobs = @(switch ($mock.visibility) {
                    'failure' { @{name='Core verification / Functional tests host-b';status='completed';conclusion='failure';steps=@(@{name='Run functional tests';conclusion='failure'})} }
                    'ready' { @{name='Core verification / Verify core evidence';status='completed';conclusion='success'} }
                    'wait' { if ($mock.queryCount -ge 2) { @{name='Core verification / Verify core evidence';status='completed';conclusion='success'} } }
                })
                return @{jobs=$jobs}
            }
            '*/runs/456/artifacts?*' { return @{artifacts=@($mock.inputs,$mock.results,$failureArtifact)} }
            default { throw "Unexpected read API request: $Uri" }
        }
    }
    function Invoke-WebRequest($Uri, $Headers, $TimeoutSec, $OutFile) {
        if ($Uri -notmatch '/artifacts/(\d+)/zip$') { throw "Unexpected download request: $Uri" }
        Copy-Item -LiteralPath $artifactFiles[$Matches[1]] -Destination $OutFile
    }
    function Expect-Selection([string]$Name, [string]$Mode, [int]$WaitSeconds = 0) {
        $decision = & "$PSScriptRoot/../release/Resolve-SetupCoreTestEvidence.ps1" -SevenZipRelease $SevenZip.tag -SevenZipSha256 $SevenZip.x64 `
            -DownloadDirectory (Join-Path $root 'downloads') -WaitSeconds $WaitSeconds -PollSeconds 1
        if ($decision.mode -cne $Mode -or ($Mode -eq 'reuse' -and $decision.artifactId -cne '902')) {
            throw "Unexpected core test selection for $Name`: $($decision.mode), $($decision.reason)"
        }
        Write-Host "Core test selection accepted: $Name"
    }

    Expect-Selection 'reuse a completed test job while its workflow is running' 'reuse'
    $mock.visibility='wait'; $mock.queryCount=0
    Expect-Selection 'wait for the same push attempt' 'reuse' 2
    $mock.visibility='pending'
    Expect-Selection 'fall back after waiting' 'local'
    $mock.visibility='failure'
    Expect-Selection 'block proven functional failure' 'blocked'
    $mock.visibility='missing'
    Expect-Selection 'fall back when the push run is absent' 'local'
    $mock.visibility='ready'; $inputArtifact.expired=$true
    Expect-Selection 'fall back on expired evidence' 'local'
    $inputArtifact.expired=$false; $resultArtifact.digest='sha256:' + ('d' * 64)
    Expect-Selection 'fall back on corrupt evidence' 'local'

    [pscustomobject]@{ directory=$localEvidence; producer=$releaseRun; artifactId='900' }
} finally {
    foreach ($name in $envNames) { [Environment]::SetEnvironmentVariable("GITHUB_$name", $previous[$name], 'Process') }
}
