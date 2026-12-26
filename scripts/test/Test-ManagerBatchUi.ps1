param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [ValidateRange(0, 500)][int]$ExpectedBatchRefreshCount = 1,
    [switch]$ObserveResetFailure,
    [switch]$SkipRapidSwitch
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$artifacts = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
$exe = [IO.Path]::GetFullPath($Executable)
$run = [IO.Path]::GetFullPath($RunDirectory)
if (!$exe.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !$run.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !(Test-Path -LiteralPath $exe -PathType Leaf) -or (Test-Path -LiteralPath $run)) {
    throw 'Use an acceptance executable and a new run directory inside artifacts.'
}

New-Item -ItemType Directory -Path $run | Out-Null
Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated manager batch UI acceptance'
$fixtureEnvironment = @{
    FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
    FOLDERREWIND_MANAGER_UI = '1'
    FOLDERREWIND_MANAGER_SWITCH_UI = $(if ($SkipRapidSwitch) { '0' } else { '1' })
    FOLDERREWIND_MANAGER_OBSERVE_RESET_FAILURE = $(if ($ObserveResetFailure) { '1' } else { '0' })
    FOLDERREWIND_PERFORMANCE_UI = '0'
    FOLDERREWIND_UI_PROFILING = '0'
    FOLDERREWIND_UI_POST_GC = '0'
    FOLDERREWIND_SPATIAL_UI = '0'
}
$previousEnvironment = @{}
foreach ($name in $fixtureEnvironment.Keys) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$process = $null
$driverError = $null
$rapid = $null
$single = $null
$leave = $null

function Invoke-Ui([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp ui @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Wait-Fixture([string]$Name, [int]$Seconds = 30) {
    $path = Join-Path $run $Name
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (!(Test-Path -LiteralPath $path) -and [DateTime]::UtcNow -lt $deadline) {
        $failure = Join-Path $run 'manager-results.json'
        if ($Name -ne 'manager-results.json' -and (Test-Path -LiteralPath $failure)) {
            throw (Get-Content -Raw -LiteralPath $failure)
        }
        if ($process.HasExited) { throw "Fixture process exited: $($process.ExitCode)" }
        Start-Sleep -Milliseconds 100
    }
    if (!(Test-Path -LiteralPath $path)) { throw "Timed out waiting for $Name." }
    if ($Name.EndsWith('.json')) { return (Get-Content -Raw -LiteralPath $path | ConvertFrom-Json) }
}
function Nodes($Items) {
    foreach ($item in $Items) {
        if ($null -ne $item) { $item; Nodes $item.children }
    }
}
function Capture([string]$Name) {
    $path = Join-Path $run $Name
    Invoke-Ui @('screenshot', '-w', "$hwnd", '-o', $path) | Out-Null
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Screenshot missing: $path" }
}

try {
    foreach ($name in $fixtureEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $fixtureEnvironment[$name], 'Process')
    }
    try {
        $process = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -WindowStyle Hidden -PassThru
    } finally {
        foreach ($name in $fixtureEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
        }
    }
    Set-Content -LiteralPath (Join-Path $run 'pid.txt') -Value $process.Id
    $env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-manager-batch-' + [guid]::NewGuid().ToString('N')
    Wait-Fixture 'ready.txt' 60
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($process.Id)") | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($main.Count -ne 1) { throw 'Expected exactly one isolated app window.' }
    $hwnd = $main[0].hwnd
    Invoke-Ui @('invoke', 'NavManager', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'FolderManagerFolderList', '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('focus', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('scroll', 'FolderManagerFolderList', '-w', "$hwnd", '--wheel', '-15') | Out-Null
    Start-Sleep -Milliseconds 750
    $tree = Invoke-Ui @('inspect', '-w', "$hwnd", '--interactive', '--depth', '15') | ConvertFrom-Json
    $tree | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath (Join-Path $run 'initial-tree.json')
    $folder = @(Nodes @($tree.windows | ForEach-Object { $_.elements }) | Where-Object {
        $_.automationId -like 'FolderManagerFolder_*' -and -not $_.isOffscreen
    } | Select-Object -First 1)
    if ($folder.Count -ne 1) { throw 'No visible folder after scrolling.' }
    Invoke-Ui @('invoke', "$($folder[0].automationId)", '-w', "$hwnd", '--action', 'select') | Out-Null
    Capture 'before.png'
    Set-Content -LiteralPath (Join-Path $run 'reset.request') -Value 'reset'
    $reset = Wait-Fixture 'reset-result.json'
    if ($reset.status -cne 'PASS' -and !$ObserveResetFailure) { throw 'Reset did not pass.' }
    Set-Content -LiteralPath (Join-Path $run 'batch.request') -Value 'append 500 items in one UI dispatch'
    $batch = Wait-Fixture 'batch-result.json' 60
    if ($batch.status -cne 'OBSERVED' -or $batch.additions -ne 500 -or $batch.count -ne 1000 -or
        !$batch.selectionPreserved -or !$batch.orderMatchesSource) { throw 'Batch behavior evidence is incomplete.' }
    Capture 'after-batch.png'
    Set-Content -LiteralPath (Join-Path $run 'replace.request') -Value 'replace models with the same IDs'
    $replacement = Wait-Fixture 'replacement-result.json'
    if ($replacement.status -cne 'PASS') { throw 'Model replacement did not pass.' }
    Capture 'replacement.png'
    Set-Content -LiteralPath (Join-Path $run 'switch.request') -Value 'switch projects with an update queued'
    if (!$SkipRapidSwitch) {
        $rapid = Wait-Fixture 'rapid-switch-result.json' 60
        if ($rapid.status -cne 'PASS' -or $rapid.returnResets -ne 0 -or $rapid.finalBResets -ne 1 -or
            !$rapid.staleSelectionObserved -or !$rapid.staleSelectionRejected -or
            !$rapid.pendingBPreserved -or !$rapid.pendingBInvalidatedAfterSwitch -or $rapid.staleVisibleIndex -lt 0 -or
            !$rapid.finalProjectionMatches -or !$rapid.selectionCleared -or $rapid.finalCount -ne 500) {
            throw 'Rapid project switching evidence is incomplete.'
        }
        Set-Content -LiteralPath (Join-Path $run 'single-switch.request') -Value 'switch separately to A and B'
        $ready = Wait-Fixture 'single-switch-ready.json' 60
        if ($ready.status -cne 'READY' -or $ready.count -ne 500 -or
            $ready.singleToAResets -ne 1 -or $ready.singleToBResets -ne 1 -or $ready.projectId -ne $rapid.finalProjectId) {
            throw 'Separate project switching did not display the final project.'
        }
        $tree = Invoke-Ui @('inspect', '-w', "$hwnd", '--interactive', '--depth', '15') | ConvertFrom-Json
        $tree | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath (Join-Path $run 'single-switch-tree.json') -Encoding utf8
        $folder = @(Nodes @($tree.windows | ForEach-Object { $_.elements }) | Where-Object {
            $_.automationId -like 'FolderManagerFolder_*' -and -not $_.isOffscreen
        } | Select-Object -First 1)
        if ($folder.Count -ne 1) { throw 'No visible folder after the separate project switch.' }
        $selectedId = $folder[0].automationId.Substring('FolderManagerFolder_'.Length)
        Invoke-Ui @('invoke', "$($folder[0].automationId)", '-w', "$hwnd", '--action', 'select') | Out-Null
        Capture 'single-project-selection.png'
        $selectionRequest = Join-Path $run 'single-select.request'
        $selectionTemporary = Join-Path $run 'single-select.request.tmp'
        Set-Content -LiteralPath $selectionTemporary -Value $selectedId
        Move-Item -LiteralPath $selectionTemporary -Destination $selectionRequest
        $single = Wait-Fixture 'single-switch-result.json'
        if ($single.status -cne 'PASS' -or $single.projectId -ne $ready.projectId -or $single.selectedId -ne $selectedId -or
            !$single.selectedInCurrentProject -or !$single.uiAndViewModelMatch) {
            throw 'The visible row was not selected in the final project.'
        }
        Set-Content -LiteralPath (Join-Path $run 'leave.request') -Value 'leave while a refresh is queued'
        $leave = Wait-Fixture 'leave-result.json'
        if ($leave.status -cne 'PASS' -or $leave.leaveResets -ne 0 -or !$leave.projectionUnchanged -or !$leave.homeVisible) {
            throw 'A queued project refresh changed the projection after navigation.'
        }
        Capture 'after-leave.png'
    }
    $final = Wait-Fixture 'manager-results.json'
    if ($final.status -cne 'PASS' -or (!$SkipRapidSwitch -and !$final.rapidSwitchUi)) { throw $final.error }
    $status = if ($batch.refreshes -eq $ExpectedBatchRefreshCount) { 'PASS' } else { 'FAIL' }
    [ordered]@{ status = $status; expectedRefreshes = $ExpectedBatchRefreshCount; reset = $reset; batch = $batch;
        rapidSwitch = $rapid; singleSwitch = $single; leave = $leave; final = $final } |
        ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
    if ($status -ne 'PASS') { throw "Expected $ExpectedBatchRefreshCount batch refresh(es), observed $($batch.refreshes)." }
    Get-Content -Raw -LiteralPath (Join-Path $run 'driver-results.json')
} catch {
    $driverError = $_
    if (!(Test-Path -LiteralPath (Join-Path $run 'driver-results.json'))) {
        [ordered]@{ status = 'FAIL'; error = $_.ToString() } | ConvertTo-Json |
            Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
    }
} finally {
    if ($env:WINAPP_UI_WORKFLOW_ID) { try { Invoke-Ui @('yield') | Out-Null } catch {} }
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    if ($process -and !$process.HasExited) {
        # This PID was started by this script with the validated, isolated executable.
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
    }
}
if ($driverError) { throw $driverError }
