[CmdletBinding()]
param(
    [string]$ReleaseTag,
    [ValidateSet('x64','arm64')][string[]]$Platforms = @('x64','arm64')
)

$ErrorActionPreference = 'Stop'
$endpoint = if ($ReleaseTag) { "tags/$([Uri]::EscapeDataString($ReleaseTag))" } else { 'latest' }
$headers = @{ 'User-Agent' = 'FolderRewind-release'; Accept = 'application/vnd.github+json' }
$token = if ($env:GH_TOKEN) { $env:GH_TOKEN } else { $env:GITHUB_TOKEN }
if ($token) { $headers.Authorization = "Bearer $token" }
$release = Invoke-RestMethod "https://api.github.com/repos/mcmilk/7-Zip-zstd/releases/$endpoint" -Headers $headers
if (-not $release.tag_name -or ($ReleaseTag -and $release.tag_name -cne $ReleaseTag)) {
    throw 'Cannot identify the requested 7-Zip release.'
}

foreach ($platform in $Platforms) {
    $architecture = $platform.ToLowerInvariant()
    $assets = @($release.assets | Where-Object { $_.name -match "^7z.+-zstd-$architecture\.exe$" })
    if ($assets.Count -ne 1 -or $assets[0].digest -notmatch '^sha256:([a-fA-F0-9]{64})$') {
        throw "Expected one SHA-256 identified 7-Zip installer for $architecture."
    }
    [pscustomobject]@{
        tag = $release.tag_name
        architecture = $architecture
        name = $assets[0].name
        url = $assets[0].browser_download_url
        sha256 = $Matches[1].ToLowerInvariant()
    }
}
