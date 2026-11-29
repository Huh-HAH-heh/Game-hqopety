[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$FlaxEditorPath,

    [string]$Configuration = "Development.Windows"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$projectPath = Join-Path $repoRoot "Render.Flax/Render.Flax.flaxproj"
$assembliesPath = Join-Path $repoRoot "Render.Flax/Content/Assemblies"
$editorPath = (Resolve-Path $FlaxEditorPath).Path

if (-not (Test-Path $projectPath)) {
    throw "Flax project file was not found: $projectPath"
}

Write-Host "[Core] Build RimClone Core for Flax C# references..."
if (Test-Path $assembliesPath) {
    Remove-Item $assembliesPath -Recurse -Force
}
New-Item -ItemType Directory -Path $assembliesPath -Force | Out-Null

& dotnet build (Join-Path $repoRoot "Core/Core.csproj") --configuration Release --output $assembliesPath
if ($LASTEXITCODE -ne 0) {
    throw "RimClone Core build failed with exit code $LASTEXITCODE."
}

Write-Host "[Terrain] Build renderer-neutral CPU mesher..."
& dotnet build (Join-Path $repoRoot "Render.Terrain/Render.Terrain.csproj") --configuration Release --output $assembliesPath
if ($LASTEXITCODE -ne 0) {
    throw "RimClone terrain mesher build failed with exit code $LASTEXITCODE."
}

$coreAssembly = Join-Path $assembliesPath "Core.dll"
$terrainAssembly = Join-Path $assembliesPath "RimClone.Render.Terrain.dll"
if (-not (Test-Path $coreAssembly)) {
    throw "Core.dll was not produced at $coreAssembly."
}
if (-not (Test-Path $terrainAssembly)) {
    throw "RimClone.Render.Terrain.dll was not produced at $terrainAssembly."
}

Write-Host "[Flax] Generate C# project files..."
& $editorPath -project $projectPath -genProjectFiles -exit
if ($LASTEXITCODE -ne 0) {
    throw "Flax project-file generation failed with exit code $LASTEXITCODE."
}

Write-Host "[Flax] Headless build: $Configuration"
& $editorPath -project $projectPath -headless -mute -null -std -build $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "Flax build failed with exit code $LASTEXITCODE."
}

Write-Host "[Flax] Build completed. This does not verify live GPU rendering."
