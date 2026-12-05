param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$PluginPackage,
    [Parameter(Mandatory)][string]$Workspace
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Workspace).Path
$candidate = (Resolve-Path -LiteralPath $Executable).Path
$package = (Resolve-Path -LiteralPath $PluginPackage).Path
$data = Join-Path $root 'appdata'
$configFile = Join-Path $data 'FolderRewind/config.json'
if (!(Test-Path -LiteralPath (Join-Path $root 'acceptance-owner')) -or
    (Get-Content -Raw -LiteralPath (Join-Path $root 'acceptance-owner')).Trim() -ne 'textrewind-acceptance-v1') { throw 'Missing isolated TextRewind fixture owner.' }
$fixture = Get-Content -Raw -LiteralPath (Join-Path $root 'textrewind-ui.json') | ConvertFrom-Json
function Require-InFixture([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (!$full.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Fixture path escaped the run directory: $full"
    }
    $check = $full
    while ($check -and $check.Length -ge $root.Length) {
        if ((Test-Path -LiteralPath $check) -and ((Get-Item -LiteralPath $check -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected linked fixture path: $check"
        }
        $check = [IO.Path]::GetDirectoryName($check)
    }
    $full
}
function Saved { Get-Content -Raw -LiteralPath $configFile | ConvertFrom-Json }
function Project { @((Saved).BackupConfigs | Where-Object Id -eq $fixture.configId)[0] }
$settings = Saved
if ($settings.GlobalSettings.Language -ne 'zh-CN' -or $settings.GlobalSettings.ThemeIndex -ne 1) { throw 'Seed must select zh-CN and Light before launch.' }
$source = Require-InFixture $fixture.sourcePath
$expectedProject = Project
$folder = @($expectedProject.SourceFolders | Where-Object { [guid]$_.Id -eq [guid]$fixture.sourceId -and [IO.Path]::GetFullPath($_.Path) -eq $source })
if (!$expectedProject -or $expectedProject.ArtifactTransformPolicy.ExperimentalEnabled -or
    $folder.Count -ne 1) {
    throw 'Expected the ordinary, opt-out project and its marked source.'
}
$null = Require-InFixture $expectedProject.DestinationPath
$manual = Require-InFixture $fixture.manualFile
$readme = Require-InFixture (Join-Path $source $fixture.relativePath)
$versionHash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
$installation = Join-Path $data ('FolderRewind/plugins/' + $fixture.pluginId + '/install-state.v1.json')
if (Test-Path -LiteralPath $installation) { throw 'Use an unused fixture with historical versions created before plugin installation.' }
$output = Join-Path $root ('ui-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff'))
$null = New-Item -ItemType Directory -Path $output
$cases = [Collections.Generic.List[string]]::new()
$shots = [Collections.Generic.List[string]]::new()
$workflow = $env:WINAPP_UI_WORKFLOW_ID
$oldData = $env:FOLDERREWIND_TEST_DATA_ROOT
$env:FOLDERREWIND_TEST_DATA_ROOT = $data
$env:WINAPP_UI_WORKFLOW_ID = 'TextRewind-' + [guid]::NewGuid().ToString('N')
$app = $null
$handle = $null
$failure = $null
function Checked([string[]]$Arguments) {
    $result = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed ($LASTEXITCODE): $($Arguments -join ' ') $($result -join ' ')" }
    $result -join "`n"
}
function Ui([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('--on','local','-w',[string]$script:handle)) }
function Wait-Condition([scriptblock]$Check,[string]$Description,[int]$Seconds=30) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $Check)) {
        if ($watch.Elapsed.TotalSeconds -ge $Seconds) { throw "Timed out: $Description" }
        Start-Sleep -Milliseconds 160
    }
}
function Wait-Element([string]$Id,[int]$Milliseconds=30000) { Ui @('wait-for',$Id,'-t',[string]$Milliseconds) | Out-Null }
function Ready([string]$Id) { Ui @('wait-for',$Id,'-p','IsEnabled','--value','True','-t','120000') | Out-Null }
function Click([string]$Id) { Wait-Element $Id; Ui @('invoke',$Id) | Out-Null }
function Select-Item([string]$Id) { Wait-Element $Id; Ui @('invoke',$Id,'--action','select') | Out-Null }
function Value([string]$Id) { (Ui @('get-value',$Id,'--json') | ConvertFrom-Json).text }
function Nodes($Elements) { foreach ($e in $Elements) { if ($null -ne $e) { $e; if ($e.children) { Nodes $e.children } } } }
function Tree([string]$Id) {
    $arguments = @('inspect')
    if ($Id) { $arguments += $Id }
    $reply = Ui ($arguments + @('-d','18','--json')) | ConvertFrom-Json
    if ($reply.windows) { @(Nodes $reply.windows.elements) } else { @(Nodes $reply) }
}
function Text-In([string]$Id,[string]$Text) {
    Wait-Condition { @((Tree $Id) | Where-Object { $_.name -like ('*' + [WildcardPattern]::Escape($Text) + '*') }).Count -gt 0 } "$Id containing $Text"
}
function Shot([string]$Name) {
    $file=Join-Path $output ($Name+'.png')
    Ui @('screenshot','--output',$file) | Out-Null
    if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) { throw "Missing PNG: $file" }
    Ui @('inspect','-d','20','--json') | Set-Content -LiteralPath (Join-Path $output ($Name+'.json')) -Encoding utf8
    $shots.Add($file)
}
function Pass([string]$Name) { $cases.Add($Name); Write-Host "PASS $Name" }
function Launch {
    $script:app = Start-Process -FilePath $candidate -WorkingDirectory (Split-Path $candidate) -PassThru
    Checked @('ui','wait-for','NavView','-a',[string]$app.Id,'--on','local','-t','90000') | Out-Null
    $window = @(Checked @('ui','list-windows','-a',[string]$app.Id,'--on','local','--json') | ConvertFrom-Json |
        Where-Object { $_.hwnd -and $_.className -eq 'WinUIDesktopWin32WindowClass' -and !$_.ownerHwnd })
    if ($window.Count -ne 1 -or [IO.Path]::GetFullPath($app.Path) -ne $candidate) { throw 'Could not verify the isolated Host window.' }
    $script:handle = $window[0].hwnd
}
function Close-App {
    if (!$app -or $app.HasExited) { return }
    [void]$app.CloseMainWindow()
    try { Wait-Element 'SecondaryButton' 4000; Ui @('invoke','SecondaryButton') | Out-Null } catch { if (!$app.HasExited) { throw } }
    if (!$app.WaitForExit(20000)) { throw 'The isolated Host did not exit normally.' }
    $script:handle = $null
}
function Choose-File([string]$Path) {
    Wait-Condition {
        $all = @(Checked @('ui','list-windows','--on','local','--json') | ConvertFrom-Json)
        $script:pickers = @($all | Where-Object { $_.processName -eq 'PickerHost' -and [string]$_.ownerHwnd -eq [string]$handle })
        $script:pickers.Count -eq 1
    } 'file picker owned by the isolated Host'
    $hw = [string]$script:pickers[0].hwnd
    $tree = Checked @('ui','inspect','--on','local','-w',$hw,'-d','10','--json') | ConvertFrom-Json
    $all = @(Nodes $tree.windows.elements)
    $edit = @($all | Where-Object { $_.type -eq 'Edit' -and $_.automationId -in @('1001','1148','1152') })
    $ok = @($all | Where-Object { $_.type -eq 'Button' -and $_.automationId -eq '1' })
    if ($edit.Count -ne 1 -or $ok.Count -ne 1) { throw 'Cannot identify the owned file picker controls.' }
    Checked @('ui','set-value',$edit[0].selector,$Path,'--on','local','-w',$hw) | Out-Null
    Checked @('ui','invoke',$ok[0].selector,'--on','local','-w',$hw) | Out-Null
}
function Plugins {
    Click 'NavHome'; Click 'SettingsItem'; Wait-Element 'SettingsScrollViewer'
    Ui @('scroll','SettingsScrollViewer','--to','top') | Out-Null
    for ($i=0;$i -lt 40;$i++) {
        $entry = @((Tree 'SettingsPluginsExpander') | Where-Object { $_.type -eq 'Button' -and $_.expandState -and !$_.isOffscreen } | Select-Object -First 1)
        if ($entry.Count) {
            if ($entry[0].expandState -eq 'collapsed') { Ui @('invoke',$entry[0].selector) | Out-Null }
            break
        }
        Ui @('scroll','SettingsScrollViewer','--direction','down') | Out-Null
    }
    Wait-Element 'SettingsManualInstallPlugin'
}
function Manager { Click 'NavHome'; Click ('HomeConfigCard_'+$fixture.configId); Wait-Element 'FolderManagerBackupConfig' }
function History {
    Manager; Click ('FolderManagerFolder_'+$folder[0].Id); Click 'FolderManagerOpenHistory'
    Wait-Element 'HistoryVersionList'
}
function Choose-Option([string]$Id,[string]$Pattern) {
    Ui @('invoke',$Id,'--action','expand') | Out-Null
    Wait-Condition {
        $script:options = @()
        foreach ($w in @(Checked @('ui','list-windows','-a',[string]$app.Id,'--on','local','--json') | ConvertFrom-Json)) {
            if (!$w.hwnd) { continue }
            $t = Checked @('ui','inspect','--on','local','-w',[string]$w.hwnd,'-d','18','--json') | ConvertFrom-Json
            foreach($option in @(Nodes $t.windows.elements | Where-Object { $_.type -in @('ListItem','ComboBoxItem') -and !$_.isOffscreen -and $_.name -match $Pattern })) {
                $script:options += @{selector=$option.selector; hwnd=[string]$w.hwnd}
            }
        }
        $script:options.Count -eq 1
    } "option $Pattern for $Id"
    $opt=$script:options[0]
    Checked @('ui','invoke',$opt.selector,'--action','select','--on','local','-w',$opt.hwnd) | Out-Null
}
function Branch([string]$Name) {
    if (!$Name) { return }
    Click 'AdvancedHistoryItem'; Wait-Element 'HistoryBranchFilter'
    if ((Value 'HistoryBranchFilter') -notmatch [regex]::Escape($Name)) { Choose-Option 'HistoryBranchFilter' ([regex]::Escape($Name)) }
}
function Vid($Id) { ([guid]::Parse($Id)).ToString('N') }
function Version-Menu($Id,[string]$Action) {
    $key=Vid $Id
    Click ('HistoryVersionMore_'+$key); Click ('HistoryCompare'+$Action+'_'+$key)
}
function Compare-Pair($B,$A) {
    Version-Menu $B 'Version'; Wait-Element 'HistoryReferenceList'
    Ui @('set-value','HistoryComparisonSearch',(Vid $A)) | Out-Null
    Select-Item ('HistoryReference_'+(Vid $A)); Ready 'HistoryComparisonStart'; Click 'HistoryComparisonStart'
    Wait-Element 'HistoryComparisonFiles' 120000
}
function Tree-Digest {
    $fileRows = Get-ChildItem -LiteralPath $source -Force -Recurse | Sort-Object FullName | ForEach-Object {
        $path=[IO.Path]::GetRelativePath($source,$_.FullName)
        if ($_.PSIsContainer) { $path+'/' } else { $path+' '+(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($fileRows -join "`n"))))
}
function Packs { @(Get-ChildItem -LiteralPath (Join-Path $data 'FolderRewind/history') -Recurse -File -Filter '*.frpack').Count }
function Settings-Backup { Manager; Click 'FolderManagerConfigSettings'; Click 'ConfigSettingsTabBackup'; Wait-Element 'SemanticBackupEnable' }
function Merge-File { Select-Item ('MergeFile_'+(Vid $fixture.sourceId)+'_'+$fixture.relativePath) }
function Pane([string]$Label) { Choose-Option 'MergePreviewPane' ('^'+[regex]::Escape($Label)+'$') }
function Narrow-Comparison {
    # WinApp CLI drives the controls. Size only the verified fixture window for the responsive-layout evidence.
    if (!('TextRewindFixtureWindow' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TextRewindFixtureWindow {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
}
'@
    }
    $window = $app.MainWindowHandle
    $claimed = if ([string]$handle -match '^0x') { [Convert]::ToInt64(([string]$handle).Substring(2),16) } else { [long]$handle }
    if ($window.ToInt64() -ne $claimed) { throw 'The fixture no longer owns the inspected window.' }
    $bounds = [TextRewindFixtureWindow+Rect]::new()
    if (![TextRewindFixtureWindow]::GetWindowRect($window,[ref]$bounds)) { throw 'Cannot read fixture window size.' }
    $width = [int](680 * [TextRewindFixtureWindow]::GetDpiForWindow($window) / 96)
    try {
        if (![TextRewindFixtureWindow]::SetWindowPos($window,[IntPtr]::Zero,0,0,$width,($bounds.Bottom-$bounds.Top),6)) { throw 'Cannot resize the fixture window.' }
        Wait-Element 'HistoryComparisonBackToFiles'
        Shot '03b-compact-file-diff'
        Click 'HistoryComparisonBackToFiles'; Wait-Element 'HistoryComparisonFiles'
        Shot '03c-compact-file-list'
    } finally {
        [void][TextRewindFixtureWindow]::SetWindowPos($window,[IntPtr]::Zero,0,0,($bounds.Right-$bounds.Left),($bounds.Bottom-$bounds.Top),6)
    }
}
function Candidate([string]$Expected) {
    Pane '合并结果预览'; Wait-Element 'MergeCandidateContent'
    Wait-Condition { (Value 'MergeCandidateContent').Contains($Expected) } 'candidate content built from the current resolution' 90
}
try {
    Launch
    Plugins
    Click 'SettingsManualInstallPlugin'; Choose-File $package; Wait-Element 'PrimaryButton'
    Shot '01-install-confirmation'
    Click 'PrimaryButton'
    Wait-Element ('SettingsPluginEnabled_'+$fixture.pluginId)
    Wait-Condition {
        if (!(Test-Path -LiteralPath $installation)) { return $false }
        $state = Get-Content -Raw -LiteralPath $installation | ConvertFrom-Json
        @($state.versions | Where-Object { $_.version -eq $state.currentVersion -and $_.sha256 -eq $versionHash }).Count -eq 1
    } 'exact local package installed'
    $enabled='SettingsPluginEnabled_'+$fixture.pluginId
    if ((Value $enabled) -ne 'On') { Ui @('invoke',$enabled,'--action','toggle-on') | Out-Null }
    Ui @('wait-for',$enabled,'--value','On','-t','30000') | Out-Null
    Pass 'Installed and enabled the exact package from the owned Windows file picker'

    $initialTree = Tree-Digest; $initialPacks = Packs
    History; Branch $fixture.selectedBranchName
    Compare-Pair $fixture.selectedVersionId $fixture.referenceVersionId
    Shot '02-cross-branch-file-list'
    Select-Item ('HistoryFile_'+$fixture.relativePath)
    Text-In 'HistoryComparisonLeftDiff' $fixture.expectedOldLine
    Text-In 'HistoryComparisonRightDiff' $fixture.expectedNewLine
    Shot '03-line-differences'
    Narrow-Comparison
    Select-Item 'HistoryFile_settings.json'
    $fieldText = if ($fixture.jsonPointer) { $fixture.jsonPointer } else { '/' }
    Click 'HistoryComparisonFields'
    Wait-Condition { (Value 'HistoryComparisonFieldDetails').Contains($fieldText) } 'JSON field location'
    Shot '04-json-fields'
    Select-Item 'HistoryFile_format.txt'
    Text-In 'HistoryComparisonLeftFormat' 'BOM'
    Text-In 'HistoryComparisonRightFormat' 'BOM'
    $leftFormat = @((Tree 'HistoryComparisonLeftFormat') | ForEach-Object name) -join ' '
    $rightFormat = @((Tree 'HistoryComparisonRightFormat') | ForEach-Object name) -join ' '
    if ($leftFormat -eq $rightFormat) { throw 'Format-only change did not distinguish the two sides.' }
    Shot '05-text-format'
    Select-Item 'HistoryFile_binary.dat'
    Text-In 'HistoryComparisonFileStatus' '仅显示文件变化'
    Click 'HistoryComparisonBack'
    if ($fixture.rangeComparedVersionId) {
        Branch $fixture.rangeBranchName
        Compare-Pair $fixture.rangeComparedVersionId $fixture.rangeReferenceVersionId
        Text-In 'HistoryFile_notes.txt' '删除'
        Text-In 'HistoryFile_logs/a.txt' '未覆盖'
        Shot '06-coverage'; Click 'HistoryComparisonBack'
        if ($fixture.unknownVersionId) {
            # Choosing the known version as B makes the older, unverified inventory the reference A.
            Compare-Pair $fixture.rangeReferenceVersionId $fixture.unknownVersionId
            Text-In 'HistoryFile_notes.txt' '范围未知'
            Shot '07-unknown-coverage'; Click 'HistoryComparisonBack'
        }
    }
    Branch $fixture.mergeVersionBranchName
    Version-Menu $fixture.mergeVersionId 'Parent'; Wait-Element 'HistoryReferenceList'
    $parents=@((Tree 'HistoryReferenceList') | Where-Object { $_.automationId -like 'HistoryReference_*' })
    if ($parents.Count -ne 2) { throw 'The merge did not offer both direct parents.' }
    Shot '08-two-parents'
    Select-Item ('HistoryReference_'+(Vid $fixture.otherParentVersionId)); Click 'HistoryComparisonStart'
    Wait-Element 'HistoryComparisonFiles' 120000; Click 'HistoryComparisonBack'
    if ((Tree-Digest) -ne $initialTree -or (Packs) -ne $initialPacks) { throw 'Browsing changed source bytes or committed history.' }
    Pass 'Compared pre-installation cross-branch history, formats, JSON, file-only data and both parents read-only'

    Branch $fixture.sourceBranchName
    Click 'HistoryBranchMoreActions'; Click 'HistoryBranchMerge'; Ready 'MergeWorkspace_Analyze'
    Choose-Option 'Merge_Method' '文本与 JSON'
    Click 'MergeWorkspace_Analyze'; Wait-Element 'MergeChangeList' 120000; Merge-File
    Pane '冲突与字段位置'; Wait-Element 'MergeConflictRanges'
    Wait-Condition { @((Tree 'MergeConflictRanges') | Where-Object type -eq 'ListItem').Count -ge 2 } 'two conflicts in the file'
    Shot '09-conflict-locations'
    Pane '共同基点'; Wait-Element 'MergeBaseContent'; Shot '10-common-base'
    Pane '比较双方'; Ready 'MergeAdoptOurs'; Click 'MergeAdoptOurs'
    Candidate $fixture.oursOnlyLine
    if (!(Value 'MergeCandidateContent').Contains($fixture.theirsOnlyLine)) { throw 'Taking target conflicts lost an independent source edit.' }
    if ($fixture.expectedOursFile) {
        $expected = [IO.File]::ReadAllText((Require-InFixture $fixture.expectedOursFile)).Replace("`r`n","`n")
        if (!(Value 'MergeCandidateContent').Replace("`r`n","`n").EndsWith($expected)) { throw 'Candidate differs from expected target-conflict composition.' }
    }
    Shot '11-target-conflict-candidate'
    Pane '比较双方'; Click 'MergeAdoptTheirs'; Candidate $fixture.theirsOnlyLine
    if (!(Value 'MergeCandidateContent').Contains($fixture.oursOnlyLine)) { throw 'Taking source conflicts lost an independent target edit.' }
    if ($fixture.expectedTheirsFile) {
        $expected = [IO.File]::ReadAllText((Require-InFixture $fixture.expectedTheirsFile)).Replace("`r`n","`n")
        if (!(Value 'MergeCandidateContent').Replace("`r`n","`n").EndsWith($expected)) { throw 'Candidate differs from expected source-conflict composition.' }
    }
    Shot '12-source-conflict-candidate'
    Click 'MergeWorkspace_ImportAction'; Choose-File $manual
    $manualText=[IO.File]::ReadAllText($manual).Replace("`r`n","`n")
    Wait-Condition { (Value 'MergeCandidateContent').Replace("`r`n","`n").EndsWith($manualText) } 'manual file candidate' 90
    Shot '13-manual-result'
    Close-App; Launch; History; Branch $fixture.sourceBranchName
    Click 'HistoryBranchMoreActions'; Click 'HistoryBranchMerge'; Wait-Element 'MergeChangeList'; Merge-File
    Candidate ($manualText.Split("`n")[0])
    if (!(Value 'MergeCandidateContent').Replace("`r`n","`n").EndsWith($manualText)) { throw 'Manual resolution did not survive restart.' }
    Ready 'MergeWorkspace_Generate'; Click 'MergeWorkspace_Generate'; Ready 'MergeWorkspace_ApplyReviewed'
    Shot '14-reviewed-changes'; Click 'MergeWorkspace_ApplyReviewed'; Wait-Element 'MergeWorkspace_ReturnHistory' 120000
    if ((Get-FileHash -LiteralPath $readme).Hash -ne (Get-FileHash -LiteralPath $manual).Hash) { throw 'Committed bytes differ from the imported file.' }
    if ($fixture.expectedJson) {
        $jsonHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fixture.expectedJson)))
        if ((Get-FileHash -LiteralPath (Join-Path $source 'settings.json')).Hash -ne $jsonHash) { throw 'Committed JSON differs from the expected lossless composition.' }
    }
    Shot '15-committed'
    Pass 'Reviewed conflicting and independent edits, reopened persisted Manual, and verified committed bytes'

    Settings-Backup
    if ((Value 'SemanticBackupEnable') -ne 'Off') { throw 'Storage was implicitly enabled.' }
    Ui @('invoke','SemanticBackupEnable','--action','toggle-on') | Out-Null
    Ui @('invoke','SemanticBackupFallback','--action','toggle-off') | Out-Null
    Click 'ProjectSettingsSave'
    Wait-Condition { $p=(Project).ArtifactTransformPolicy; $p.ExperimentalEnabled -and $p.Transformer.PluginId -eq $fixture.pluginId -and $p.FailureBehavior -eq 1 } 'persisted required TextRewind transformer'
    Shot '16-opt-in-storage'
    $before = Packs; Ready 'SemanticCheckpointCreate'; Click 'SemanticCheckpointCreate'
    Wait-Condition { (Packs) -gt $before } 'self-contained checkpoint on unchanged data' 120
    Text-In 'SemanticCheckpointStatus' '检查点已创建'; Shot '17-checkpoint'
    Manager
    $marker=Require-InFixture (Join-Path $source 'textrewind-acceptance-change.txt')
    if (Test-Path -LiteralPath $marker) { throw 'Incremental sentinel must start absent.' }
    [IO.File]::WriteAllText($marker,'incremental TextRewind capture')
    $expectedTree=Tree-Digest; $before=Packs; Click 'FolderManagerBackupConfig'
    Wait-Condition { (Packs) -gt $before } 'incremental capture' 120
    Ready 'FolderManagerBackupConfig'
    $extra=Require-InFixture (Join-Path $source 'textrewind-acceptance-extra.txt')
    if (Test-Path -LiteralPath $extra) { throw 'Unexpected pre-existing restore sentinel.' }
    [IO.File]::WriteAllText($extra,'remove during clean restore')
    [IO.File]::WriteAllText($marker,'modified after capture')
    History
    $restore=@((Tree) | Where-Object { $_.automationId -like 'HistoryVersionRestore_*' -and !$_.isOffscreen } | Select-Object -First 1)
    if ($restore.Count -ne 1) { throw 'Latest history restore is unavailable.' }
    Click $restore[0].automationId; Wait-Element 'PrimaryButton'; Shot '18-storage-restore'; Click 'PrimaryButton'
    Wait-Condition { !(Test-Path -LiteralPath $extra) -and (Tree-Digest) -eq $expectedTree } 'byte-exact clean restore' 120
    Settings-Backup; Ui @('invoke','SemanticBackupEnable','--action','toggle-off') | Out-Null; Click 'ProjectSettingsSave'
    Wait-Condition { !(Project).ArtifactTransformPolicy.ExperimentalEnabled } 'storage opt-out persisted'
    Close-App; Launch; Settings-Backup
    if ((Value 'SemanticBackupEnable') -ne 'Off' -or (Tree-Digest) -ne $expectedTree) { throw 'Storage state or restored content changed on restart.' }
    Shot '19-reopened-storage-off'
    Pass 'Explicitly opted in, forced checkpoint, captured changes, restored exact tree, opted out and reopened'
} catch {
    $failure=$_.Exception.Message
    if ($handle -and $app -and !$app.HasExited) { try { Shot 'failed-step' } catch { Write-Warning $_ } }
} finally {
    try { Close-App } catch { if (!$failure) { $failure=$_.Exception.Message } }
    & winapp ui yield --on local | Out-Null
    $env:WINAPP_UI_WORKFLOW_ID=$workflow
    $env:FOLDERREWIND_TEST_DATA_ROOT=$oldData
    [ordered]@{status=if ($failure){'FAIL'}else{'PASS'};failure=$failure;language='zh-CN';theme='Light';
        candidate=$candidate;candidateSha256=(Get-FileHash -LiteralPath $candidate).Hash;plugin=$package;pluginSha256=$versionHash;
        candidateDllSha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path $candidate) 'FolderRewind.dll')).Hash;
        assertions=@($cases.ToArray());screenshots=@($shots.ToArray());visualReview='pending'} |
        ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
}
if ($failure) { throw $failure }
Write-Host "Evidence: $output"
