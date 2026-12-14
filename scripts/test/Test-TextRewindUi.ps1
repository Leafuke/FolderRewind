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
function Visible([string]$Id) { @((Tree) | Where-Object { $_.automationId -eq $Id -and !$_.isOffscreen }).Count -gt 0 }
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
    Click 'SettingsOpenPluginStore'
    Wait-Element 'SettingsManualInstallPlugin'
}
function Manager { Click 'NavHome'; Click ('HomeConfigCard_'+$fixture.configId); Wait-Element 'FolderManagerBackupConfig' }
function Open-TextHistory {
    Manager; Click ('FolderManagerFolder_'+$folder[0].Id); Click 'FolderManagerOpenHistory'
    Wait-Element 'HistoryVersionList'
}
function Choose-Option([string]$Id,[string]$Pattern) {
    Ui @('invoke',$Id,'--action','expand') | Out-Null
    Wait-Condition {
        # An expanded WinUI ComboBox already contributes its popup children to this window's UIA tree.
        $script:options = @((Tree) | Where-Object { $_.className -eq 'ComboBoxItem' -and !$_.isOffscreen -and $_.name -match $Pattern })
        $script:options.Count -eq 1
    } "option $Pattern for $Id"
    Select-Item $script:options[0].selector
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
function Known-Packs {
    $known=@{}
    foreach ($p in Get-ChildItem -LiteralPath (Join-Path $data 'FolderRewind/history') -Recurse -File -Filter '*.frpack') { $known[$p.FullName]=$true }
    $known
}
function Native-Capture($Known,[string]$Type) {
    $found = @(foreach ($p in Get-ChildItem -LiteralPath (Join-Path $data 'FolderRewind/history') -Recurse -File -Filter '*.frpack') {
        if ($Known.ContainsKey($p.FullName)) { continue }
        $facts=(Get-Content -Raw -LiteralPath $p.FullName | ConvertFrom-Json).objects
        foreach ($rep in @($facts | Where-Object { $_.kind -eq 'versionRepresentation' -and $_.payload.kind -eq 3 -and
            $_.payload.representationSpecificMetadata.pluginId -eq $fixture.pluginId })) {
            $version=$rep.payload.versionId
            $sizes=@($facts | Where-Object { $_.kind -eq 'versionMetadataSnapshot' -and $_.payload.versionId -eq $version -and
                $_.payload.schemaId -eq 'backup-size' -and $_.payload.payload.backupType -eq $Type })
            if ($sizes.Count -eq 1) {
                [pscustomobject]@{version=$version;representation=$rep.id;artifact=$rep.payload.representationSpecificMetadata.artifactRootId;
                    backupType=$Type;pack=$p.Name;bytes=$sizes[0].payload.payload.addedStoredBytes}
            }
        }
    })
    if ($found.Count -ne 1 -or !$found[0].artifact) { throw "Expected one committed $Type representation from $($fixture.pluginId)." }
    $found[0]
}
function Settings-Backup { Manager; Click 'FolderManagerConfigSettings'; Click 'ConfigSettingsTabBackup'; Wait-Element 'SemanticBackupEnable' }
function Merge-File([string]$Path=$fixture.relativePath) { Select-Item ('MergeFile_'+(Vid $fixture.sourceId)+'_'+$Path) }
function Show-UnitEditor {
    if (Visible 'MergeUnitCandidateContent') { Ready 'MergeUnitPreviewToggle'; Click 'MergeUnitPreviewToggle' }
    Wait-Element 'MergeUnitPicker'
}
function Show-UnitResult {
    Ready 'MergeUnitExport'
    if (!(Visible 'MergeUnitCandidateContent')) { Click 'MergeUnitPreviewToggle' }
    Wait-Element 'MergeUnitCandidateContent'
}
function Unit-Choice([string]$Title) {
    Show-UnitEditor
    Wait-Condition { (Value 'MergeUnitPicker').Length -gt 0 } 'populated file decisions'
    if ((Value 'MergeUnitPicker') -notmatch ('^'+[regex]::Escape($Title)+' ·')) {
        Choose-Option 'MergeUnitPicker' ('^'+[regex]::Escape($Title)+' ·')
    }
}
function File-Action([string]$Action) {
    Click 'MergeUnitFileMenu'; Ready $Action; Click $Action
}
function Assert-Candidate([string]$Expected) {
    Show-UnitResult
    Wait-Condition { (Normalize-Lines (Value 'MergeUnitCandidateContent')).EndsWith((Normalize-Lines $Expected)) } 'exact current candidate preview' 90
    Ready 'MergeUnitExport'
}
function Assert-Pending([int]$Remaining) {
    Text-In 'MergeUnitPending' "还有 ${Remaining} 项待决定"
    Ready 'MergeUnitPicker'; Ready 'MergeUnitUseOurs'; Ready 'MergeUnitUseTheirs'; Ready 'MergeUnitUseBase'
    if (Visible 'MergeUnitCandidateContent') { throw 'A partial file displayed a content pane for an unavailable candidate.' }
    Ui @('wait-for','MergeUnitPreviewToggle','-p','IsEnabled','--value','False') | Out-Null
    Ui @('wait-for','MergeUnitExport','-p','IsEnabled','--value','False') | Out-Null
    Ui @('wait-for','MergeWorkspace_Generate','-p','IsEnabled','--value','False') | Out-Null
}
function Narrow-Comparison([switch]$Merge,[switch]$Editor) {
    # WinApp CLI drives the controls. Size only the verified fixture window for the responsive-layout evidence.
    if (!('TextRewindFixtureWindow' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TextRewindFixtureWindow {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int command);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
}
'@
    }
    $window = $app.MainWindowHandle
    $claimed = if ([string]$handle -match '^0x') { [Convert]::ToInt64(([string]$handle).Substring(2),16) } else { [long]$handle }
    if ($window.ToInt64() -ne $claimed) { throw 'The fixture no longer owns the inspected window.' }
    $awareness = [TextRewindFixtureWindow]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    $maximized = [TextRewindFixtureWindow]::IsZoomed($window)
    $bounds = [TextRewindFixtureWindow+Rect]::new()
    try {
        if ($maximized) { [void][TextRewindFixtureWindow]::ShowWindow($window,9) }
        if (![TextRewindFixtureWindow]::GetWindowRect($window,[ref]$bounds)) { throw 'Cannot read fixture window size.' }
        $dpi = [TextRewindFixtureWindow]::GetDpiForWindow($window)
        $width = [int](650 * $dpi / 96)
        if (![TextRewindFixtureWindow]::SetWindowPos($window,[IntPtr]::Zero,0,0,$width,($bounds.Bottom-$bounds.Top),6)) { throw 'Cannot resize the fixture window.' }
        $client=[TextRewindFixtureWindow+Rect]::new()
        [void][TextRewindFixtureWindow]::GetClientRect($window,[ref]$client)
        $dimensionsFile=if($Editor){'compact-items-size.json'}elseif($Merge){'compact-merge-size.json'}else{'compact-size.json'}
        @{dpi=$dpi;clientWidth=$client.Right;clientDipWidth=($client.Right * 96 / $dpi);maximized=$maximized} |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output $dimensionsFile) -Encoding utf8
        if ($Merge) {
            $content=if($Editor){'MergeUnitPicker'}else{'MergeUnitCandidateContent'}
            Wait-Condition { (Visible 'BackToFiles') -or ((Visible 'MergeChangeList') -and !(Visible $content)) } 'compact merge layout'
            if (!(Visible 'BackToFiles')) {
                $id='MergeFile_'+(Vid $fixture.sourceId)+'_'+$fixture.relativePath
                Ui @('focus',$id) | Out-Null
                Ui @('send-keys','enter','--via','send-input') | Out-Null
            }
            Wait-Element 'BackToFiles'; Wait-Element $content
            if ($Editor) {
                Shot '09b-compact-item'
                Ui @('scroll-into-view','MergeUnitUseTheirs') | Out-Null
                Shot '09c-compact-source-choice'
            } else {
                Wait-Condition { (Normalize-Lines (Value 'MergeUnitCandidateContent')).EndsWith($manualText) } 'compact complete manual preview'
                Shot '13a-compact-merge-candidate'
            }
        } else {
            Wait-Element 'HistoryComparisonBackToFiles'
            Shot '03b-compact-file-diff'
            Click 'HistoryComparisonBackToFiles'; Wait-Element 'HistoryComparisonFiles'
            Shot '03c-compact-file-list'
        }
    } catch {
        Shot 'compact-failure'
        throw
    } finally {
        if ($bounds.Right -gt $bounds.Left) {
            [void][TextRewindFixtureWindow]::SetWindowPos($window,[IntPtr]::Zero,0,0,($bounds.Right-$bounds.Left),($bounds.Bottom-$bounds.Top),6)
        }
        if ($maximized) { [void][TextRewindFixtureWindow]::ShowWindow($window,3) }
        if ($awareness -ne [IntPtr]::Zero) { [void][TextRewindFixtureWindow]::SetThreadDpiAwarenessContext($awareness) }
    }
}
function Normalize-Lines([string]$Text) { $Text.Replace("`r`n", "`n").Replace("`r", "`n") }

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
    Open-TextHistory; Branch $fixture.selectedBranchName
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
    $priorPacks=Packs; $beforeDecisions=Tree-Digest
    $savedRow='MergeFile_'+(Vid $fixture.sourceId)+'_'+$fixture.relativePath
    if (@((Tree 'MergeChangeList') | Where-Object automationId -eq $savedRow).Count -ne 1) { throw 'Expected a single file row for multiple text decisions.' }
    $mixedText=Normalize-Lines ([IO.File]::ReadAllText((Require-InFixture $fixture.expectedMixedFile)))
    Unit-Choice '行 4'
    Wait-Condition { (Value 'MergeUnitOursValue') -eq $fixture.expectedOldLine -and (Value 'MergeUnitTheirsValue') -eq $fixture.expectedNewLine -and (Value 'MergeUnitBaseValue') -eq 'tool setup' } 'first conflict shows the three fixed ranges'
    Shot '09-three-way-item'
    Narrow-Comparison -Merge -Editor
    Ready 'MergeUnitUseOurs'; Click 'MergeUnitUseOurs'; Text-In 'MergeFileProgress' '1 / 2'
    Assert-Pending 1; Shot '10-partial-no-export'
    Unit-Choice '行 7'; Ready 'MergeUnitUseTheirs'; Click 'MergeUnitUseTheirs'
    Assert-Candidate $mixedText; Shot '11-mixed-text'
    File-Action 'MergeUnitsAllOurs'; Assert-Candidate ([IO.File]::ReadAllText((Require-InFixture $fixture.expectedOursFile)))
    Unit-Choice '行 7'; Ready 'MergeUnitClear'; Click 'MergeUnitClear'; Assert-Pending 1
    if ((Packs) -ne $priorPacks -or (Tree-Digest) -ne $beforeDecisions) { throw 'Changing partial decisions modified live content or published history.' }
    Unit-Choice '行 7'; Click 'MergeUnitUseTheirs'; Assert-Candidate $mixedText
    File-Action 'MergeUnitsImport'; Choose-File $manual
    $manualText=Normalize-Lines ([IO.File]::ReadAllText($manual))
    Wait-Condition { (Normalize-Lines (Value 'MergeUnitCandidateContent')).EndsWith($manualText) } 'whole-file import overrides all units' 90
    Shot '12-file-override'
    Narrow-Comparison -Merge
    Close-App; Launch; Open-TextHistory; Branch $fixture.sourceBranchName
    Click 'HistoryBranchMoreActions'; Click 'HistoryBranchMerge'
    $savedRow = 'MergeFile_'+(Vid $fixture.sourceId)+'_'+$fixture.relativePath
    if (!(Visible $savedRow)) {
        Click 'MergeWorkspace_TaskMenu'; Ready 'SessionPicker'
        try { Choose-Option 'SessionPicker' ([regex]::Escape($fixture.sourceBranchName)+'\s*→') }
        catch {
            # Selecting a session can replace the popup peer during UIA Select. Accept only the expected real row.
            $selectFailure=$_
            try { Wait-Condition { Visible $savedRow } 'reopened saved session' 10 } catch { throw $selectFailure }
        }
        if (Visible 'SessionPicker') { Ui @('send-keys','escape','--via','send-input') | Out-Null }
    }
    Wait-Element 'MergeChangeList'; Merge-File
    Assert-Candidate $manualText
    File-Action 'MergeUnitsRevoke'; Assert-Candidate $mixedText; Shot '13-restored-mixed-decisions'
    Merge-File $fixture.jsonConflictPath
    Unit-Choice $fixture.jsonConflictPointer
    Wait-Condition { (Value 'MergeUnitBaseValue') -eq '["core"]' -and (Value 'MergeUnitOursValue') -eq '["core","spell"]' -and (Value 'MergeUnitTheirsValue') -eq '["core","sync"]' } 'JSON arrays shown without unrelated fields'
    Click 'MergeUnitUseOurs'; Assert-Pending 1
    Unit-Choice $fixture.secondJsonPointer
    Wait-Condition { (Value 'MergeUnitOursValue') -eq '"dark"' -and (Value 'MergeUnitTheirsValue') -eq '"auto"' } 'nested JSON field on each side'
    Shot '13b-json-field'; Click 'MergeUnitUseTheirs'
    Assert-Candidate $fixture.expectedConflictJson; Shot '13c-json-mixed'
    Merge-File $fixture.formatPath
    Unit-Choice '行 1'; Click 'MergeUnitUseTheirs'
    Unit-Choice '编码与 BOM'
    Wait-Condition { (Value 'MergeUnitOursValue').Contains('有 BOM') -and (Value 'MergeUnitBaseValue').Contains('无 BOM') -and (Value 'MergeUnitTheirsValue').Contains('UTF-16') } 'encoding and BOM are independently presented'
    Shot '13d-encoding'; Click 'MergeUnitUseOurs'
    Unit-Choice '行尾格式'
    Wait-Condition { (Value 'MergeUnitBaseValue') -eq 'LF' -and (Value 'MergeUnitOursValue') -eq 'CRLF' -and (Value 'MergeUnitTheirsValue') -eq 'CR' } 'line endings of all three sides'
    Click 'MergeUnitUseBase'
    Unit-Choice '文件末尾换行'; Click 'MergeUnitUseOurs'
    Assert-Candidate ([IO.File]::ReadAllText((Require-InFixture $fixture.expectedFormatFile))); Shot '13e-format-candidate'
    Merge-File $fixture.fallbackPath
    Unit-Choice '完整文件'; Click 'MergeUnitUseBase'; Assert-Candidate "name: base`n"
    File-Action 'MergeUnitsImport'; Choose-File (Require-InFixture $fixture.manualConfigFile)
    Assert-Candidate ([IO.File]::ReadAllText((Require-InFixture $fixture.manualConfigFile)))
    Pass 'Mixed line and JSON decisions, verified independent format choices, group override/reopen/revoke and partial-state guards'
    Ready 'MergeWorkspace_Generate'; Click 'MergeWorkspace_Generate'; Ready 'MergeWorkspace_ApplyReviewed'
    Text-In 'MergeReviewedValidation' '文件清单和内容摘要已通过校验'
    $beforeMerge=Known-Packs
    Shot '14-reviewed-changes'; Click 'MergeWorkspace_ApplyReviewed'; Wait-Element 'MergeWorkspace_ReturnHistory' 120000
    foreach ($pair in @(@($readme,$fixture.expectedMixedFile), @((Join-Path $source $fixture.formatPath),$fixture.expectedFormatFile), @((Join-Path $source $fixture.fallbackPath),$fixture.manualConfigFile))) {
        if ((Get-FileHash -LiteralPath $pair[0]).Hash -ne (Get-FileHash -LiteralPath (Require-InFixture $pair[1])).Hash) { throw "Committed bytes differ from candidate: $($pair[0])" }
    }
    if ($fixture.expectedJson) {
        $jsonHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fixture.expectedJson)))
        if ((Get-FileHash -LiteralPath (Join-Path $source 'settings.json')).Hash -ne $jsonHash) { throw 'Committed JSON differs from the expected lossless composition.' }
    }
    if ($fixture.jsonConflictPath) {
        $jsonHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fixture.expectedConflictJson)))
        if ((Get-FileHash -LiteralPath (Join-Path $source $fixture.jsonConflictPath)).Hash -ne $jsonHash) { throw 'Committed JSON array resolution differs from its reviewed candidate.' }
    }
    Shot '15-committed'
    $committed=@(foreach ($p in Get-ChildItem -LiteralPath (Join-Path $data 'FolderRewind/history') -Recurse -File -Filter '*.frpack') {
        if (!$beforeMerge.ContainsKey($p.FullName)) {
            (Get-Content -Raw -LiteralPath $p.FullName | ConvertFrom-Json).objects |
                Where-Object { $_.kind -eq 'sourceVersion' -and $_.payload.creationKind -eq 1 -and
                    [guid]$_.payload.sourceId -eq [guid]$fixture.sourceId } | ForEach-Object { $_.payload }
        }
    })
    if ($committed.Count -ne 1 -or $committed[0].parentVersionIds -notcontains $fixture.referenceVersionId -or
        $committed[0].parentVersionIds -notcontains $fixture.selectedVersionId) { throw 'The committed version is not the merge of the selected tips.' }
    Click 'MergeWorkspace_ReturnHistory'; Branch $fixture.mergeVersionBranchName
    Version-Menu $committed[0].versionId 'Parent'; Select-Item ('HistoryReference_'+(Vid $fixture.referenceVersionId))
    Click 'HistoryComparisonStart'; Wait-Element 'HistoryComparisonFiles' 120000; Select-Item ('HistoryFile_'+$fixture.relativePath)
    Text-In 'HistoryComparisonRightDiff' 'tool start --safe'
    Shot '15b-read-committed-history'
    if ($fixture.jsonConflictPath) {
        Select-Item ('HistoryFile_'+$fixture.jsonConflictPath)
        Text-In 'HistoryComparisonRightDiff' $fixture.expectedConflictJson.TrimEnd()
        Shot '15c-read-committed-json'
    }
    Pass 'Read committed mixed results from the new two-parent history version'

    Settings-Backup
    if ((Value 'SemanticBackupEnable') -ne 'Off') { throw 'Storage was implicitly enabled.' }
    Ui @('invoke','SemanticBackupEnable','--action','toggle-on') | Out-Null
    Ui @('invoke','SemanticBackupFallback','--action','toggle-off') | Out-Null
    Click 'ProjectSettingsSave'
    Wait-Condition { $p=(Project).ArtifactTransformPolicy; $p.ExperimentalEnabled -and $p.Transformer.PluginId -eq $fixture.pluginId -and $p.FailureBehavior -eq 1 } 'persisted required TextRewind transformer'
    Shot '16-opt-in-storage'
    $checkpointTree=Tree-Digest; $known=Known-Packs
    Ready 'SemanticCheckpointCreate'; Click 'SemanticCheckpointCreate'
    Wait-Condition { (Packs) -gt $known.Count } 'self-contained checkpoint on unchanged data' 120
    Text-In 'SemanticCheckpointStatus' '检查点已创建'; Shot '17-checkpoint'
    $checkpoint = Native-Capture $known 'SemanticFull'
    Manager
    $marker=Require-InFixture (Join-Path $source 'textrewind-acceptance-change.txt')
    if (Test-Path -LiteralPath $marker) { throw 'Incremental sentinel must start absent.' }
    [IO.File]::WriteAllText($marker,'incremental TextRewind capture')
    $expectedTree=Tree-Digest; $known=Known-Packs; Click 'FolderManagerBackupConfig'
    Wait-Condition { (Packs) -gt $known.Count } 'incremental capture' 120
    Ready 'FolderManagerBackupConfig'
    $increment=Native-Capture $known 'SemanticSmart'
    @($checkpoint,$increment) | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'storage-representations.json') -Encoding utf8
    $extra=Require-InFixture (Join-Path $source 'textrewind-acceptance-extra.txt')
    if (Test-Path -LiteralPath $extra) { throw 'Unexpected pre-existing restore sentinel.' }
    [IO.File]::WriteAllText($extra,'remove during clean restore')
    [IO.File]::WriteAllText($marker,'modified after capture')
    Open-TextHistory
    Click ('HistoryVersionRestore_'+(Vid $increment.version)); Wait-Element 'PrimaryButton'; Shot '18-storage-restore'; Click 'PrimaryButton'
    Wait-Condition { !(Test-Path -LiteralPath $extra) -and (Tree-Digest) -eq $expectedTree } 'byte-exact clean restore' 120
    Ready ('HistoryVersionRestore_'+(Vid $checkpoint.version))
    Click ('HistoryVersionRestore_'+(Vid $checkpoint.version)); Wait-Element 'PrimaryButton'; Shot '18b-checkpoint-restore'; Click 'PrimaryButton'
    Wait-Condition { !(Test-Path -LiteralPath $marker) -and (Tree-Digest) -eq $checkpointTree } 'byte-exact independent checkpoint restore' 120
    Settings-Backup; Ui @('invoke','SemanticBackupEnable','--action','toggle-off') | Out-Null; Click 'ProjectSettingsSave'
    Wait-Condition { !(Project).ArtifactTransformPolicy.ExperimentalEnabled } 'storage opt-out persisted'
    Close-App; Launch; Settings-Backup
    if ((Value 'SemanticBackupEnable') -ne 'Off' -or (Tree-Digest) -ne $checkpointTree) { throw 'Storage state or checkpoint restoration changed on restart.' }
    Shot '19-reopened-storage-off'
    Pass 'Verified persisted SemanticFull and SemanticSmart identities, restored both exact trees, opted out and reopened'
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
