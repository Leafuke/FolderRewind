[CmdletBinding()]
param([string]$ToolsDirectory = "$PSScriptRoot/../../artifacts/test-tools", [string]$SevenZipRelease,
      [string]$SevenZipInstallerSha256, [switch]$PassThru)
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
. (Join-Path $PSScriptRoot 'CoreTestEvidence.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($ToolsDirectory) { $ToolsDirectory = Resolve-FolderRewindPath -Path $ToolsDirectory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$tools = [IO.Path]::GetFullPath($ToolsDirectory)

$sevenZip = Join-Path $root '7za.exe'
if ($SevenZipInstallerSha256 -or -not (Test-Path -LiteralPath $sevenZip -PathType Leaf)) {
    # Some integration fixtures require this exact path. Stage the standalone
    # executable rather than pointing only the environment variable at system 7z.
    $stagedSevenZip = & "$PSScriptRoot/../build/Stage-SevenZip.ps1" -Platform x64 -ReleaseTag $SevenZipRelease -ExpectedInstallerSha256 $SevenZipInstallerSha256 | Select-Object -Last 1
    if (-not $stagedSevenZip -or -not (Test-Path -LiteralPath $stagedSevenZip -PathType Leaf)) {
        throw 'Standalone test 7za.exe was not staged.'
    }
    if (-not (Test-Path -LiteralPath $sevenZip -PathType Leaf)) {
        Copy-Item -LiteralPath $stagedSevenZip -Destination $sevenZip
    } elseif ((Get-FileHash -LiteralPath $sevenZip).Hash -cne (Get-FileHash -LiteralPath $stagedSevenZip).Hash) {
        throw 'The existing test 7za.exe differs from the resolved release asset.'
    }
}
& $sevenZip i | Out-Null
if ($LASTEXITCODE) { throw 'Real 7-Zip is required for archive integration tests.' }
Write-Host "Test 7-Zip: $sevenZip"

# Use the same pinned Windows x64 asset and SHA-256 as the application installer.
$assets = Get-CoreTestToolAssets $root
$version = $assets.rclone.version
$fileName = $assets.rclone.file
$destination = Join-Path $tools "rclone/$version"
[void][IO.Directory]::CreateDirectory($destination)
$archive = Join-Path $destination $fileName
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
    Invoke-WebRequest "https://github.com/$($assets.rclone.repository)/releases/download/$version/$fileName" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $assets.rclone.sha256) {
    throw 'Pinned rclone archive SHA-256 mismatch.'
}
Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
$rclone = Join-Path $destination ([IO.Path]::GetFileNameWithoutExtension($fileName) + '/rclone.exe')
if (-not (Test-Path -LiteralPath $rclone -PathType Leaf)) { throw 'Pinned rclone executable is missing.' }
$rcloneVersion = @(& $rclone version)
if ($LASTEXITCODE -or $rcloneVersion.Count -eq 0 -or $rcloneVersion[0] -cne "rclone $version") {
    throw 'Pinned rclone executable version mismatch.'
}
$rcloneVersion | Out-Host

# The OpenList integration test initializes only an isolated temporary instance.
$openListVersion = $assets.openList.version
$openListDirectory = Join-Path $tools "openlist/$openListVersion"
[void][IO.Directory]::CreateDirectory($openListDirectory)
$openListArchive = Join-Path $openListDirectory $assets.openList.file
if (-not (Test-Path -LiteralPath $openListArchive -PathType Leaf)) {
    Invoke-WebRequest "https://github.com/$($assets.openList.repository)/releases/download/$openListVersion/$($assets.openList.file)" -OutFile $openListArchive
}
if ((Get-FileHash -LiteralPath $openListArchive -Algorithm SHA256).Hash -ine $assets.openList.sha256) { throw 'Pinned OpenList archive SHA-256 mismatch.' }
Expand-Archive -LiteralPath $openListArchive -DestinationPath $openListDirectory -Force
$openListExecutables = @(Get-ChildItem -LiteralPath $openListDirectory -Filter openlist.exe -File -Recurse)
if ($openListExecutables.Count -ne 1) { throw 'Expected one pinned OpenList executable.' }
$openList = $openListExecutables[0].FullName

# Fault hooks and their complete dependency graph have isolated build outputs.
dotnet build (Join-Path $root 'tools/RestoreProtocolProbe/RestoreProtocolProbe.csproj') -c Release -p:FolderRewindFaultInjection=true -m:1 -p:BuildInParallel=false --nologo | Out-Host
if ($LASTEXITCODE) { throw 'Restore protocol probe build failed.' }
$probe = Join-Path $root 'artifacts/build/fault-injection/RestoreProtocolProbe/bin/Release/net10.0/RestoreProtocolProbe.dll'
if (-not (Test-Path -LiteralPath $probe -PathType Leaf)) { throw 'Restore protocol probe is missing.' }

$environment = [ordered]@{
    FOLDERREWIND_TEST_7Z = $sevenZip
    FOLDERREWIND_TEST_RCLONE = $rclone
    FOLDERREWIND_TEST_OPENLIST = $openList
    FOLDERREWIND_RESTORE_PROTOCOL_PROBE = $probe
}
foreach ($entry in $environment.GetEnumerator()) {
    [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    if ($env:GITHUB_ENV) { "$($entry.Key)=$($entry.Value)" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append }
}
if ($PassThru) {
    [ordered]@{
        sevenZipExecutableSha256 = (Get-FileHash -LiteralPath $sevenZip).Hash.ToLowerInvariant()
        rcloneExecutableSha256 = (Get-FileHash -LiteralPath $rclone).Hash.ToLowerInvariant()
        openListExecutableSha256 = (Get-FileHash -LiteralPath $openList).Hash.ToLowerInvariant()
    }
}

} finally { Pop-Location }
