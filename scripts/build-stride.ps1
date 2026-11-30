[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")

Write-Host "[Terrain] Run CPU geometry regression tests..."
& dotnet run --project (Join-Path $repoRoot "Render.Terrain.Tests/Render.Terrain.Tests.csproj") --configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "Terrain CPU regression tests failed with exit code $LASTEXITCODE."
}

Write-Host "[Stride] Build Stride renderer library..."
& dotnet build (Join-Path $repoRoot "Render.Stride/Render.Stride.csproj") --configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "Stride terrain renderer library build failed with exit code $LASTEXITCODE."
}

Write-Host "[App] Build the RimClone entry point with Stride as its default renderer..."
& dotnet build (Join-Path $repoRoot "App/App.csproj") --configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "RimClone App integration build failed with exit code $LASTEXITCODE."
}

Write-Host "[Stride] Build completed. Run App/App.csproj to verify GPU rendering."
