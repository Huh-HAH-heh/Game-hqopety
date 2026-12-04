# Source resolution comparison — 10 cm vs 20 cm

**Status:** comparison harness committed; execution result pending.
**Branch:** `feature/terrain-render-data-baseline`
**Test:** `Render.Raylib.Tests/Program.cs::TestSourceResolutionComparison`

## Purpose

Decide whether reducing the authoritative isotropic source grid from 10 cm to 20 cm preserves the terrain features required by RimClone while lowering source sampling and surface extraction cost.

Do not change `SparseVoxelField.VoxelSizeMeters`, world coordinate mappings or save formats until the comparison and migration design are reviewed.

## Current test method

The harness builds the same physical 6.4 m × 6.4 m × 6.4 m region twice from one deterministic synthetic 10 cm source field:

| Candidate spacing | Source step | Mesher cells | Captured samples including halo |
|---|---:|---:|---:|
| 10 cm | 1 | 64³ | 67³ = 300,763 |
| 20 cm | 2 | 32³ | 35³ = 42,875 |

The 20 cm candidate samples every second source point. This is equivalent to a coarse lattice for the purpose of measuring sampling and meshing, but it is not yet a new persisted 20 cm `SparseVoxelField`.

The harness reports:
- density capture time;
- surface extraction time;
- vertex and triangle counts;
- used CPU mesh payload and actual pooled-array capacity;
- sample-count and mesh-payload reduction;
- whether a broad 0.8 m × 0.4 m × 0.8 m internal tunnel survives;
- whether a deliberately one-source-cell-wide 10 cm air slot, aligned between the 20 cm sample positions, disappears.

Expected feature-loss test behaviour is intentional: the 10 cm path must detect the thin slot, while the 20 cm path must miss it. This demonstrates that coarsening changes the world, not just the rendering cost.

## Commands

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release
dotnet run --project Render.Terrain.Tests/Render.Terrain.Tests.csproj --configuration Release
dotnet build App/App.csproj --configuration Release
```

## Limitations of the first comparison

This is an initial controlled benchmark, not final acceptance:
- it uses synthetic scalar fields rather than the full procedural base and real edit-brick mix;
- it measures one internal tunnel and one deliberately sub-grid feature, not the complete range of hills, slopes, arches, caves, narrow walls and brush operations;
- CI timing is diagnostic only; target-PC measurements are required;
- it does not test serialization migration, navigation, collision/support queries or the physical coordinate migration;
- it does not yet compare the 3D output against an independent high-resolution geometric reference.

## Next comparison cases

1. smooth terrain with low- and high-frequency height variation;
2. arch and overhang with different lintel/thickness sizes;
3. tunnel diameters 0.2, 0.4, 0.6, 0.8 and 1.0 m at several grid alignments;
4. thin walls and openings placed both on and between coarse sample planes;
5. small spheres, capsules, boxes and ramps as CSG edits;
6. material boundaries and paint-only changes;
7. save/load and gameplay query parity after a real 20 cm source-grid prototype.

## Results

| Run | Status | Notes |
|---|---|---|
| First CI run | Pending | Workflow configured; no workflow result has been returned for the current branch commits yet |
| Target PC | Not run | Required before final resolution decision |

Do not declare 20 cm accepted solely from the current single test. Choose the coarsest spacing that preserves the agreed minimum terrain feature and gameplay correctness.
