# RimClone Flax terrain runtime

This is an isolated runtime experiment on `feature/flax-terrain-renderer`. It does not replace `Render.Raylib`.

Pinned engine: **Flax 1.13.2** (C# 14 / .NET 10).

## Requirements

- Windows x64 for the initial smoke test.
- .NET 10 SDK.
- Flax 1.13.2 installed.
- Path to `FlaxEditor.exe`.

No manual scene editing is required. The project file, scene, scripts and build scripts are tracked as text.

## Generate project files and build

From the repository root:

```powershell
./scripts/build-flax.ps1 -FlaxEditorPath "C:/Flax/1.13.2/Binaries/Editor/Windows/Development/FlaxEditor.exe"
```

The script runs Flax project-file generation and a headless `Development.Windows` build. The `-null` backend deliberately disables graphics: this verifies build automation only, not rendering.

## First runtime smoke test

The default scene creates one virtual Flax Model and one Mesh from a small synthetic tunnel surface. The camera supports mouse look, WASD movement, Space/Ctrl vertical movement and Shift speed boost.

The synthetic geometry is only an engine/API smoke test. It is **not** the RimClone terrain and does not claim Core integration, GPU partial updates, cutaway or performance acceptance.

Run the built development game with a real graphics backend to verify the visible mesh. Capture stdout/log output and a screenshot before proceeding to the Core integration phase.

## Next integration step

Extract the CPU mesh data and meshing path from `Render.Raylib/VoxelChunkMesher.cs` into renderer-neutral C# while preserving the Raylib uploader as an adapter. Then pass real `SparseVoxelField` output to Flax bounded mesh pages.
