param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$FixtureRoot,
    [string]$PythonPath = 'python'
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$artifacts = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
$exe = [IO.Path]::GetFullPath($Executable)
$root = [IO.Path]::GetFullPath($FixtureRoot)
if (!$exe.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !$root.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or
    !(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'The executable and fixture must be inside artifacts.' }
$owner = Get-Content -Raw -LiteralPath (Join-Path $root 'acceptance-owner')
if ($owner.Trim() -cne 'FolderRewind isolated loopback recovery UI acceptance') { throw 'Expected the prepared recovery fixture.' }
$service = Get-Content -Raw -LiteralPath (Join-Path $root 'service-results.json') | ConvertFrom-Json
if (@($service | Where-Object status -ne 'PASS').Count) { throw 'The backup fixture has failed preparation checks.' }
$config = Get-Content -Raw -LiteralPath (Join-Path $root 'appdata/FolderRewind/config.json') | ConvertFrom-Json
$project = @($config.BackupConfigs | Where-Object Name -eq 'Round two renamed')
$rootPrefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if ($project.Count -ne 1 -or $project[0].SourceFolders.Count -ne 1 -or
    ![IO.Path]::GetFullPath($project[0].SourceFolders[0].Path).StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.Path]::GetFullPath($project[0].DestinationPath).StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    $config.GlobalSettings.EnableNotices -or $config.GlobalSettings.EnableUpdateReminder -or $config.GlobalSettings.Plugins.AutoCheckUpdates) {
    throw 'Unexpected source, destination, or offline settings in the synthetic fixture.'
}
$uri = [Uri](Get-Content -Raw -LiteralPath (Join-Path $root 'webdav-url')).Trim()
if ($uri.Scheme -cne 'http' -or $uri.Host -cne '127.0.0.1' -or $uri.Port -le 0) { throw 'The backend must be loopback.' }
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $uri.Port)
try { $listener.Start() } finally { $listener.Stop() }
$python = (Get-Command $PythonPath -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$serverScript = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ui-round2-webdav.py'))
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$server = $null
$app = $null
$driverError = $null
function Invoke-Ui([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp ui @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Nodes($Items) { foreach ($item in $Items) { if ($null -ne $item) { $item; Nodes $item.children } } }
try {
    $suffix = [DateTime]::UtcNow.Ticks
    $server = Start-Process -FilePath $python -ArgumentList @('-u', "`"$serverScript`"", '--root', "`"$root`"", '--port', "$($uri.Port)") `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $root "history-webdav-$suffix.stdout.log") -RedirectStandardError (Join-Path $root "history-webdav-$suffix.stderr.log")
    $ready = $false
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        if ($server.HasExited) { throw 'The isolated WebDAV process exited.' }
        try { $client = [Net.Sockets.TcpClient]::new(); $client.Connect('127.0.0.1', $uri.Port); $client.Dispose(); $ready = $true; break }
        catch { Start-Sleep -Milliseconds 100 }
    }
    if (!$ready) { throw 'The loopback WebDAV fixture did not start.' }
    $environment = @{
        FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $root 'appdata')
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
    Set-Content -LiteralPath (Join-Path $root 'history-app-pid.txt') -Value $app.Id
    $env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-history-' + [guid]::NewGuid().ToString('N')
    Invoke-Ui @('wait-for', 'NavHome', '-a', "$($app.Id)", '-t', '30000') | Out-Null
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($app.Id)") | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($main.Count -ne 1) { throw 'Expected one isolated app window.' }
    $hwnd = $main[0].hwnd
    Invoke-Ui @('invoke', 'NavHome', '-w', "$hwnd") | Out-Null
    $card = 'HomeConfigCard_' + $project[0].Id
    Invoke-Ui @('wait-for', $card, '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('invoke', $card, '-w', "$hwnd") | Out-Null
    $folder = 'FolderManagerFolder_' + $project[0].SourceFolders[0].Id
    Invoke-Ui @('wait-for', $folder, '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('invoke', $folder, '-w', "$hwnd", '--action', 'select') | Out-Null
    Invoke-Ui @('invoke', 'FolderManagerOpenHistory', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'HistoryVersionList', '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('invoke', 'AdvancedHistoryItem', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'HistoryBranchFilter', '-w', "$hwnd", '-t', '10000') | Out-Null
    $tree = Invoke-Ui @('inspect', 'HistoryVersionList', '-w', "$hwnd", '--interactive', '--depth', '12') | ConvertFrom-Json
    $tree | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath (Join-Path $root 'history-branch-setup-tree.json') -Encoding utf8
    $more = @(Nodes $tree.windows.elements | Where-Object { $_.automationId -like 'HistoryVersionMore_*' -and !$_.isOffscreen } | Select-Object -First 1)
    if ($more.Count -ne 1) { throw 'No visible synthetic history version was available.' }
    $versionId = $more[0].automationId.Substring('HistoryVersionMore_'.Length)
    Invoke-Ui @('invoke', $more[0].automationId, '-w', "$hwnd") | Out-Null
    $create = 'HistoryVersionCreateBranch_' + $versionId
    Invoke-Ui @('wait-for', $create, '-w', "$hwnd", '-t', '5000') | Out-Null
    Invoke-Ui @('invoke', $create, '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'AppDialogTextInput', '-w', "$hwnd", '-t', '5000') | Out-Null
    $branch = 'UI round one branch ' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    Invoke-Ui @('set-value', 'AppDialogTextInput', $branch, '-w', "$hwnd") | Out-Null
    Invoke-Ui @('invoke', 'PrimaryButton', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'AppDialogTextInput', '--gone', '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('yield') | Out-Null
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-UiUxRoundOne.ps1') -AppPid $app.Id -FixtureRoot $root `
        -Phase History -ExportProjectName 'Round two renamed' -BranchName $branch
    if ($LASTEXITCODE -ne 0) { throw 'The isolated history UI phase failed.' }
} catch {
    $driverError = $_
    if ($hwnd -and $app -and !$app.HasExited) {
        try { Invoke-Ui @('inspect', '-w', "$hwnd", '--depth', '20') | Set-Content -LiteralPath (Join-Path $root 'history-failure-tree.json') -Encoding utf8 } catch {}
        try { Invoke-Ui @('screenshot', '-w', "$hwnd", '-o', (Join-Path $root 'history-failure.png')) | Out-Null } catch {}
    }
} finally {
    if ($env:WINAPP_UI_WORKFLOW_ID) { try { Invoke-Ui @('yield') | Out-Null } catch {} }
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    if ($app -and !$app.HasExited) {
        [void]$app.CloseMainWindow()
        if (!$app.WaitForExit(5000)) { Stop-Process -Id $app.Id -Force }
    }
    if ($server -and !$server.HasExited) { Stop-Process -Id $server.Id -Force }
}
if ($driverError) { throw $driverError }
