# Terrain storage experiment: region-indexed brick pool

This project is an isolated prototype on `experiment/terrain-storage-region-brick-pool`.
It does not replace `SparseVoxelField`, change save files, or connect to the active Raylib renderer.

## What is compared

- Current `SparseVoxelField` with its global `ConcurrentDictionary<ChunkCoordinate, Chunk>` and adaptive per-channel sparse/dense storage (16³ bricks).
- A prototype region directory split by 192 m XZ regions. Each region lazily allocates a small top-level page directory; each occupied directory tile allocates an 8³ table of brick IDs. Brick metadata lives in a growable flat `BrickRecord[]` pool; there is no object or dictionary entry per brick.
- Prototype brick sizes 16³, 32³ and 64³. Sparse indices use `ushort` for 16³/32³ and `int` for 64³; values remain quantized 16-bit density and 16-bit material IDs. Each channel promotes to dense value + presence-mask arrays when its backing estimate reaches the dense representation's estimated byte cost.

## Checks

- Brick boundaries, region boundaries, last-world coordinates and four region directories.
- Sparse-to-dense density promotion for all three brick sizes.
- `CarveSphere` / `AddSphere` density and material parity against `SparseVoxelField` on identical base callbacks.
- Read and edit timing over the same deterministic edit set and 250,000 deterministic sample probes.
- Render-owner sizing arithmetic: 2025 full-world render chunks at 0.4 m versus 144 logical 192 m base-surface owners. It also verifies that a 1 m base heightfield region mesh fits current Raylib's 60,000-vertex / 270,000-index packet limits.

## CI

The isolated benchmark runs from `.github/workflows/terrain-storage-bench.yml` on pushes to this experiment branch.

## Run

```powershell
dotnet run --project Experiments/TerrainStorageBench/TerrainStorageBench.csproj --configuration Release
```

## Important limits of this experiment

- Timing is a comparative microbenchmark, not a target-PC acceptance result. Run it several times on the target machine before choosing a winner.
- `EstimatedStorageBytes` counts backing-array capacities, region/page directory arrays and estimated brick-record headers. It excludes CLR object headers, allocator fragmentation, delegate/owner objects and runtime/JIT memory. `SparseVoxelField.EstimatedStorageBytes` also does not include its dictionary/object overhead. Treat both as comparative estimates, not exact process memory.
- The candidate currently implements density/material overrides and sphere CSG only. It does not yet implement snapshots, save/load, undo, capsules, smoothing, dirty-region events, concurrency, or GPU geometry ownership.
- The 144-region surface calculation applies only to the compact base heightfield. It does not mean caves, overhangs or edited 3D volume can be represented by one heightfield mesh per region. Those require independently bounded volume-surface pages owned by the region.
- The existing active renderer and world storage remain unchanged. A winning prototype must pass the remaining operation matrix and serialization migration before integration.
