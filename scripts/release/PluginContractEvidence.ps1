function Read-ApiPackage([string]$Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entries = @($archive.Entries.FullName)
        foreach ($required in @('FolderRewind.Plugin.Abstractions.nuspec', 'README.md',
            'lib/net10.0/FolderRewind.Plugin.Abstractions.dll', 'lib/net10.0/FolderRewind.Plugin.Abstractions.xml')) {
            if ($entries -cnotcontains $required) { throw "API package is missing $required" }
        }
        if (@($entries | Where-Object { $_ -like '*.dll' -and $_ -cne 'lib/net10.0/FolderRewind.Plugin.Abstractions.dll' }).Count) {
            throw 'API package contains an unexpected assembly.'
        }
        $reader = [IO.StreamReader]::new($archive.GetEntry('FolderRewind.Plugin.Abstractions.nuspec').Open())
        try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $metadata = $spec.SelectSingleNode('//*[local-name()="metadata"]')
        if ([string]$metadata.id -cne 'FolderRewind.Plugin.Abstractions' -or
            [string]$metadata.version -cnotmatch '^3\.\d+\.\d+$' -or
            $metadata.SelectNodes('.//*[local-name()="dependency"]').Count -ne 0) {
            throw 'Expected a stable, dependency-free Plugin API 3 package.'
        }
        $assembly = $archive.GetEntry('lib/net10.0/FolderRewind.Plugin.Abstractions.dll').Open()
        try { $assemblyHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($assembly)).ToLowerInvariant() }
        finally { $assembly.Dispose() }
        [pscustomobject]@{ version = [string]$metadata.version; sourceCommit = [string]$metadata.repository.commit; assemblySha256 = $assemblyHash }
    } finally { $archive.Dispose() }
}

function Get-GitBlobSha256([string]$Repository, [string]$Commit, [string]$Path) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-C', $Repository, 'cat-file', 'blob', ($Commit + ':' + $Path))) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $hash = [Security.Cryptography.SHA256]::HashData($process.StandardOutput.BaseStream)
        $errorText = $process.StandardError.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw $errorText }
        return [Convert]::ToHexString($hash).ToLowerInvariant()
    } finally { $process.Dispose() }
}

function Get-ApiSourceEvidence([string]$Repository, [string]$Commit, [string]$ApiRelative) {
    $paths = @(git -C $Repository ls-tree -r --name-only $Commit -- $ApiRelative)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list the committed SDK sources.' }
    $filePattern = '^' + [regex]::Escape($ApiRelative) + '/[^/]+\.(cs|csproj|md)$'
    [string[]]$files = @($paths | Where-Object { $_ -match $filePattern })
    if (!$files.Count) { throw 'No committed SDK sources were found.' }
    [array]::Sort($files, [StringComparer]::Ordinal)
    $sources = @($files | ForEach-Object {
        [ordered]@{ path = $_; sha256 = Get-GitBlobSha256 $Repository $Commit $_ }
    })
    $sourceJson = ConvertTo-Json -InputObject $sources -Depth 5 -Compress
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sourceJson))).ToLowerInvariant()
    [pscustomobject]@{sources=$sources; digest=$digest}
}
