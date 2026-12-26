# Run from the Host repository. Install the catalog's requirements.txt beforehand.
param([string]$CatalogRoot = "folderrewind-official-templates")

$ErrorActionPreference = "Stop"
$hostRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$catalog = (Resolve-Path $CatalogRoot).Path
$base = Join-Path $hostRoot "artifacts/recipe-planning/catalog-tests"
$work = Join-Path $base ([guid]::NewGuid().ToString("N"))
$source = Join-Path $work "source"
New-Item -ItemType Directory -Path $source -Force | Out-Null
foreach ($item in @("scripts", "schema", "recipes", "definitions", "policy.json")) {
    Copy-Item -LiteralPath (Join-Path $catalog $item) -Destination $source -Recurse
}

function Invoke-RecipeCheck([string]$Operation) {
    dotnet "$base/build/bin/RecipeCatalogCheck/release/RecipeCatalogCheck.dll" $Operation $work
    if ($LASTEXITCODE -ne 0) { throw "Host check failed ($Operation)." }
}
function Invoke-CatalogBuild([string]$Stage, [string]$Name) {
    $release = Join-Path $work $Stage
    $changes = Join-Path $work "$Stage-contribution"
    python -X utf8 -B "$source/scripts/catalog.py" unpack "$work/$Name.frrecipe.json" --output $changes
    if ($LASTEXITCODE -ne 0) { throw "Contribution import failed." }
    foreach ($inputFile in Get-ChildItem -LiteralPath $changes -File -Recurse) {
        $destination = Join-Path $source ([IO.Path]::GetRelativePath($changes, $inputFile.FullName))
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath $inputFile.FullName -Destination $destination
    }
    foreach ($action in "build","verify") {
        python -X utf8 -B "$source/scripts/catalog.py" $action --output $release
        if ($LASTEXITCODE -ne 0) { throw "Catalog $action failed." }
    }
}

dotnet build "$hostRoot/tools/RecipeCatalogCheck/RecipeCatalogCheck.csproj" -c Release --artifacts-path "$base/build"
if ($LASTEXITCODE -ne 0) { throw "RecipeCatalogCheck build failed." }
Invoke-RecipeCheck export
Invoke-CatalogBuild first first
Copy-Item -LiteralPath "$work/first" -Destination "$work/next" -Recurse
Invoke-CatalogBuild next update
python -X utf8 -B "$source/scripts/catalog.py" unpack "$work/invalid.frrecipe.json" --output "$work/invalid" 2>&1 | Out-File "$work/invalid.log"
if ($LASTEXITCODE -eq 0 -or (Test-Path -LiteralPath "$work/invalid")) { throw "Invalid rule imported." }
Invoke-RecipeCheck check
Write-Output "Evidence: $work"
