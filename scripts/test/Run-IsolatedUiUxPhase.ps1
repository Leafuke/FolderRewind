param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [Parameter(Mandatory)][ValidateSet('Manager', 'Recipe', 'Export', 'Settings', 'Migration')][string]$Phase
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
Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated UI UX phase acceptance'
$environment = @{
    FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
    FOLDERREWIND_MANAGER_UI = '1'
    FOLDERREWIND_PLUGIN_UI = '0'
    FOLDERREWIND_SPATIAL_UI = '0'
    FOLDERREWIND_PERFORMANCE_UI = '0'
    FOLDERREWIND_UI_PROFILING = '0'
    FOLDERREWIND_UI_POST_GC = '0'
}
$previous = @{}
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$process = $null
try {
    foreach ($name in $environment.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
    }
    try {
        $process = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -WindowStyle Hidden -PassThru
    } finally {
        foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    }
    Set-Content -LiteralPath (Join-Path $run 'pid.txt') -Value $process.Id
    $env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-uiux-setup-' + [guid]::NewGuid().ToString('N')
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while (!(Test-Path -LiteralPath (Join-Path $run 'ready.txt')) -and [DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) { throw 'Fixture exited during startup.' }
        Start-Sleep -Milliseconds 100
    }
    if (!(Test-Path -LiteralPath (Join-Path $run 'ready.txt'))) { throw 'Fixture was not ready.' }
    $windows = @(winapp ui list-windows -a "$($process.Id)" --json | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($LASTEXITCODE -ne 0 -or $main.Count -ne 1) { throw 'Expected one isolated app window.' }
    $hwnd = $main[0].hwnd
    winapp ui invoke NavManager -w "$hwnd" --json | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not open the synthetic project.' }
    $configPath = Join-Path $run 'appdata/FolderRewind/config.json'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 100
        try { $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json } catch { $config = $null }
    } while ((!$config -or @($config.BackupConfigs).Count -ne 2) -and [DateTime]::UtcNow -lt $deadline)
    if (!$config -or @($config.BackupConfigs).Count -ne 2 -or $config.GlobalSettings.EnableNotices -or
        $config.GlobalSettings.EnableUpdateReminder -or $config.GlobalSettings.Plugins.AutoCheckUpdates) {
        throw 'Synthetic projects or offline settings were not saved.'
    }
    if ($Phase -eq 'Migration') {
        # Keep the valid import preview small while retaining a real, isolated source and project identity.
        $config.BackupConfigs = @($config.BackupConfigs[0])
        $config.BackupConfigs[0].SourceFolders = @($config.BackupConfigs[0].SourceFolders[0])
        $config | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $run 'valid.json') -Encoding utf8
        Set-Content -LiteralPath (Join-Path $run 'invalid.frhistory') -Value 'synthetic invalid package'
    }
    winapp ui yield --json | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not release the setup UI workflow.' }
    if ($Phase -in @('Settings', 'Migration')) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-UiUxRoundTwo.ps1') -AppPid $process.Id -FixtureRoot $run -Phase $Phase -Language zh-CN -CandidatePath $exe
    } else {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-UiUxRoundOne.ps1') -AppPid $process.Id -FixtureRoot $run -Phase $Phase -ExportProjectName 'Manager fixture 0'
    }
    if ($LASTEXITCODE -ne 0) {
        try { winapp ui inspect -w "$hwnd" --depth 20 --json | Set-Content -LiteralPath (Join-Path $run 'failure-tree.json') -Encoding utf8 } catch {}
        try { winapp ui screenshot -w "$hwnd" -o (Join-Path $run 'failure.png') --json | Out-Null } catch {}
        throw "$Phase UI phase failed; inspect its evidence directory."
    }
} finally {
    try { winapp ui yield --json | Out-Null } catch {}
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    if ($process -and !$process.HasExited) {
        # This PID was started by this script with the validated, isolated executable.
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
    }
}
