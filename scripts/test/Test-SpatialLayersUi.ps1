param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [ValidateRange(1, 10)][int]$Cycles = 10,
    [ValidateSet('PASS', 'FAIL')][string]$ExpectedStatus = 'PASS'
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
Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated spatial layer UI acceptance'
$fixtureEnvironment = @{
    FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
    FOLDERREWIND_SPATIAL_UI = '1'
    FOLDERREWIND_SPATIAL_LAYERS_ONLY = '1'
    FOLDERREWIND_SPATIAL_LAYER_CYCLES = "$Cycles"
    FOLDERREWIND_SPATIAL_ROWS = '10000'
    FOLDERREWIND_MANAGER_UI = '0'
    FOLDERREWIND_PERFORMANCE_UI = '0'
    FOLDERREWIND_UI_PROFILING = '0'
    FOLDERREWIND_UI_POST_GC = '0'
}
$previousEnvironment = @{}
foreach ($name in $fixtureEnvironment.Keys) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$process = $null
$driverError = $null

function Invoke-Ui([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp ui @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Wait-Fixture([string]$Name, [int]$Seconds = 40) {
    $path = Join-Path $run $Name
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (!(Test-Path -LiteralPath $path) -and [DateTime]::UtcNow -lt $deadline) {
        $failure = Join-Path $run 'spatial-results.json'
        if (Test-Path -LiteralPath $failure) { throw (Get-Content -Raw -LiteralPath $failure) }
        if ($process.HasExited) { throw "Fixture process exited: $($process.ExitCode)" }
        Start-Sleep -Milliseconds 100
    }
    if (!(Test-Path -LiteralPath $path)) { throw "Timed out waiting for $Name." }
    return (Get-Content -Raw -LiteralPath $path | ConvertFrom-Json)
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
    $env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-spatial-layers-' + [guid]::NewGuid().ToString('N')
    $ready = Wait-Fixture 'layers-ready.json' 90
    if ($ready.status -cne 'READY') { throw 'Spatial layer fixture was not ready.' }
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($process.Id)") | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($main.Count -ne 1) { throw 'Expected exactly one isolated app window.' }
    $hwnd = $main[0].hwnd
    Invoke-Ui @('wait-for', 'SpatialWorkspace_Layer', '-w', "$hwnd", '-t', '10000') | Out-Null
    Capture '00-common.png'
    $names = @('Left only', 'Common', 'Right only', 'Common')
    for ($step = 0; $step -lt $Cycles * 4; $step++) {
        Invoke-Ui @('invoke', 'SpatialWorkspace_Layer', '-w', "$hwnd", '--action', 'expand') | Out-Null
        Invoke-Ui @('invoke', $names[$step % 4], '-w', "$hwnd", '--type', 'ListItem', '--action', 'select') | Out-Null
        $stem = 'layer-{0:D2}' -f $step
        Set-Content -LiteralPath (Join-Path $run ($stem + '.request')) -Value $names[$step % 4]
        $observation = Wait-Fixture ($stem + '.json') 15
        if ($observation.step -ne $step) { throw 'Layer observation does not match the requested step.' }
        if ($step -in @(0, 2) -or $step -eq $Cycles * 4 - 1) { Capture ($stem + '.png') }
    }
    $close = Wait-Fixture 'layers-close-ready.json'
    if ($close.status -cne 'READY') { throw 'Layer cleanup was not ready.' }
    Invoke-Ui @('invoke', 'SpatialWorkspace_Back', '-w', "$hwnd") | Out-Null
    Set-Content -LiteralPath (Join-Path $run 'layers-close.request') -Value 'navigated away'
    $result = Wait-Fixture 'layers-results.json' 40
    $observations = Wait-Fixture 'layers-observations.json'
    if ($result.status -cne $ExpectedStatus -or $result.steps -ne $Cycles * 4 -or !$result.providerDrained) {
        throw "Unexpected layer result: $($result | ConvertTo-Json -Compress)"
    }
    if ($ExpectedStatus -eq 'PASS' -and !$result.ninthViewRejected) { throw 'Ninth view was not rejected.' }
    if ($ExpectedStatus -eq 'PASS' -and !$result.staleDemandRejected) { throw 'An old demand restored a released tile.' }
    if ($ExpectedStatus -eq 'FAIL' -and @($observations.steps | Where-Object { !$_.retained }).Count -eq 0) {
        throw 'Expected baseline failure did not reproduce a changed view identity.'
    }
    [ordered]@{ status = 'PASS'; expectedFixtureStatus = $ExpectedStatus; result = $result } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
    Get-Content -Raw -LiteralPath (Join-Path $run 'driver-results.json')
} catch {
    $driverError = $_
    [ordered]@{ status = 'FAIL'; error = $_.ToString() } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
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
