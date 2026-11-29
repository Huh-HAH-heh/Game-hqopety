# RimClone Flax terrain runtime

Isolated renderer migration experiment on `feature/flax-terrain-renderer`. It does not replace or modify `Render.Raylib`.

Pinned engine build: **Flax 1.13.7015.2** (release label 1.13.2), C# 14 / .NET 10.

## Scope

Flax owns the runtime/rendering infrastructure: game loop, GPU device and mesh resources, cameras, materials, lights, shadows and draw submission.

RimClone Core remains the authority for voxel density, materials, procedural terrain, edits and saves. Flax receives only bounded derived mesh pages; it never receives or stores the full voxel field.

## Requirements

- Windows x64 for the initial runtime check.
- .NET 10 SDK.
- Flax Editor build **1.13.7015.2** installed.
- Path to `FlaxEditor.exe`.

No visual editor workflow is required. Project metadata, scene, input mappings, scripts and build scripts are source-controlled text.

## Generate project files and build

From the repository root:

```powershell
./scripts/build-flax.ps1 -FlaxEditorPath "C:/Flax/1.13.2/Binaries/Editor/Windows/Development/FlaxEditor.exe"
```

The script:
1. Builds `Core/Core.csproj` for .NET 10.
2. Copies `Core.dll` and its runtime dependencies into ignored `Render.Flax/Content/Assemblies`.
3. Runs Flax C# project generation.
4. Runs a headless `Development.Windows` build.

The headless build uses the Null graphics backend and proves build steps only. It does not prove GPU rendering.

## Current vertical slice

- The source-controlled scene contains a camera, light, runtime bootstrap and input mappings.
- `TerrainFlyCamera` provides mouse look, WASD, Space/Ctrl vertical flight and Shift speed boost.
- `TerrainCoreFieldProbe` instantiates the real `Core.Map.SparseVoxelField`, creates a small procedural field, carves an open capsule tunnel and builds one bounded temporary Surface Nets page.
- `FlaxTerrainPage` owns one virtual Flax Mesh. It validates page limits (60,000 vertices / 270,000 indices) and skips `Mesh.UpdateMesh` when the supplied geometry hash is unchanged.
- The initial page upload replaces only that bounded Mesh. This is not an arbitrary byte-range update and not a full-world upload. The current edit probe rebuilds this one page synchronously on the game thread; production scheduling and multiple-page dirty-range invalidation are not implemented yet.

The Flax vertical slice now uses the extracted production CPU Surface Nets implementation. The original Raylib mesher remains in place as the rollback/reference copy; its existing QEM path and API coupling are not used by Flax.

## Not yet verified

Flax Editor compilation, actual Windows GPU rendering, tunnel visual correctness, cutaway shader/cap, edit-driven page invalidation, multi-page budgets and target-PC performance are not yet verified. GitHub Actions currently validates project/scene/input JSON and required source files only.

The Raylib renderer remains the rollback path until the Flax acceptance gates in [the integration contract](../docs/terrain/flax-renderer-integration.md) pass.
