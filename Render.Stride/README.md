# RimClone Stride terrain runtime

Isolated renderer migration experiment on `feature/stride-terrain-renderer`. The original Raylib renderer remains unchanged as the rollback baseline.

Pinned engine: **Stride 4.4.3**, .NET 10.

## What it does

- Creates the real `Core.Map.SparseVoxelField`.
- Carves an open capsule tunnel crossing two neighbouring render tiles.
- Uses the extracted renderer-neutral `Render.Terrain.VoxelChunkMesher` at native 0.1 m Step=1, without QEM.
- Converts bounded CPU packets into Stride indexed meshes with per-vertex normals and colors.
- Includes free-flight camera controls for viewing the tunnel from inside.

This is a first runtime vertical slice. It is not yet a full-world streamer, terrain editor, cutaway renderer or target-PC GPU benchmark.

## Build and run

Requirements: .NET 10 SDK, NuGet access and Windows x64 for the first visible run.

```powershell
./scripts/build-stride.ps1
dotnet run --project Render.Stride/Render.Stride.csproj --configuration Release
```

The project references Stride Engine 4.4.3 and the 4.4.3 asset compiler as build-only assets. The compiler builds Stride's internal shaders even when the runtime scene is created entirely in C#.

The asset compiler currently brings ImageSharp 3.1.12 and NuGet reports known advisories. A patched 3.2.1 override requires a paid commercial license key, so it is not included. PKCS is pinned to 8.0.2. The ImageSharp warning remains visible and documented rather than suppressed.

## Controls

- **WASD** — horizontal flight
- **Space / Left Ctrl** — vertical flight
- **Mouse** — look
- **Shift** — faster movement
- **Escape** — lock/unlock cursor

## Next acceptance gates

1. CI compiles Core, the CPU mesher, seam/cut tests and the Stride runtime.
2. A live Windows run displays the real Core field and open tunnel.
3. Page hash cache, local edit/Undo/Redo and byte-budget backpressure.
4. Shader cutaway plus density-derived cap.
5. Performance comparison with the preserved Raylib renderer.

See [the Stride integration contract](../docs/terrain/stride-renderer-integration.md).
