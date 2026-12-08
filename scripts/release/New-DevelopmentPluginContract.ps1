[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$CandidatePackage
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
. (Join-Path $PSScriptRoot 'PluginContractEvidence.ps1')
$root = Get-FolderRewindRoot -Start $PSScriptRoot
$relative = 'src/FolderRewind.Plugin.Abstractions'
$api = Join-Path $root $relative
$project = Join-Path $api 'FolderRewind.Plugin.Abstractions.csproj'
$dirty = git -C $root status --porcelain -- $relative global.json Directory.Build.props Directory.Build.targets Directory.Packages.props
if ($LASTEXITCODE -or $dirty) { throw 'Commit SDK and build inputs before creating a candidate.' }
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE) { throw 'Cannot resolve Host commit.' }
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Choose a new candidate directory to isolate feed, cache and evidence.' }
$feed = Join-Path $out 'feed'
[void][IO.Directory]::CreateDirectory($feed)
[xml]$declaration = Get-Content -LiteralPath $project -Raw
$version = [string]$declaration.Project.PropertyGroup.Version
$name = "FolderRewind.Plugin.Abstractions.$version.nupkg"
$package = Join-Path $feed $name
if ($CandidatePackage) {
    Copy-Item -LiteralPath $CandidatePackage -Destination $package
} else {
    Push-Location $root
    try {
        dotnet pack $project -c Release -o $feed "-p:RepositoryCommit=$commit"
        if ($LASTEXITCODE) { throw 'Packing the candidate SDK failed.' }
    } finally { Pop-Location }
}
$metadata = Read-ApiPackage $package
if ($metadata.version -cne $version -or $metadata.sourceCommit -cne $commit) {
    throw 'SDK package version or repository commit differs from this checkout.'
}
$source = Get-ApiSourceEvidence $root $commit $relative
$provenance = [ordered]@{
    packageId = 'FolderRewind.Plugin.Abstractions'
    version = $version
    apiVersion = (($version -split '\.')[0..1] -join '.')
    assemblyVersion = '3.0.0.0'
    sourceCommit = $commit
    sourceState = 'development-candidate'
    sources = $source.sources
    sourceDigestSha256 = $source.digest
    packageSource = $package
    packageSha256 = (Get-FileHash -LiteralPath $package).Hash.ToLowerInvariant()
    assemblySha256 = $metadata.assemblySha256
}
$provenance | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'contract.candidate.json') -Encoding utf8
$escapedFeed = [Security.SecurityElement]::Escape($feed)
@"
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="FolderRewind.Plugin.Abstractions" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $out 'NuGet.Config') -Encoding utf8
Write-Output "Development SDK $version, Host $commit, SHA256 $($provenance.packageSha256)"
