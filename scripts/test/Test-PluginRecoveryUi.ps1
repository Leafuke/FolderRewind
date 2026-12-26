param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$RunDirectory,
    [ValidateSet('Rollback', 'Repair', 'ActiveRollback')][string]$Scenario = 'Rollback'
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$artifacts = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
$exe = [IO.Path]::GetFullPath($Executable)
$fixture = [IO.Path]::GetFullPath($FixtureDirectory)
$run = [IO.Path]::GetFullPath($RunDirectory)
if (@($exe, $fixture, $run | Where-Object { !$_.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) }).Count -ne 0 -or
    !(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath $fixture -PathType Container) -or
    (Test-Path -LiteralPath $run)) { throw 'Use an acceptance executable, fixture, and new run directory inside artifacts.' }
$fixturePlugin = Join-Path $fixture 'plugins/com.example.package'
$fixtureState = Get-Content -Raw -LiteralPath (Join-Path $fixturePlugin 'install-state.v1.json') | ConvertFrom-Json
if ($fixtureState.pluginId.value -cne 'com.example.package' -or $fixtureState.currentVersion -cne '2.0.0' -or
    $fixtureState.previousKnownGoodVersion -cne '1.0.0' -or $fixtureState.versionLocked) { throw 'Unexpected plugin fixture state.' }
New-Item -ItemType Directory -Path $run | Out-Null
Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated plugin recovery UI acceptance'
Set-Content -LiteralPath (Join-Path $run 'plugin-fixture') -Value 'com.example.package'
$appDirectory = Join-Path $run 'appdata/FolderRewind'
$pluginsRoot = Join-Path $appDirectory 'plugins'
New-Item -ItemType Directory -Path $pluginsRoot -Force | Out-Null
Copy-Item -LiteralPath $fixturePlugin -Destination $pluginsRoot -Recurse
Copy-Item -LiteralPath (Join-Path $fixture '2.0.0.frplugin') -Destination (Join-Path $run 'repair.frplugin')
$statePath = Join-Path $pluginsRoot 'com.example.package/install-state.v1.json'
$brokenDll = Join-Path $pluginsRoot 'com.example.package/versions/2.0.0/Fixture.PluginOne.dll'
$expectedDllHash = (Get-FileHash -LiteralPath $brokenDll -Algorithm SHA256).Hash
if ($Scenario -ne 'ActiveRollback') { Remove-Item -LiteralPath $brokenDll }
$enabledText = if ($Scenario -eq 'ActiveRollback') { 'true' } else { 'false' }
$initialConfig = @'
{
  "schemaVersion": 3,
  "GlobalSettings": {
    "Language": "zh-CN",
    "EnableNotifications": false,
    "EnableNotices": false,
    "EnableUpdateReminder": false,
    "MsiShellIdentityNoticeShown": true,
    "Plugins": {
      "AutoCheckUpdates": false,
      "EnabledIntent": { "com.example.package": __ENABLED__ },
      "TypedSettings": { "com.example.package": { "required": "isolated-value" } }
    }
  },
  "BackupConfigs": []
}
'@
$initialConfig.Replace('__ENABLED__', $enabledText) | Set-Content -LiteralPath (Join-Path $appDirectory 'config.json') -Encoding utf8

$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-plugin-recovery-' + [guid]::NewGuid().ToString('N')
$process = $null
$driverError = $null
$observations = [Collections.Generic.List[object]]::new()
function Invoke-Ui([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp ui @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Nodes($Items) {
    foreach ($item in $Items) { if ($null -ne $item) { $item; Nodes $item.children } }
}
function Start-Fixture([string]$ExpectedControl) {
    $environment = @{
        FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
        FOLDERREWIND_MANAGER_UI = '1'
        FOLDERREWIND_PLUGIN_UI = '1'
        FOLDERREWIND_SPATIAL_UI = '0'
        FOLDERREWIND_PERFORMANCE_UI = '0'
        FOLDERREWIND_UI_PROFILING = '0'
        FOLDERREWIND_UI_POST_GC = '0'
        FOLDERREWIND_PLUGIN_TEST_MARKER = (Join-Path $run 'plugin-constructed.txt')
    }
    $previous = @{}
    foreach ($name in $environment.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
    }
    try {
        $script:process = Start-Process -FilePath $exe -WorkingDirectory ([IO.Path]::GetDirectoryName($exe)) -WindowStyle Hidden -PassThru
    } finally {
        foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    }
    Add-Content -LiteralPath (Join-Path $run 'pids.txt') -Value $process.Id
    $readyPath = Join-Path $run 'plugin-ui-ready.json'
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        if ($process.HasExited) { throw 'Plugin fixture exited during startup.' }
        Start-Sleep -Milliseconds 100
        try { $ready = Get-Content -Raw -LiteralPath $readyPath -ErrorAction Stop | ConvertFrom-Json } catch { $ready = $null }
    } while (!$ready -and [DateTime]::UtcNow -lt $deadline)
    if (!$ready -or $ready.status -cne 'READY') { throw "Plugin fixture was not ready: $($ready.error)" }
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($process.Id)") | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($main.Count -ne 1) { throw 'Expected one isolated app window.' }
    $script:hwnd = $main[0].hwnd
    Invoke-Ui @('wait-for', $ExpectedControl, '-w', "$hwnd", '-t', '10000') | Out-Null
}
function Close-Fixture {
    if ($process -and !$process.HasExited) {
        # This PID was started by this script with the validated, isolated executable.
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
    }
}
function Read-State { Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json }
function Require-Settings {
    $config = Get-Content -Raw -LiteralPath (Join-Path $appDirectory 'config.json') | ConvertFrom-Json
    $settings = $config.GlobalSettings.Plugins
    if ($settings.AutoCheckUpdates -or [bool]$settings.EnabledIntent.'com.example.package' -ne ($Scenario -eq 'ActiveRollback') -or
        $settings.TypedSettings.'com.example.package'.required -cne 'isolated-value') {
        throw 'Plugin settings or disabled intent changed.'
    }
}
function Wait-State([string]$Version, [bool]$Locked) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 100
        try { $state = Read-State } catch { $state = $null }
    } while ((!$state -or $state.currentVersion -cne $Version -or [bool]$state.versionLocked -ne $Locked) -and [DateTime]::UtcNow -lt $deadline)
    if (!$state -or $state.currentVersion -cne $Version -or [bool]$state.versionLocked -ne $Locked) {
        throw "Unexpected plugin install state: $($state | ConvertTo-Json -Depth 8 -Compress)"
    }
    Require-Settings
    $observations.Add([ordered]@{ version = $Version; locked = $Locked; settingsPreserved = $true })
}
function Capture([string]$Name) {
    Invoke-Ui @('screenshot', '-w', "$hwnd", '-o', (Join-Path $run $Name)) | Out-Null
}
function Choose-Package([string]$Path) {
    $picker = @()
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        $windows = @(Invoke-Ui @('list-windows') | ConvertFrom-Json)
        $picker = @($windows | Where-Object { $_.processName -eq 'PickerHost' -and $_.ownerHwnd -eq $hwnd })
        if ($picker.Count -eq 1) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($picker.Count -ne 1) { throw 'Expected one owned file picker.' }
    $tree = Invoke-Ui @('inspect', '-w', "$($picker[0].hwnd)", '-d', '8') | ConvertFrom-Json
    $edit = @(Nodes $tree.windows.elements | Where-Object { $_.type -eq 'Edit' -and $_.automationId -in @('1001','1148','1152') })
    $confirm = @(Nodes $tree.windows.elements | Where-Object { $_.type -eq 'Button' -and $_.automationId -eq '1' })
    if ($edit.Count -ne 1 -or $confirm.Count -ne 1) { throw 'Picker controls were ambiguous.' }
    Invoke-Ui @('set-value', $edit[0].selector, $Path, '-w', "$($picker[0].hwnd)") | Out-Null
    Invoke-Ui @('invoke', $confirm[0].selector, '-w', "$($picker[0].hwnd)") | Out-Null
}

try {
    Start-Fixture $(if ($Scenario -eq 'ActiveRollback') { 'PluginRollback' } else { 'PluginRepair' })
    Wait-State '2.0.0' $false
    Capture $(if ($Scenario -eq 'ActiveRollback') { 'active-v2.png' } else { 'damaged.png' })
    if ($Scenario -eq 'ActiveRollback') {
        $marker = Join-Path $run 'plugin-constructed.txt'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (!(Test-Path -LiteralPath $marker -PathType Leaf) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (!(Test-Path -LiteralPath $marker -PathType Leaf)) { throw 'Enabled v2 was not constructed.' }
        Remove-Item -LiteralPath $marker
        Invoke-Ui @('invoke', 'PluginRollback', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('wait-for', 'PluginRecoveryConfirm', '-w', "$hwnd", '-t', '5000') | Out-Null
        Invoke-Ui @('invoke', 'PrimaryButton', '-w', "$hwnd") | Out-Null
        Wait-State '1.0.0' $true
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (!(Test-Path -LiteralPath $marker -PathType Leaf) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (!(Test-Path -LiteralPath $marker -PathType Leaf)) { throw 'Rollback did not construct the enabled v1.' }
        $observations.Add([ordered]@{ enabledRollbackActivated = $true })
        Capture 'active-v1-locked.png'
    } elseif ($Scenario -eq 'Repair') {
        Invoke-Ui @('invoke', 'PluginRepair', '-w', "$hwnd") | Out-Null
        Choose-Package (Join-Path $run 'repair.frplugin')
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (!(Test-Path -LiteralPath $brokenDll -PathType Leaf) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (!(Test-Path -LiteralPath $brokenDll -PathType Leaf) -or (Get-FileHash -LiteralPath $brokenDll -Algorithm SHA256).Hash -cne $expectedDllHash) {
            throw 'The repaired entry assembly is missing or differs from the fixture.'
        }
        Wait-State '2.0.0' $false
        Invoke-Ui @('wait-for', 'PluginRepair', '--gone', '-w', "$hwnd", '-t', '10000') | Out-Null
        Capture 'repaired.png'
    } else {
        Invoke-Ui @('wait-for', 'PluginRollback', '-w', "$hwnd", '-t', '10000') | Out-Null
        Invoke-Ui @('invoke', 'PluginRollback', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('wait-for', 'PluginRecoveryConfirm', '-w', "$hwnd", '-t', '5000') | Out-Null
        Invoke-Ui @('invoke', 'CloseButton', '-w', "$hwnd") | Out-Null
        Wait-State '2.0.0' $false
        Invoke-Ui @('invoke', 'PluginRollback', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('wait-for', 'PluginRecoveryConfirm', '-w', "$hwnd", '-t', '5000') | Out-Null
        Capture 'rollback-confirmation.png'
        Invoke-Ui @('invoke', 'PrimaryButton', '-w', "$hwnd") | Out-Null
        Wait-State '1.0.0' $true
        Close-Fixture
        Remove-Item -LiteralPath (Join-Path $run 'plugin-ui-ready.json')
        Start-Fixture 'PluginUnlock'
        Wait-State '1.0.0' $true
        Invoke-Ui @('wait-for', 'PluginUnlock', '-w', "$hwnd", '-t', '10000') | Out-Null
        Capture 'locked-after-restart.png'
        Invoke-Ui @('invoke', 'PluginUnlock', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('wait-for', 'PluginRecoveryConfirm', '-w', "$hwnd", '-t', '5000') | Out-Null
        Invoke-Ui @('invoke', 'CloseButton', '-w', "$hwnd") | Out-Null
        Wait-State '1.0.0' $true
        Invoke-Ui @('invoke', 'PluginUnlock', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('wait-for', 'PluginRecoveryConfirm', '-w', "$hwnd", '-t', '5000') | Out-Null
        Invoke-Ui @('invoke', 'PrimaryButton', '-w', "$hwnd") | Out-Null
        Wait-State '1.0.0' $false
    }
    [ordered]@{ status = 'PASS'; scenario = $Scenario; observations = $observations } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
    Get-Content -Raw -LiteralPath (Join-Path $run 'driver-results.json')
} catch {
    $driverError = $_
    if ($hwnd -and $process -and !$process.HasExited) {
        try { Invoke-Ui @('inspect', '-w', "$hwnd", '--depth', '20') | Set-Content -LiteralPath (Join-Path $run 'failure-tree.json') -Encoding utf8 } catch {}
        try { Capture 'failure.png' } catch {}
    }
    [ordered]@{ status = 'FAIL'; error = $_.ToString(); observations = $observations } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
} finally {
    try { Invoke-Ui @('yield') | Out-Null } catch {}
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    Close-Fixture
}
if ($driverError) { throw $driverError }
