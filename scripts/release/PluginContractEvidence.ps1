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

function Get-ApiSourceEvidence([string]$apiRoot, [string]$apiRelative) {
    $sources = @(Get-ChildItem -LiteralPath $apiRoot -File | Where-Object { $_.Extension -in '.cs', '.csproj', '.md' } | Sort-Object Name | ForEach-Object {
        [ordered]@{ path = "$apiRelative/$($_.Name)"; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
    $sourceJson = ConvertTo-Json -InputObject $sources -Depth 5 -Compress
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sourceJson))).ToLowerInvariant()
    [pscustomobject]@{sources=$sources; digest=$digest}
}
