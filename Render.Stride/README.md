# RimClone Stride renderer

Stride 4.4.3 is now the default rendering host when launching `App` on `feature/stride-terrain-renderer`.

The app creates the normal `WorldMap(12, 12)`, runs `WorldGenerator.GenerateSmooth`, loads the existing voxel-edit save and passes the authoritative `WorldMap.Voxels` field to Stride. The Stride renderer no longer creates an unrelated procedural demo field.

## What is active

- Core remains the authoritative sparse 3D density field, at 0.1 m storage/edit resolution.
- Stride samples the field at 0.4 m for the initial display mesh.
- Surface Nets emits triangles only around mixed solid/air cells.
- The Core vertical occupancy index skips render pages with no possible base surface or edited voxels.
- The first launch builds a 13 x 13 page window around the world center, and only vertical pages marked as potentially occupied.
- Each page is a separate Stride `ModelComponent` with an AABB. Stride performs camera-frustum culling.
- Raylib remains available as a rollback path.

This is not yet a complete world streamer: the camera can fly inside the initially built window, but pages outside that window are not streamed in yet. Terrain editing, Stride cutaway, GPU page hash cache and target-PC performance comparison are still pending.

## Build and run

Requirements: .NET 10 SDK, NuGet access and Windows x64 for the first visible run.

From the repository root:

```powershell
dotnet build App/App.csproj -c Release
dotnet run --project App/App.csproj -c Release
```

The default App launch uses Stride. To temporarily compare against the preserved Raylib renderer:

```powershell
dotnet run --project App/App.csproj -c Release -- --raylib
```

The legacy SFML path remains available with `--legacy-sfml`.

## Controls

- **WASD** — fly horizontally
- **Space / Left Ctrl** — move vertically
- **Mouse** — look
- **Shift** — faster movement
- **Escape** — lock/unlock cursor

The Stride project references Stride Engine/UI 4.4.3 and the 4.4.3 asset compiler as build-only assets. The asset compiler currently brings ImageSharp 3.1.12 and NuGet reports known advisories. A patched 3.2.1 override requires a paid commercial license key, so it is not included. PKCS is pinned to 8.0.2. The ImageSharp warning remains visible and documented rather than suppressed.

See [the Stride integration contract](../docs/terrain/stride-renderer-integration.md).
