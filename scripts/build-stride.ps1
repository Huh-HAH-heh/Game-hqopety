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

Write-Host "[Stride] Build Stride 4.4.3 runtime..."
& dotnet build (Join-Path $repoRoot "Render.Stride/Render.Stride.csproj") --configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "Stride terrain runtime build failed with exit code $LASTEXITCODE."
}

Write-Host "[Stride] Build completed. Run the Windows application to verify GPU rendering."
