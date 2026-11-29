[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$FlaxEditorPath,

    [string]$Configuration = "Development.Windows"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$projectPath = Join-Path $repoRoot "Render.Flax/Render.Flax.flaxproj"
$editorPath = (Resolve-Path $FlaxEditorPath).Path

if (-not (Test-Path $projectPath)) {
    throw "Flax project file was not found: $projectPath"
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
