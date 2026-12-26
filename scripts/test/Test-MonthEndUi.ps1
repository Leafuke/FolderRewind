param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$RunDirectory,
    [string]$LegacyExecutable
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
if ($LegacyExecutable) {
    $legacy = [IO.Path]::GetFullPath($LegacyExecutable)
    if (!$legacy.StartsWith($artifacts, [StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath $legacy -PathType Leaf)) {
        throw 'The optional legacy acceptance executable must be inside artifacts.'
    }
}
New-Item -ItemType Directory -Path $run | Out-Null
Set-Content -LiteralPath (Join-Path $run 'acceptance-owner') -Value 'FolderRewind isolated month-end UI acceptance'
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = 'FolderRewind-month-end-' + [guid]::NewGuid().ToString('N')
$process = $null
$driverError = $null
$observations = [Collections.Generic.List[object]]::new()

function Invoke-Ui([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp ui @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Invoke-Dev([string[]]$Arguments) {
    $global:LASTEXITCODE = $null
    $output = @(& winapp devtools @Arguments --json)
    if ($global:LASTEXITCODE -ne 0) { throw "winapp devtools failed: $($Arguments -join ' ') $($output -join ' ')" }
    return $output
}
function Nodes($Items) {
    foreach ($item in $Items) { if ($null -ne $item) { $item; Nodes $item.children } }
}
function Start-Fixture([bool]$Create, [string]$Application = $exe) {
    $environment = @{
        FOLDERREWIND_TEST_DATA_ROOT = (Join-Path $run 'appdata')
        FOLDERREWIND_MANAGER_UI = $(if ($Create) { '1' } else { '0' })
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
    try {
        $script:process = Start-Process -FilePath $Application -WorkingDirectory ([IO.Path]::GetDirectoryName($Application)) -WindowStyle Hidden -PassThru
    } finally {
        foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
    }
    if ($Create) {
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while (!(Test-Path -LiteralPath (Join-Path $run 'ready.txt')) -and [DateTime]::UtcNow -lt $deadline) {
            if ($process.HasExited) { throw 'Fixture exited during startup.' }
            Start-Sleep -Milliseconds 100
        }
        if (!(Test-Path -LiteralPath (Join-Path $run 'ready.txt'))) { throw 'Fixture was not ready.' }
    }
    Invoke-Ui @('wait-for', 'NavView', '-a', "$($process.Id)", '-t', '30000') | Out-Null
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($process.Id)") | ConvertFrom-Json)
    $main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
    if ($main.Count -ne 1) { throw 'Expected one isolated app window.' }
    $script:hwnd = $main[0].hwnd
    Add-Content -LiteralPath (Join-Path $run 'pids.txt') -Value $process.Id
}
function Close-Fixture {
    if ($process -and !$process.HasExited) {
        # This PID was started by this script with the validated, isolated executable.
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
    }
}
function Open-Automation {
    Invoke-Ui @('invoke', 'NavManager', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('wait-for', 'FolderManagerConfigSettings', '-w', "$hwnd", '-t', '10000') | Out-Null
    Invoke-Ui @('invoke', 'FolderManagerConfigSettings', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('invoke', 'ConfigSettingsTabAutomation', '-w', "$hwnd", '--action', 'select') | Out-Null
    Invoke-Ui @('wait-for', 'ConfigSettingsDialog_AutoBackup', '-w', "$hwnd", '-t', '10000') | Out-Null
}
function Select-Day([string]$Name) {
    Invoke-Ui @('scroll-into-view', 'ScheduleDayCombo', '-w', "$hwnd") | Out-Null
    Invoke-Ui @('invoke', 'ScheduleDayCombo', '-w', "$hwnd", '--action', 'expand') | Out-Null
    # WinUI virtualizes the tail of the list in an owned popup window.
    $windows = @(Invoke-Ui @('list-windows', '-a', "$($process.Id)") | ConvertFrom-Json)
    $popup = @($windows | Where-Object { $_.ownerHwnd -eq $hwnd -and $_.className -eq 'Microsoft.UI.Content.PopupWindowSiteBridge' })
    if ($popup.Count -ne 1) { throw 'Expected one owned schedule popup.' }
    Invoke-Ui @('scroll', 'ScheduleDayCombo', '-w', "$($popup[0].hwnd)", '--to', 'bottom') | Out-Null
    Invoke-Ui @('invoke', $Name, '-w', "$($popup[0].hwnd)", '--type', 'ListItem', '--action', 'select') | Out-Null
}
function Save-Day([bool]$MonthEnd) {
    Invoke-Ui @('invoke', 'ProjectSettingsSave', '-w', "$hwnd") | Out-Null
    $configPath = Join-Path $run 'appdata/FolderRewind/config.json'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    function Matches-Expected($Entry) {
        if ($null -eq $Entry -or $Entry.DaySelection -ne 31) { return $false }
        $marker = $Entry.PSObject.Properties['MonthEndMonthSelection']
        if ($MonthEnd) { return $Entry.MonthSelection -eq 2 -and $null -ne $marker -and $marker.Value -eq 0 }
        return $Entry.MonthSelection -eq 0 -and $null -eq $marker
    }
    do {
        Start-Sleep -Milliseconds 100
        try {
            $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
            $entries = @($config.BackupConfigs | Where-Object { $_.Name -eq 'Manager fixture 0' } | ForEach-Object { $_.Automation.ScheduleEntries })
        } catch { $entries = @() }
    } while (($entries.Count -ne 1 -or !(Matches-Expected $entries[0])) -and [DateTime]::UtcNow -lt $deadline)
    if ($entries.Count -ne 1 -or !(Matches-Expected $entries[0])) {
        throw "The expected schedule was not saved: $($entries | ConvertTo-Json -Compress)."
    }
    if ($config.GlobalSettings.EnableNotices -or $config.GlobalSettings.EnableUpdateReminder -or $config.GlobalSettings.Plugins.AutoCheckUpdates) {
        throw 'The fixture did not persist its offline update settings.'
    }
    $marker = $entries[0].PSObject.Properties['MonthEndMonthSelection']
    $observations.Add([ordered]@{ month = $entries[0].MonthSelection; day = $entries[0].DaySelection;
        monthEndMarkerPresent = $null -ne $marker; monthEndMonth = if ($null -ne $marker) { $marker.Value } else { $null }; saved = $true })
}
function Capture-Day([string]$Name, [string]$Expected) {
    Invoke-Ui @('scroll-into-view', 'ScheduleDayCombo', '-w', "$hwnd") | Out-Null
    $value = (Invoke-Ui @('get-value', 'ScheduleDayCombo', '-w', "$hwnd")) -join "`n"
    Set-Content -LiteralPath (Join-Path $run ($Name + '.json')) -Value $value -Encoding utf8
    $display = $value | ConvertFrom-Json
    if ([string]$display.text -cne $Expected) { throw "Reopened schedule did not display ${Expected}: $value" }
    Invoke-Ui @('screenshot', '-w', "$hwnd", '-o', (Join-Path $run ($Name + '.png'))) | Out-Null
}

try {
    Start-Fixture $true
    Open-Automation
    Invoke-Ui @('invoke', 'ConfigSettingsDialog_AutoBackup', '-w', "$hwnd", '--action', 'toggle-on') | Out-Null
    Invoke-Ui @('invoke', 'ConfigSettingsDialog_IntervalMode', '-w', "$hwnd", '--action', 'toggle-off') | Out-Null
    Invoke-Ui @('invoke', 'ConfigSettingsDialog_ScheduledMode', '-w', "$hwnd", '--action', 'toggle-on') | Out-Null
    Invoke-Ui @('scroll-into-view', 'AddScheduleButton', '-w', "$hwnd") | Out-Null
    [xml]$resources = Get-Content -Raw -LiteralPath (Join-Path $repo 'src/FolderRewind/Strings/zh-CN/Resources.resw')
    $tree = Invoke-Ui @('inspect', '-w', "$hwnd", '--depth', '20') | ConvertFrom-Json
    $tree | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath (Join-Path $run 'schedule-labels.json') -Encoding utf8
    $names = @(Nodes $tree.windows.elements | ForEach-Object { $_.name })
    foreach ($key in @('SettingsCard_Schedule.Header', 'Schedule_Description.Text', 'Schedule_Add.Text')) {
        $expected = [string]($resources.root.data | Where-Object name -eq $key).value
        if ([string]::IsNullOrWhiteSpace($expected) -or $expected -cnotin $names) { throw "Missing schedule text: $key" }
    }
    Invoke-Ui @('invoke', 'AddScheduleButton', '-w', "$hwnd") | Out-Null
    Select-Day '月末'
    Save-Day $true
    Invoke-Ui @('invoke', 'ProjectSettingsCancel', '-w', "$hwnd") | Out-Null
    Open-Automation
    Capture-Day 'reopened-month-end' '月末'
    Select-Day '31'
    Save-Day $false
    Invoke-Ui @('invoke', 'ProjectSettingsCancel', '-w', "$hwnd") | Out-Null
    Open-Automation
    Capture-Day 'reopened-day-31' '31'
    Select-Day '月末'
    # Reproduce the temporary empty selection that WinUI can emit while loading
    # the two-way-bound controls. Only this isolated process is attached.
    foreach ($selector in @('ScheduleDayCombo', 'ScheduleMonthCombo')) {
        $change = Invoke-Dev @('set-property', $selector, 'SelectedIndex', '-1', '-a', "$($process.Id)", '--attach')
        $change | Set-Content -LiteralPath (Join-Path $run ($selector + '-temporary-clear.json')) -Encoding utf8
        $transition = $change -join "`n" | ConvertFrom-Json
        if (!$transition.matchesRequested -or [string]$transition.after -cne '-1') {
            throw "The transient selection clear did not take effect for $selector."
        }
    }
    Save-Day $true
    Close-Fixture
    Start-Fixture $false
    Open-Automation
    Capture-Day 'restarted-month-end' '月末'
    if ($LegacyExecutable) {
        Close-Fixture
        Start-Fixture $false $legacy
        Open-Automation
        Capture-Day 'legacy-day' '31'
        $monthValue = (Invoke-Ui @('get-value', 'ScheduleMonthCombo', '-w', "$hwnd")) -join "`n" | ConvertFrom-Json
        if ([string]$monthValue.text -cne '2') { throw 'Legacy host did not display the safe February 31 sentinel.' }
        Invoke-Ui @('invoke', 'ConfigSettingsTabGeneral', '-w', "$hwnd", '--action', 'select') | Out-Null
        Invoke-Ui @('set-value', 'ConfigSettingsName', 'Manager fixture 0 legacy', '-w', "$hwnd") | Out-Null
        Invoke-Ui @('invoke', 'ProjectSettingsSave', '-w', "$hwnd") | Out-Null
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            Start-Sleep -Milliseconds 100
            try {
                $saved = Get-Content -Raw -LiteralPath (Join-Path $run 'appdata/FolderRewind/config.json') | ConvertFrom-Json
                $oldProjects = @($saved.BackupConfigs | Where-Object Name -eq 'Manager fixture 0 legacy')
            } catch { $oldProjects = @() }
        } while ($oldProjects.Count -ne 1 -and [DateTime]::UtcNow -lt $deadline)
        $entry = if ($oldProjects.Count -eq 1) { @($oldProjects[0].Automation.ScheduleEntries) } else { @() }
        if ($entry.Count -ne 1 -or $entry[0].MonthSelection -ne 2 -or $entry[0].DaySelection -ne 31 -or
            $null -eq $entry[0].PSObject.Properties['MonthEndMonthSelection'] -or $entry[0].MonthEndMonthSelection -ne 0) {
            throw 'The legacy host changed the safe February 31 sentinel or the month-end marker while saving.'
        }
        $observations.Add([ordered]@{ legacySave = $true; month = $entry[0].MonthSelection; day = $entry[0].DaySelection;
            monthEndMarkerPreserved = $null -ne $entry[0].PSObject.Properties['MonthEndMonthSelection'] })
        Close-Fixture
        Start-Fixture $false
        Open-Automation
        Capture-Day 'new-host-after-legacy-save' '月末'
    }
    [ordered]@{ status = 'PASS'; observations = $observations; restarted = $true; legacyChecked = [bool]$LegacyExecutable } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
    Get-Content -Raw -LiteralPath (Join-Path $run 'driver-results.json')
} catch {
    $driverError = $_
    if ($hwnd -and $process -and !$process.HasExited) {
        try { Invoke-Ui @('inspect', '-w', "$hwnd", '--depth', '20') | Set-Content -LiteralPath (Join-Path $run 'failure-tree.json') -Encoding utf8 } catch {}
        try { Invoke-Ui @('screenshot', '-w', "$hwnd", '-o', (Join-Path $run 'failure.png')) | Out-Null } catch {}
    }
    [ordered]@{ status = 'FAIL'; error = $_.ToString(); observations = $observations } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $run 'driver-results.json') -Encoding utf8
} finally {
    try { Invoke-Ui @('yield') | Out-Null } catch {}
    [Environment]::SetEnvironmentVariable('WINAPP_UI_WORKFLOW_ID', $previousWorkflow, 'Process')
    Close-Fixture
}
if ($driverError) { throw $driverError }
