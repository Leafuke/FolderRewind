# From the Host root. Optional Minecraft checks use a pinned, independently built package.
[CmdletBinding()]
param(
    [string]$MineRewindPackage,
    [string]$ExpectedSha256,
    [string]$CatalogDirectory = 'folderrewind-official-templates/dist/v1'
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (-not (Test-Path -LiteralPath (Join-Path $repository '7za.exe'))) { throw 'Stage 7za.exe in the Host root first.' }
$root = Join-Path $repository ('artifacts/recipe-acceptance/' + [guid]::NewGuid().ToString('N'))
New-Item -Path $root -ItemType Directory -Force | Out-Null
Set-Content -LiteralPath (Join-Path $root 'recipe-acceptance.owner') -Value 'recipe-application'
if ($MineRewindPackage) {
    if ($ExpectedSha256 -notmatch '^[0-9A-Fa-f]{64}$' -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $MineRewindPackage).Hash -ine $ExpectedSha256) {
        throw 'A matching SHA-256 is required to run the plug-in.'
    }
    $catalog = Get-Content -LiteralPath (Join-Path $CatalogDirectory 'index.json') -Raw | ConvertFrom-Json
    $item = @($catalog.recipes | Where-Object id -eq 'minecraft.java')
    if ($item.Count -ne 1 -or $item[0].sha256 -notmatch '^[0-9A-Fa-f]{64}$') { throw 'Expected one Minecraft Java recipe.' }
    $recipe = Join-Path $CatalogDirectory ('objects/' + $item[0].sha256 + '.frrecipe.json')
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $recipe).Hash -ine $item[0].sha256) { throw 'Recipe digest mismatch.' }
    Copy-Item -LiteralPath $recipe -Destination (Join-Path $root 'minecraft.frrecipe.json')
    Copy-Item -LiteralPath $MineRewindPackage -Destination (Join-Path $root 'minecraft.frplugin')
    Set-Content -LiteralPath (Join-Path $root 'minecraft.sha256') -Value $ExpectedSha256 -Encoding ascii
}
dotnet build (Join-Path $repository 'src/FolderRewind/FolderRewind.csproj') -c Debug -p:Platform=x64 -p:GenerateAppxPackageOnBuild=false -p:FolderRewindDistributionChannel=Msi -p:NativeArtifactAcceptance=true -p:FolderRewindFaultInjection=true --artifacts-path (Join-Path $root 'build')
if ($LASTEXITCODE) { throw 'Recipe acceptance build failed.' }
$binary = Join-Path $repository 'artifacts/build/fault-injection/FolderRewind/bin/debug_win-x64/FolderRewind.exe'
$log = Join-Path $root 'recipe-checks.log'
Write-Host "Evidence $root"
foreach ($phase in 1..2) {
    $process = Start-Process -FilePath $binary -ArgumentList @('--recipe-acceptance', ('"{0}"' -f $root)) -WorkingDirectory $repository -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(120000)) {
        $process.Kill($true)
        throw "Acceptance phase $phase timed out."
    }
    if ($process.ExitCode -ne 0) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
        throw "Acceptance phase $phase exited with $($process.ExitCode)."
    }
}
Get-Content -LiteralPath $log
