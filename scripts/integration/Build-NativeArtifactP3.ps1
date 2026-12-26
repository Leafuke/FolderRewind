param(
    [string]$PluginRepository = (Join-Path $PSScriptRoot '../../FolderRewind-Plugin-Minecraft'),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/native-integration/build')
)
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($PluginRepository) { $PluginRepository = Resolve-FolderRewindPath -Path $PluginRepository -Root $folderRewindScriptRoot }
if ($OutputDirectory) { $OutputDirectory = Resolve-FolderRewindPath -Path $OutputDirectory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release/PluginContractEvidence.ps1')
$hostRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$pluginRoot = (Resolve-Path -LiteralPath $PluginRepository).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
# PackFrPlugin verifies the committed contract against the restored SDK.
$dirty = & git -C $pluginRoot status --porcelain
if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Plugin source must be a clean committed checkout.' }
$provenance = Get-Content (Join-Path $pluginRoot 'contracts/source-manifest.json') -Raw | ConvertFrom-Json
$dirty = & git -C $hostRoot status --porcelain -- src/FolderRewind.Plugin.Abstractions
if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Host contract must be a clean checkout.' }
foreach($source in $provenance.sources) {
    if ((Get-GitBlobSha256 $hostRoot HEAD $source.path) -ine $source.sha256) {
        throw ('Host contract differs from the frozen package: ' + $source.path)
    }
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
[xml]$projectXml = Get-Content (Join-Path $pluginRoot 'MineRewind/MineRewind.csproj') -Raw
$version = [string]$projectXml.Project.PropertyGroup.Version
$package = Join-Path $output ("MineRewind-$version.frplugin")
$project = Join-Path $pluginRoot 'MineRewind/MineRewind.csproj'
& dotnet restore $project --configfile (Join-Path $pluginRoot 'NuGet.Config')
if ($LASTEXITCODE -ne 0) { throw 'Plugin restore failed.' }
& dotnet build $project -c Release --no-restore -t:PackFrPlugin "-p:FrPluginOutput=$package"
if ($LASTEXITCODE -ne 0) { throw 'Plugin build or clean-staging packaging failed.' }
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $expected = @('MineRewind.dll','MineRewind.World.dll','fNbt.dll','K4os.Compression.LZ4.dll','System.IO.Hashing.dll','preview-dependencies.NOTICE.txt','manifest.json','settings.schema.json','contract-source.json')
    $actual = @($archive.Entries.FullName)
    if ($actual.Count -ne $expected.Count -or (Compare-Object $expected $actual)) { throw 'Unexpected plugin payload inventory.' }
} finally { $archive.Dispose() }
@{ ApiVersion=$provenance.version; ApiSourcesSha256=$provenance.sourceDigestSha256;
   PluginSourceCommit=(& git -C $pluginRoot rev-parse HEAD); HostSourceCommit=(& git -C $hostRoot rev-parse HEAD);
   Package=$package; PackageSha256=(Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'build.json') -Encoding utf8
Get-Content -LiteralPath (Join-Path $output 'build.json')

} finally { Pop-Location }
