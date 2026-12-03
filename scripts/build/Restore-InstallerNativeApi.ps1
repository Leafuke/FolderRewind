[CmdletBinding()]
param([string]$OutputDirectory = "$PSScriptRoot/../../artifacts/installer-native-api/7.0.1")
. (Join-Path $PSScriptRoot '../common/Repository.ps1')
$folderRewindScriptRoot = Get-FolderRewindRoot -Start $PSScriptRoot
if ($OutputDirectory) { $OutputDirectory = Resolve-FolderRewindPath -Path $OutputDirectory -Root $folderRewindScriptRoot }
Push-Location -LiteralPath $folderRewindScriptRoot
try {

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($root) | Out-Null
$hashes = @{
    'WixToolset.BootstrapperApplicationApi' = 'TExzMCt85VDKs9XJjRdZ2eIXib16k1YZ/9PhCRmQkrQBbFVwMREHyZAIC3li231t6Y828oZ3c3GcjUn0fREuzw=='
    'WixToolset.WixStandardBootstrapperApplicationFunctionApi' = 'UDNMXr6UC2kVi6CDkT8FCr+TrgU57UQ0L3Lw9OpK0Lx97egNcg2wUMsHulz8CUFxD2ZUoXV41g+MmL9BQAz9rw=='
    'WixToolset.DUtil' = 'QiMC7Prz8bisBfhSFWVX6GlVJRyPSlR4W9tI2b6FA1gUF7Kom6ZnpS2YfHalvXjPrSoEZdk+DKFsrvk30pGkgA=='
}
foreach ($id in @('WixToolset.BootstrapperApplicationApi','WixToolset.WixStandardBootstrapperApplicationFunctionApi','WixToolset.DUtil')) {
    $destination = Join-Path $root $id
    if ((Test-Path -LiteralPath (Join-Path $destination 'lib\native\include')) -or (Test-Path -LiteralPath (Join-Path $destination 'build\native\include'))) { continue }
    $name = $id.ToLowerInvariant()
    $uri = "https://api.nuget.org/v3-flatcontainer/$name/7.0.1/$name.7.0.1.nupkg"
    $archivePath = Join-Path $root "$name.zip"
    Invoke-WebRequest -Uri $uri -OutFile $archivePath
    $expected = $hashes[$id]
    $actual = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archivePath)))
    if ($actual -cne $expected) { throw "Native API package checksum mismatch: $id" }
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        foreach ($entry in $archive.Entries) {
            $target = [IO.Path]::GetFullPath((Join-Path $destination $entry.FullName))
            if (-not $target.StartsWith($destination + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid native package entry: $($entry.FullName)" }
            if ($entry.FullName.EndsWith('/')) { [IO.Directory]::CreateDirectory($target) | Out-Null; continue }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    } finally { $archive.Dispose() }
}
Write-Output $root

} finally { Pop-Location }
