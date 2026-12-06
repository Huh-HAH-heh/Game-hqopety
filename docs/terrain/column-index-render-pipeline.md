# Horizontal column index and camera-local terrain rendering

Status: **20 cm authoritative source pitch** on `feature/terrain-source-resolution`.
This document records the current implementation and the limits that remain.

## Fixed values

| Concern | Value |
|---|---:|
| Authoritative scalar-field spacing | 0.2 m on X/Y/Z |
| Source samples per metre | 5 |
| Static render sampling | Step=1 (0.2 m) |
| Spatial render/index cell edge | 6.4 m |
| Source intervals per cell edge | 32 |
| Sparse edit-brick edge | 16 samples = 3.2 m |
| Edit bricks per spatial cell | 2 x 2 x 2 |
| Density capture including one-sample halo | 35³ = 42,875 samples |
| Navigation cell edge | 0.5 m = 2.5 source intervals |
| Neighbour preparation halo | 26 surrounding cells, one cell deep |

The 6.4 m value is a render/addressing unit, not a required allocation size and
not a game-world region. An empty spatial cell has no edit payload.

## Source data and world dimensions

`Core.Map.SparseVoxelField` is the authoritative editable three-dimensional
signed-density field. Positive density means solid; zero or negative density
means air. Material IDs and per-triangle flags remain separate metadata.

The base generator still starts from 1 m horizontal height anchors. Their
vertical values are expressed in 20 cm source-sample units and bilinearly
interpolated onto the 20 cm density lattice. The default vertical extent remains
50 m: 250 layers x 0.2 m. The procedural base keeps its 12.8 m cave allowance
(64 samples) and 3.2 m overhang allowance (16 samples).

Edits remain sparse overrides in adaptive 16³ bricks. A brick now spans 3.2 m
per side. Bricks can promote their density/material channels to dense arrays.
The old experimental `RegionBrickStore` is not integrated.

Save format v4 stores the source pitch explicitly. Previous v2/v3 save layouts
implicitly use 10 cm and are rejected by the 20 cm world. The old default save
file is kept untouched by writing to `voxel-terrain-20cm.rvx`. There is no
automatic interpolation/resampling of old edited geometry.

Navigation deliberately retains its independent 0.5 m pathfinding cells. At
the new source pitch this is a ratio of 2.5 source intervals per navigation
cell; the navigation grid itself remains at 2 cells per metre.

## Horizontal and vertical index

The horizontal macro index uses 32 source samples per axis, still exactly
6.4 m. Two existing 16-sample edit-brick bands make one 6.4 m spatial cell.

For each 6.4 m X/Z column:

- The first 64 vertical edit-brick bands are packed into a 64-bit mask.
- Each vertical edit-brick band is 3.2 m.
- Two adjacent bands are grouped into one 6.4 m vertical render cell.
- The first 32 vertical render cells are represented by the packed mask.
- Above those levels, edited Y values are indexed by 6.4 m spatial-cell level
  and queried without scanning every edit brick.
- Potential base-surface levels come from the cached base-surface range,
  including the 12.8 m cave and 3.2 m overhang allowances.

Relevant API:
- `GetPotentialVerticalSpatialCellMask(macroX, macroZ)`
- `HasPotentialVerticalSpatialCell(macroX, macroZ, spatialY)`

The mask represents potential surface/edited content, not a statement that
every voxel in the cell is solid. Unmodified samples remain implicit and are
evaluated by the procedural base sampler.

## Renderer traversal

`Render.Raylib.VoxelTerrainRenderer`:

1. Projects the camera's far plane onto X/Z and obtains a conservative
   horizontal grid rectangle.
2. Iterates only horizontal 6.4 m columns inside that rectangle, clamped to
   world bounds.
3. Reads each column's vertical spatial-cell mask.
4. Tests candidate cell bounds against the camera frustum and maximum view range.
5. Keeps visible cells in the draw-candidate set.
6. Adds a one-cell, 26-neighbour halo around each visible cell. Neighbours
   marked empty/non-potential by the spatial index are not sent to workers.
   The halo is not recursively expanded.
7. Builds neighbour meshes for preparation/cache only, not as visible draws.

This is a bounded horizontal grid traversal with conservative cell-sphere
checks, not a ray-by-ray DDA traversal.

## Local surface build and GPU output

Each render cell contains 32³ intervals at a 0.2 m step, covering 6.4 m.
The mesher's one-sample halo makes the capture 35³ = 42,875 float samples
(about 0.16 MiB before ArrayPool bucket rounding). Static Surface Nets samples
the active source lattice directly; no additional decimation is applied.

Regular builds use `CreateChunkSnapshot(cellX, cellY, cellZ, step, 32)`.
The local snapshot contains only edited bricks intersecting that cell and its
halo; base samples still come from the procedural sampler.

The active CPU extractor is Surface Nets. It emits triangle surface packets;
the Raylib adapter writes indexed GPU pages. The GPU hash/cache path remains
active, so unchanged surfaces do not need a new GPU upload. Visible geometry
and neighbour-prepared geometry remain separate.

## Fragments, workers and cache

Detached fragments use the same neutral Surface Nets implementation and
Raylib material adapter as static terrain. Fragment mesh tiles use 16³ source
intervals at Step=1, so each fragment tile spans 3.2 m per side. MaterialId
remains 16-bit.

CPU builds run on persistent background workers, capped at two concurrent
builds. Workers do not call Raylib/OpenGL. Completed packets are accepted and
uploaded/updated on the render thread.

When terrain changes, only cached render cells whose bounds intersect the edit
plus mesher halo are marked dirty. Unchanged cells retain their GPU geometry.
When rebuilt geometry fits the existing indexed GPU ranges, those buffers are
updated in place; otherwise only the affected ranges are replaced. This is
not sub-cell rebuilding: a small edit can still rebuild the affected 6.4 m
render cell on the CPU.

Adaptive LOD and cutaway rendering remain disabled in the active fixed-step
path. No unchanged GPU mesh is uploaded again.

## Remaining limits

1. The default world still has a non-negative vertical origin and 50 m height.
   Sparse storage can expand upward, but negative-Y rebasing is not implemented.
2. The base generator still derives its primary landform from 1 m horizontal
   height anchors. It is not a general arbitrary 3D base-world generator.
3. A 20 cm source pitch cannot preserve every feature below that scale. The
   active CI comparison now checks 20 cm against a 40 cm coarser control; it
   does not claim that all 20 cm holes/walls have correct gameplay clearance.
4. Shared-halo and boundary ownership tests validate selected cardinal,
   diagonal and sign-change cases. They do not prove every Surface Nets
   configuration is watertight.
5. No live GPU visual test or target-PC FPS/latency benchmark has been run in
   this session. CPU CI validates contracts and geometry, not hardware speed.

## Acceptance checks

Focused contract:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --resolution-contract-only
```

Spatial-index/shared-halo checks:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --column-index-only
```

Full Raylib test harness:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release
```

The focused tests verify source/render pitch agreement, fixed Step=1, the
6.4 m cell, 50 m default world height, 0.5 m navigation, fragment metadata,
halo equality, spatial-index grouping and feature detection. They are CPU-side
checks and do not replace a live GPU visual test or target-PC profiling.
