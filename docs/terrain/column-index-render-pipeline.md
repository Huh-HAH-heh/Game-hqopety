# Horizontal column index and camera-local terrain rendering

Status: first implementation slice on `feature/terrain-column-index-renderer`.
This document records what is implemented, what remains inherited from the current
world model, and what is explicitly not claimed yet.

## Fixed values for this slice

| Concern | Value |
|---|---:|
| Source scalar-field spacing | 0.1 m |
| Render sampling step | 0.4 m (source step 4) |
| Spatial render-cell edge | 6.4 m |
| Render samples per cell edge | 16 |
| Source-sample intervals per spatial cell edge | 64 |
| Existing edit-brick edge | 16 source samples = 1.6 m |
| Edit bricks covered by one spatial cell | 4 x 4 x 4 |
| Neighbour preparation halo | 26 surrounding cells, one cell deep |

The 6.4 m value is a render/addressing unit, not a required allocation size and
not a game-world region. An empty spatial cell has no edit payload.

## What the world stores

The authoritative source remains `Core.Map.SparseVoxelField`:

- A scalar density field sampled at 10 cm.
- Positive density means solid; zero or negative density means air.
- Material IDs are a separate channel (`ushort`).
- Unmodified world samples come from the procedural base sampler.
- Edits are sparse overrides in the existing adaptive 16^3 edit bricks.
- Sparse edit bricks can promote their density/material channels to dense arrays.
- Save format v3 and its v2 migration remain unchanged.

This branch does not replace the existing edit-brick allocator with the earlier
`RegionBrickStore` experiment. The 16^3 bricks remain an internal memory/edit
granularity. They are not the renderer's spatial-cell size and are not exposed as
world-region objects.

## Horizontal and vertical index

The field already had a 64-source-sample horizontal macro index (6.4 m). The
renderer now uses that same X/Z address space.

For each 6.4 m X/Z column:

- The first 64 existing vertical edit-brick bands (each 1.6 m) are read as a
  64-bit mask.
- Four adjacent 1.6 m bands are grouped into one 6.4 m vertical render cell.
- The resulting first 16 vertical render cells are exposed as a 16-bit subset
  of the returned 64-bit mask.
- Above those first 16 levels, edited Y values are indexed by 6.4 m spatial-cell
  level and queried without scanning every 1.6 m edit brick.
- Potential base-surface levels are derived from the cached base-surface range,
  including the existing procedural cave and overhang allowances.

Relevant API:
- `GetPotentialVerticalSpatialCellMask(macroX, macroZ)`
- `HasPotentialVerticalSpatialCell(macroX, macroZ, spatialY)`

The mask represents *potential surface/edited content*, not a statement that every
voxel in the cell is solid. Unmodified samples remain implicit and are evaluated
by the base sampler.

## Renderer traversal

`Render.Raylib.VoxelTerrainRenderer` now:

1. Projects the camera's far plane onto X/Z and obtains a conservative horizontal
   grid rectangle.
2. Iterates only horizontal 6.4 m columns inside that rectangle, clamped to the
   world bounds.
3. Reads that column's vertical spatial-cell mask.
4. Tests candidate cell bounds against the camera frustum and maximum view range.
5. Keeps visible cells in the draw-candidate set.
6. Adds a one-cell, 26-neighbour halo around each visible cell. Neighbours that
   the spatial index marks as empty/non-potential are not sent to mesh workers.
   The halo is not recursively expanded.
7. Builds neighbour meshes for preparation/cache only; they are not automatically
   added to visible draw ranges.

This first version scans the X/Z rectangle of the projected frustum and performs a
conservative cell-sphere test. It is a bounded horizontal grid traversal, not yet
a ray-by-ray DDA traversal. DDA can be evaluated later if profiling shows that
the rectangle scan is material.

## Local surface build and GPU output

Each render cell has 16 x 16 x 16 intervals at a 0.4 m step, covering 6.4 m.
The capture includes the mesher's one-sample halo, so a complete capture is
19^3 float samples (before ArrayPool bucket rounding).

Regular builds now call `CreateChunkSnapshot(cellX, cellY, cellZ, step, 16)`
instead of copying a world-wide edit snapshot for every build request. The local
snapshot contains only the edit bricks intersecting that cell and its halo; base
samples still come from the procedural sampler.

The active CPU surface extractor remains Surface Nets. It emits a triangle
surface packet; the Raylib adapter places the geometry into indexed GPU pages.
The current GPU mesh hash/cache path remains active so unchanged surfaces do not
need a new GPU upload. Visible geometry and neighbour-prepared geometry are kept
separate.

## Current limits — do not mistake these for completed features

1. **The world still has its current vertical coordinate bounds.** The default
   `WorldMap` field is still 500 source samples (50 m) high. The sparse field can
   be expanded upward with `ExpandTo`, and high edited cells are now indexed,
   but this branch does not introduce a negative-Y world origin or downward
   rebasing. Deep caves below the existing lower bound are not yet supported.
2. The current procedural base terrain still derives its primary surface from
   the height-anchor system. The horizontal height anchors are spaced at 1 m;
   their height values are stored in decimetre units and bilinearly interpolated.
   Its current procedural cave allowance is 128 source samples (12.8 m) below
   the surface and its overhang allowance is 32 samples (3.2 m). Arbitrary shapes
   can be created by the 3D edit field, but a general arbitrary 3D *base-world
   generator* is not introduced here.
3. The 10 cm scalar field is authoritative, but the mesh samples it every 40 cm
   (Step=4). The current path does not low-pass filter the density before
   downsampling. Features narrower than 40 cm may disappear; isolated density
   patterns can also alias into small disconnected surface fragments. This is a
   concrete risk for thin walls, narrow voids and exposed terrain edges, not a
   proven explanation for every artifact in a screenshot. Source spacing and
   mesh sampling must therefore remain explicitly distinguished.
4. The one-cell halo and local snapshot tests verify matching shared samples,
   including diagonal samples. They do not by themselves prove every Surface Nets
   boundary case is watertight. The current broad test executable still reports
   two failures in pre-existing adapter-metadata and Surface Nets boundary tests;
   neither is part of the new spatial-index checks, and neither is being hidden.
5. No live GPU visual test or target-PC performance benchmark has been performed
   in this session. CI compiles the Raylib renderer and runs focused CPU-side
   spatial-index/halo tests.

## Acceptance checks

The focused test mode is:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --column-index-only
```

It checks:
- shared source samples across cardinal and diagonal cell boundaries;
- grouping of four 1.6 m vertical edit bands into one 6.4 m spatial level;
- local edit snapshots include local edits and exclude distant edits;
- edits above the first 16 packed vertical levels remain discoverable through
  the high-Y spatial index.

This slice is intentionally not a storage-format migration. It establishes the
camera-local renderer and coarse vertical index while preserving existing saves
and edit operations.
