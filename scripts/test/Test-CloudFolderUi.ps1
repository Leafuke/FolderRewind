param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$FixtureRoot,
    [Parameter(Mandatory)][string]$CandidatePath,
    [Parameter(Mandatory)][string]$SourceId,
    [ValidateSet('Menus','Settings','Transfer')][string]$Phase = 'Menus'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = [IO.Path]::GetFullPath($FixtureRoot).TrimEnd('\')
$candidate = [IO.Path]::GetFullPath($CandidatePath)
if (!(Test-Path -LiteralPath (Join-Path $root 'acceptance-owner') -PathType Leaf)) { throw 'Unmarked fixture.' }
if (![string]::Equals((Get-Process -Id $AppPid).Path, $candidate, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected process.' }
$configPath = Join-Path $root 'appdata/FolderRewind/config.json'
$config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
$sources = @($config.BackupConfigs | ForEach-Object { $_.SourceFolders } | Where-Object Id -eq $SourceId)
if ($sources.Count -eq 0 -or @($sources | Where-Object { !$_.Path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) }).Count) { throw 'Source is outside the marked fixture.' }
$evidence = Join-Path $root 'evidence'
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' '): $($output -join ' ')" }
    return $output
}
$windows = (Checked @('ui','list-windows','--on','local','-a',"$AppPid",'--json')) -join "`n" | ConvertFrom-Json
$main = @($windows | Where-Object { $_.className -eq 'WinUIDesktopWin32WindowClass' })
if ($main.Count -ne 1) { throw 'Expected one fixture window.' }
$hwnd = [string]$main[0].hwnd
function Ui([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('--on','local','-w',$hwnd)) }
$result = @{ phase=$Phase; status='FAIL'; pid=$AppPid; candidate=$candidate }
try {
    Ui @('invoke','NavHome') | Out-Null
    Ui @('invoke','NavManager') | Out-Null
    Ui @('wait-for',"FolderManagerMoreActions_$SourceId",'-t','15000') | Out-Null
    if ($Phase -eq 'Menus') {
        Ui @('invoke','ProjectOnboardingActions') | Out-Null
        foreach ($id in @('ManagerUploadCurrentFolder','ManagerDownloadCurrentFolder')) { Ui @('wait-for',$id,'-t','3000') | Out-Null }
        Ui @('screenshot','--output',(Join-Path $evidence 'project-menu.png')) | Out-Null
        Ui @('send-keys','esc','--via','send-input') | Out-Null
        Ui @('invoke',"FolderManagerMoreActions_$SourceId") | Out-Null
        foreach ($id in @("SourceUploadFolder_$SourceId","SourceDownloadFolder_$SourceId")) { Ui @('wait-for',$id,'-t','3000') | Out-Null }
        Ui @('screenshot','--output',(Join-Path $evidence 'source-menu-automated.png')) | Out-Null
        Ui @('send-keys','esc','--via','send-input') | Out-Null
    } elseif ($Phase -eq 'Settings') {
        Ui @('invoke','FolderManagerConfigSettings') | Out-Null
        Ui @('invoke','ConfigSettingsTabCloud') | Out-Null
        $before = ((Ui @('get-value','ProjectCloudFolderDirectory','--json')) -join "`n" | ConvertFrom-Json).text
        Ui @('set-value','ProjectCloudFolderDirectory','fixture-cancel') | Out-Null
        Ui @('invoke','ProjectSettingsCancel') | Out-Null
        Ui @('invoke','FolderManagerConfigSettings') | Out-Null
        Ui @('invoke','ConfigSettingsTabCloud') | Out-Null
        $after = ((Ui @('get-value','ProjectCloudFolderDirectory','--json')) -join "`n" | ConvertFrom-Json).text
        if ($after -cne $before) { throw 'Cancel changed the stored directory.' }
        $savedDirectory = 'fixture-saved-' + [guid]::NewGuid().ToString('N').Substring(0,8)
        Ui @('set-value','ProjectCloudFolderDirectory',$savedDirectory) | Out-Null
        Ui @('invoke','ProjectSettingsSave') | Out-Null
        Ui @('wait-for','ProjectSettingsSave','-p','IsEnabled','--value','false','-t','10000') | Out-Null
        $saved = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
        $project = @($saved.BackupConfigs | Where-Object { @($_.SourceFolders | Where-Object Id -eq $SourceId).Count -gt 0 })[0]
        if ($project.Cloud.FolderTransferDirectory -cne $savedDirectory) { throw 'Saved directory was not persisted.' }
        Ui @('screenshot','--output',(Join-Path $evidence 'settings-saved.png')) | Out-Null
    } else {
        # This phase owns only its unique test files and remote subdirectory.
        $source = [IO.Path]::GetFullPath($sources[0].Path)
        $tag = 'acceptance-' + [guid]::NewGuid().ToString('N').Substring(0,8)
        $remote = Join-Path $root "webdav/$tag"
        if (Test-Path -LiteralPath $remote) { throw 'Remote fixture already exists.' }
        New-Item -ItemType Directory -Path $remote | Out-Null
        $a = "$tag-A.txt"; $b = "$tag-B.txt"; $c = "$tag-C.txt"; $d = "$tag-D.txt"; $e = "$tag-E.txt"
        [IO.File]::WriteAllText((Join-Path $source $a), 'source A')
        [IO.File]::WriteAllText((Join-Path $source $b), 'source B')
        [IO.File]::WriteAllText((Join-Path $remote $b), 'old cloud B')
        [IO.File]::WriteAllText((Join-Path $remote $c), 'cloud C')
        Ui @('invoke',"FolderManagerMoreActions_$SourceId") | Out-Null
        Ui @('wait-for',"SourceUploadFolder_$SourceId",'-t','5000') | Out-Null
        Ui @('invoke',"SourceUploadFolder_$SourceId") | Out-Null
        Ui @('set-value','ManagedCloudDirectory',$tag) | Out-Null
        Ui @('invoke','ManagedCloudRun') | Out-Null
        Ui @('screenshot','--output',(Join-Path $evidence "$tag-upload-confirm.png")) | Out-Null
        Ui @('invoke','PrimaryButton') | Out-Null
        Ui @('wait-for','ManagedCloudStatus','--value','已上传文件夹。','-t','30000') | Out-Null
        foreach ($pair in @(@($a,'source A'),@($b,'source B'),@($c,'cloud C'))) {
            if ([IO.File]::ReadAllText((Join-Path $remote $pair[0])) -cne $pair[1]) { throw "Upload content mismatch: $($pair[0])" }
        }
        [IO.File]::WriteAllText((Join-Path $remote $b), 'new cloud B')
        [IO.File]::WriteAllText((Join-Path $remote $d), 'cloud D')
        [IO.File]::WriteAllText((Join-Path $source $e), 'local E')
        Ui @('invoke','NavHome') | Out-Null
        Ui @('invoke','NavManager') | Out-Null
        Ui @('wait-for',"FolderManagerMoreActions_$SourceId",'-t','15000') | Out-Null
        Ui @('invoke',"FolderManagerMoreActions_$SourceId") | Out-Null
        Ui @('wait-for',"SourceDownloadFolder_$SourceId",'-t','5000') | Out-Null
        Ui @('invoke',"SourceDownloadFolder_$SourceId") | Out-Null
        Ui @('set-value','ManagedCloudDirectory',$tag) | Out-Null
        Ui @('invoke','ManagedCloudPreview') | Out-Null
        Ui @('wait-for','ManagedCloudRun','-p','IsEnabled','--value','true','-t','30000') | Out-Null
        Ui @('invoke','ManagedCloudRun') | Out-Null
        Ui @('invoke','CloseButton') | Out-Null
        if ([IO.File]::ReadAllText((Join-Path $source $b)) -cne 'source B' -or (Test-Path -LiteralPath (Join-Path $source $d))) { throw 'Canceled download changed source files.' }
        Ui @('invoke','ManagedCloudRun') | Out-Null
        Ui @('invoke','PrimaryButton') | Out-Null
        Ui @('wait-for','ManagedCloudStatus','--value','已下载文件夹。','-t','30000') | Out-Null
        foreach ($pair in @(@($b,'new cloud B'),@($d,'cloud D'),@($e,'local E'))) {
            if ([IO.File]::ReadAllText((Join-Path $source $pair[0])) -cne $pair[1]) { throw "Download content mismatch: $($pair[0])" }
        }
        Ui @('screenshot','--output',(Join-Path $evidence "$tag-download-complete.png")) | Out-Null
        $result.fixtureTag = $tag
    }
    $result.status='PASS'
} catch {
    $result.detail = "$_"
    try { Ui @('screenshot','--output',(Join-Path $evidence "$Phase-failure.png")) | Out-Null } catch {}
    throw
} finally {
    $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence "$Phase-results.json") -Encoding utf8
}
