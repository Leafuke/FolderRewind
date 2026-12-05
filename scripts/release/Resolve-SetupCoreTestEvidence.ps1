[CmdletBinding()]
param([Parameter(Mandatory)][string]$SevenZipRelease, [Parameter(Mandatory)][string]$SevenZipSha256,
      [Parameter(Mandatory)][string]$DownloadDirectory, [ValidateRange(0,2100)][int]$WaitSeconds = 2100,
      [ValidateRange(1,60)][int]$PollSeconds = 30)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../test/CoreTestEvidence.ps1')
$expectedInputs = Get-CoreTestInputs (Join-Path $PSScriptRoot '../..') $SevenZipRelease $SevenZipSha256
$current = Get-CoreTestWorkflowRun
$workflow = 'plugin-v3-hardening.yml'
$workflowPath = ".github/workflows/$workflow"
if ($current.ref -cnotmatch '^refs/heads/(.+)$') {
    return @{ mode = 'local'; reason = 'The release ref has no matching branch push.' }
}
$branch = $Matches[1]
if ($current.repository -cnotmatch '^[\w.-]+/[\w.-]+$' -or $current.repositoryId -cnotmatch '^\d+$' -or
    $current.sourceRevision -cnotmatch '^[a-f0-9]{40}$') {
    throw 'Invalid release workflow identity.'
}
$apiRoot = "https://api.github.com/repos/$($current.repository)/actions"
$headers = @{ Accept = 'application/vnd.github+json'; Authorization = "Bearer $env:GH_TOKEN" }

function Get-ActionsData([string]$Path) {
    Invoke-RestMethod -Uri "$apiRoot/$Path" -Headers $headers -TimeoutSec 15
}

function Receive-TestArtifact($Artifact, [string]$RunId) {
    if ($Artifact.expired -or [string]$Artifact.id -cnotmatch '^\d+$' -or $Artifact.digest -cnotmatch '^sha256:([a-f0-9]{64})$' -or
        [string]$Artifact.workflow_run.id -cne $RunId -or $Artifact.workflow_run.head_sha -cne $current.sourceRevision -or
        [string]$Artifact.workflow_run.repository_id -cne $current.repositoryId -or
        [string]$Artifact.workflow_run.head_repository_id -cne $current.repositoryId) {
        throw 'Core test artifact metadata differs from its GitHub source run.'
    }
    $digest = $Matches[1]
    $directory = Join-Path $DownloadDirectory ([guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($directory)
    $zip = Join-Path $directory 'artifact.zip'
    Invoke-WebRequest -Uri "$apiRoot/artifacts/$($Artifact.id)/zip" -Headers $headers -OutFile $zip -TimeoutSec 15
    if ((Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant() -cne $digest) { throw 'Core test artifact archive digest differs.' }
    $destination = Join-Path $directory 'evidence'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $destination)
    $destination
}

try {
    $query = "event=push&branch=$([Uri]::EscapeDataString($branch))&head_sha=$($current.sourceRevision)&per_page=100"
    $matching = (Get-ActionsData "workflows/$workflow/runs?$query").workflow_runs | Where-Object {
        $_.event -ceq 'push' -and $_.path -ceq $workflowPath -and $_.head_sha -ceq $current.sourceRevision -and
        $_.head_branch -ceq $branch -and [string]$_.repository.id -ceq $current.repositoryId -and
        [string]$_.head_repository.id -ceq $current.repositoryId
    } | Sort-Object created_at, id -Descending | Select-Object -First 1
    if (-not $matching) { return @{ mode = 'local'; reason = 'No matching push run.' } }
    $runId = [string]$matching.id
    $attempt = [string]$matching.run_attempt
    if ($runId -cnotmatch '^\d+$' -or $attempt -cnotmatch '^[1-9]\d*$') { throw 'Invalid push run identity.' }

    $producer = @{
        repository = $current.repository; repositoryId = $current.repositoryId; workflow = $workflowPath; event = 'push'
        ref = $current.ref; sourceRevision = $current.sourceRevision; runId = $runId; attempt = $attempt
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $inputsMatch = $false
    do {
        $run = Get-ActionsData "runs/$runId"
        if ([string]$run.run_attempt -cne $attempt) { return @{ mode = 'local'; reason = 'The push run was retried during selection.' } }
        $jobs = @((Get-ActionsData "runs/$runId/attempts/$attempt/jobs?per_page=100").jobs)
        $verification = @($jobs | Where-Object { $_.name -ceq 'Core verification / Verify core evidence' })
        $failedSlices = @($jobs | Where-Object {
            $_.name -cmatch '^Core verification / Functional tests (host-a|host-b|support)$' -and $_.status -ceq 'completed' -and
            @($_.steps | Where-Object { $_.name -ceq 'Run functional tests' -and $_.conclusion -ceq 'failure' }).Count -ne 0
        })
        if ($verification.Count -gt 1) { throw 'The push run has ambiguous core evidence jobs.' }
        if (-not $inputsMatch -or $failedSlices.Count -or ($verification.Count -eq 1 -and $verification[0].conclusion -ceq 'success')) {
            $artifacts = @((Get-ActionsData "runs/$runId/artifacts?per_page=100").artifacts)
        }
        if (-not $inputsMatch) {
            $inputArtifacts = @($artifacts | Where-Object { $_.name -ceq 'core-test-inputs' })
            if ($inputArtifacts.Count -gt 1) { throw 'The push run has ambiguous core test inputs.' }
            if ($inputArtifacts.Count -eq 1) {
                $directory = Receive-TestArtifact $inputArtifacts[0] $runId
                $inputEvidence = Get-Content -LiteralPath (Join-Path $directory 'inputs.json') -Raw | ConvertFrom-Json -AsHashtable
                if ($inputEvidence.schemaVersion -ne 1 -or $inputEvidence.run.attempt -cnotmatch '^[1-9]\d*$' -or
                    [int]$inputEvidence.run.attempt -gt [int]$attempt) { throw 'Invalid push test input provenance.' }
                $inputProducer = $producer.Clone()
                $inputProducer.attempt = $inputEvidence.run.attempt
                Assert-CoreTestMatch $inputEvidence.run $inputProducer 'Push test input producer'
                Assert-CoreTestMatch $inputEvidence.inputs $expectedInputs 'Push test inputs'
                $inputsMatch = $true
            }
        }

        if ($inputsMatch) {
            foreach ($job in $failedSlices) {
                $slice = ($job.name -split ' ')[-1]
                $sliceArtifacts = @($artifacts | Where-Object { $_.name -ceq "core-test-slice-$slice" })
                if ($sliceArtifacts.Count -ne 1) { continue }
                $directory = Receive-TestArtifact $sliceArtifacts[0] $runId
                $stamp = Get-Content -LiteralPath (Join-Path $directory 'preparation.json') -Raw | ConvertFrom-Json -AsHashtable
                if ($stamp.schemaVersion -ne 1 -or $stamp.slice -cne $slice) { throw 'Invalid push test slice provenance.' }
                Assert-CoreTestMatch $stamp.run $producer 'Failed push test producer'
                Assert-CoreTestMatch $stamp.inputs $expectedInputs 'Failed push test inputs'
                Assert-CoreTestToolDigests $stamp.tools
                return @{ mode = 'blocked'; reason = "Matching push functional tests failed in run $runId (attempt $attempt, $slice)." }
            }
            if ($verification.Count -eq 1 -and $verification[0].conclusion -ceq 'success') {
                $artifactsForAttempt = @($artifacts | Where-Object { $_.name -ceq "core-test-evidence-$attempt" })
                if ($artifactsForAttempt.Count -ne 1) { throw 'Missing or duplicate core evidence for the successful attempt.' }
                $artifact = $artifactsForAttempt[0]
                $directory = Receive-TestArtifact $artifact $runId
                $null = Read-CoreTestEvidence $directory $producer $expectedInputs
                if ([string](Get-ActionsData "runs/$runId").run_attempt -cne $attempt) {
                    return @{ mode = 'local'; reason = 'The push run was retried during validation.' }
                }
                return @{ mode = 'reuse'; reason = "Validated matching push run $runId (attempt $attempt)."
                    artifactId = [string]$artifact.id; runId = $runId; attempt = $attempt }
            }
        }
        if ($run.status -ceq 'completed' -or ($verification.Count -eq 1 -and $verification[0].status -ceq 'completed')) {
            return @{ mode = 'local'; reason = 'The push run has no successful reusable core evidence.' }
        }
        $remaining = $WaitSeconds - $timer.Elapsed.TotalSeconds
        if ($remaining -le 0) { return @{ mode = 'local'; reason = 'Timed out waiting for matching push core evidence.' } }
        Start-Sleep -Seconds ([math]::Min($PollSeconds, $remaining))
    } while ($true)
} catch {
    Write-Warning 'Matching push evidence could not be verified. The current release will test locally.'
    return @{ mode = 'local'; reason = 'Push evidence unavailable or incompatible.' }
}
