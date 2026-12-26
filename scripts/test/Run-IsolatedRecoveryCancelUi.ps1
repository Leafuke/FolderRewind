param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$RclonePath = 'D:/Programs/Software-Test/rclone/rclone.exe',
    [string]$PythonPath = 'python',
    [switch]$WaitForUiPermit,
    [switch]$ReusePrepared
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$artifacts = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
$exe = [IO.Path]::GetFullPath($Executable)
$run = [IO.Path]::GetFullPath($RunDirectory)
$rclone = [IO.Path]::GetFullPath($RclonePath)
if (!$exe.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !$run.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath $rclone -PathType Leaf) -or
    (!$ReusePrepared -and (Test-Path -LiteralPath $run))) { throw 'Use an acceptance executable and a new run directory inside artifacts.' }
if ($ReusePrepared) {
    $owner = Get-Content -Raw -LiteralPath (Join-Path $run 'acceptance-owner')
    if ($owner.Trim() -cne 'FolderRewind isolated loopback recovery UI acceptance' -or
        !(Test-Path -LiteralPath (Join-Path $run 'service-results.json') -PathType Leaf)) {
        throw 'Only a prepared, marked recovery fixture can be reused.'
    }
    $oldReport = Join-Path $run 'evidence/zh-CN-Recovery-results.json'
    if (Test-Path -LiteralPath $oldReport -PathType Leaf) {
        Copy-Item -LiteralPath $oldReport -Destination (Join-Path $run ('evidence/recovery-before-retry-' + [DateTime]::UtcNow.Ticks + '.json'))
    }
} else {
    New-Item -ItemType Directory -Path $run | Out-Null
    Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated loopback recovery UI acceptance'
    Set-Content -LiteralPath (Join-Path $run 'rclone-path') -Value $rclone
}
$python = (Get-Command $PythonPath -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$serverScript = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ui-round2-webdav.py'))
if ($ReusePrepared) {
    $url = (Get-Content -Raw -LiteralPath (Join-Path $run 'webdav-url')).Trim()
    $uri = [Uri]$url
    if ($uri.Scheme -cne 'http' -or $uri.Host -cne '127.0.0.1' -or $uri.Port -le 0) { throw 'The saved backend is not loopback.' }
    $port = $uri.Port
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
    try { $listener.Start() } finally { $listener.Stop() }
} else {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $listener.Start(); $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $url = "http://127.0.0.1:$port/"
    Set-Content -LiteralPath (Join-Path $run 'webdav-url') -Value $url
}
$server = $null
$app = $null
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
try {
    $logSuffix = if ($ReusePrepared) { '-retry-' + [DateTime]::UtcNow.Ticks } else { '' }
    $server = Start-Process -FilePath $python -ArgumentList @('-u', "`"$serverScript`"", '--root', "`"$run`"", '--port', "$port") `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run "webdav$logSuffix.stdout.log") -RedirectStandardError (Join-Path $run "webdav$logSuffix.stderr.log")
    Set-Content -LiteralPath (Join-Path $run 'webdav-pid.txt') -Value $server.Id
    $ready = $false
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        if ($server.HasExited) { throw 'The isolated WebDAV process exited.' }
        try { $client = [Net.Sockets.TcpClient]::new(); $client.Connect('127.0.0.1', $port); $client.Dispose(); $ready = $true; break }
        catch { Start-Sleep -Milliseconds 100 }
    }
    if (!$ready) { throw 'The loopback WebDAV fixture did not start.' }
    if (!$ReusePrepared) {
        Write-Host 'Preparing isolated backup and loopback recovery data.'
        $prepare = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) `
            -ArgumentList @('--ui-round2-acceptance', "`"$run`"") -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput (Join-Path $run 'prepare.stdout.log') -RedirectStandardError (Join-Path $run 'prepare.stderr.log')
        if (!$prepare.WaitForExit(300000)) { Stop-Process -Id $prepare.Id -Force; throw 'The isolated recovery fixture timed out.' }
        if ($prepare.ExitCode -ne 0) { throw "Recovery fixture preparation failed; inspect service-results.json and logs. Exit code: $($prepare.ExitCode)." }
    }
    $service = Get-Content -Raw -LiteralPath (Join-Path $run 'service-results.json') | ConvertFrom-Json
    if (@($service | Where-Object status -ne 'PASS').Count) { throw 'Recovery fixture preparation reported failed checks.' }
    $configPath = Join-Path $run 'appdata/FolderRewind/config.json'
    $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
    if (!$ReusePrepared) {
        $config.GlobalSettings.EnableNotices = $false
        $config.GlobalSettings.EnableUpdateReminder = $false
        $config.GlobalSettings.MsiShellIdentityNoticeShown = $true
        $config.GlobalSettings.Plugins.AutoCheckUpdates = $false
        $config.GlobalSettings.Language = 'zh-CN'
        $config | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $configPath -Encoding utf8
    } elseif ($config.GlobalSettings.EnableNotices -or $config.GlobalSettings.EnableUpdateReminder -or $config.GlobalSettings.Plugins.AutoCheckUpdates) {
        throw 'The reused fixture does not have offline update settings.'
    }
    if ($WaitForUiPermit) {
        Set-Content -LiteralPath (Join-Path $run 'ui-start-ready') -Value 'Loopback data prepared; waiting for the UI driver.'
        $deadline = [DateTime]::UtcNow.AddMinutes(5)
        while (!(Test-Path -LiteralPath (Join-Path $run 'ui-start.request')) -and [DateTime]::UtcNow -lt $deadline) {
            if ($server.HasExited) { throw 'The isolated WebDAV process exited while waiting.' }
            Start-Sleep -Milliseconds 100
        }
        if (!(Test-Path -LiteralPath (Join-Path $run 'ui-start.request'))) { throw 'UI start was not released.' }
    }
    $environment = @{
        FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
        FOLDERREWIND_MANAGER_UI = '0'
        FOLDERREWIND_PLUGIN_UI = '0'
        FOLDERREWIND_SPATIAL_UI = '0'
        FOLDERREWIND_PERFORMANCE_UI = '0'
        FOLDERREWIND_UI_PROFILING = '0'
        FOLDERREWIND_UI_POST_GC = '0'
    }
    $previous = @{}
    foreach ($name in $environment.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
    }
    try { $app = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -WindowStyle Hidden -PassThru }
    finally { foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') } }
    Set-Content -LiteralPath (Join-Path $run 'app-pid.txt') -Value $app.Id
    Write-Host 'Opening independent recovery and testing cancellation.'
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-UiUxRoundTwo.ps1') -AppPid $app.Id -FixtureRoot $run -Phase Recovery -Language zh-CN -CandidatePath $exe
    if ($LASTEXITCODE -ne 0) { throw 'The independent recovery setup phase failed.' }
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-UiUxRoundTwo.ps1') -AppPid $app.Id -FixtureRoot $run -Phase RecoveryCancel -Language zh-CN -CandidatePath $exe
    if ($LASTEXITCODE -ne 0) { throw 'The recovery cancellation phase failed.' }
} finally {
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    if ($app -and !$app.HasExited) {
        # This PID belongs to the isolated process started above.
        [void]$app.CloseMainWindow()
        if (!$app.WaitForExit(5000)) { Stop-Process -Id $app.Id -Force }
    }
    if ($server -and !$server.HasExited) { Stop-Process -Id $server.Id -Force }
}
