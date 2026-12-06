# Raylib volumetric terrain renderer

The default application entry point opens the Raylib terrain viewer. The legacy SFML gameplay renderer remains available with `--legacy-sfml`.

## Source data and render resolution

`WorldMap.Voxels` is the authoritative editable three-dimensional scalar field.

- Native source density spacing: **0.2 m** on X, Y and Z (`SamplesPerMeter=5`).
- Static terrain mesh sampling: **Step=1**, exactly one source sample per mesh lattice point (**0.2 m**).
- Spatial render/address cell: **6.4 m**, represented by 32 intervals per axis at Step=1.
- Each cell capture includes a one-sample halo: **35³ = 42,875** density samples (about **0.16 MiB** of float payload, before ArrayPool capacity rounding).
- Edited storage: sparse adaptive **16³** bricks (3.2 m per side).
- Procedural base terrain: **1 m horizontal height anchors**. Height values are stored in 20 cm source-sample units and bilinearly interpolated onto the 20 cm density lattice.
- Navigation deliberately uses a separate **0.5 m** cell grid, derived as 2.5 source intervals per navigation cell.
- Material IDs are a separate 16-bit channel (`ushort`).

The static Surface Nets mesh no longer skips every fourth source sample. CSG edits, base density, mesh sampling, ray queries and fragment snapshots share the same 20 cm coordinate lattice. The 1 m height anchors remain a compact *base generator representation*, not a second voxel pitch: untouched base terrain between anchors is interpolated, while authored 3D edits can exist at the native 10 cm spacing.

## Surface extraction

The active mesher is **Surface Nets**, not Greedy Meshing.

It samples the signed density field (`density > 0` is solid), places one interpolated vertex in each mixed-sign sample cell, then connects the four incident cell vertices around sign-changing lattice edges. The result is a smooth triangle surface rather than axis-aligned voxel faces.

Each 6.4 m render cell is built independently from 32³ density intervals with a one-sample halo. The halo supplies neighbouring cell vertices at cell boundaries; a grid-edge ownership rule assigns each quad to one render cell to avoid duplicate or omitted boundary geometry. Focused tests compare shared source samples across face, edge and corner neighbours. They do not prove every possible Surface Nets configuration is watertight.

## Spatial traversal and worker pipeline

`VoxelTerrainRenderer` uses the same 6.4 m spatial address grid as the vertical potential-cell index. The renderer:

1. Projects the camera's visible range into a conservative X/Z column rectangle.
2. Uses the vertical potential-cell index to skip empty columns and levels.
3. Tests candidate cell bounds against the camera frustum and view distance.
4. Keeps visible draw candidates separate from the 26-cell neighbour preparation halo.
5. Captures only the local edit bricks needed by the requested cell and its one-sample halo.
6. Builds CPU Surface Nets packets on persistent background workers. Native-resolution builds are limited to at most two concurrent workers to cap per-worker mesh scratch memory. Workers do not call Raylib/OpenGL.
7. Accepts completed packets and updates GPU buffers on the render thread.

Adaptive LOD and cutaway rendering are disabled in this path. The 6.4 m address cell is a spatial/indexing unit; the sparse source is not expanded into a dense world array. Step=1 now samples the 20 cm authoritative lattice; one full cell capture has 42,875 scalar samples, so initial visibility and edit latency must still be measured on the target PC.

## Terrain edits, fragments and GPU cache

The scalar field remains authoritative for CSG edits, material painting, raycasts and navigation queries. The available edit tools include sphere/capsule/box carve and add, paint, smooth, ramp and plane flattening.

Detached fragments now use the same neutral `Render.Terrain` Surface Nets implementation as static terrain. Each fragment mesh tile is 16³ source intervals at Step=1 (3.2 m per side); the Raylib adapter preserves 16-bit per-triangle MaterialId and flags. This avoids using a 64³ default build input for a 16³ fragment tile.

When terrain changes, cached render cells whose bounds intersect the edit plus the mesher halo are marked dirty. Unchanged cells keep their GPU mesh. When rebuilt geometry fits the existing indexed GPU ranges, its buffers are updated in place. When topology or capacity changes, only the affected cell's GPU ranges are replaced. This is not yet sub-cell mesh rebuilding: a small edit can still rebuild the affected 6.4 m render cell on the CPU.

GPU pages keep indexed buffers and retain unchanged geometry. Mesh workers never upload or unload GPU resources.

## Viewer controls

- **F3**: cycle edit mode — off, carve sphere, add sphere, paint, smooth, carve/add capsule, carve/add box, carve/add ramp and flatten plane.
- **Left mouse**: apply the selected tool; capsule tools use press/release for endpoints.
- **F4**: cycle material ID.
- **F5 / F6**: decrease / increase brush radius.
- **F7 / F8**: undo / redo the last in-session voxel edit.
- **Shift + right mouse drag**: orbit the camera.
- **Middle mouse drag**: pan.
- **Mouse wheel**: zoom.
- **WASD**: move camera focus.
- **F1 / F2 / C**: focus the lower passage, upper passage or surface cutaway.
- **Q / E**, **PageUp / PageDown**: move the horizontal cut plane.

The separate Heightmap fallback remains available from the terrain settings. It is a legacy presentation path and does not replace the native-resolution voxel Surface Nets renderer.

## Persistence

The Raylib viewer restores edited voxel chunks at startup and autosaves after a short idle period, with a final save on exit. Default file: `%LOCALAPPDATA%\RimClone\voxel-terrain.rvx`. Override it with `RIMCLONE_VOXEL_SAVE_PATH`. The file stores sparse edit chunks and is versioned against a fingerprint of the generated base terrain. Save format v4 records SamplesPerMeter. Previous v2/v3 files implicitly use 10 cm and are rejected on this world rather than silently reinterpreted. The previous default save file is preserved because the viewer writes to `voxel-terrain-20cm.rvx`.

## Diagnostics and logs

When render logging is enabled, every application run receives its own directory:

`logs/<timestamp>-p<process>-<id>/`

The directory contains separate text logs:

- `session.log` — startup, shutdown and configuration.
- `performance.log` — frame summaries and render-pass timings.
- `world.log` — world synchronization, visibility and terrain state.
- `mesh.log` — CPU mesh requests, builds and results.
- `gpu.log` — GPU uploads, updates, evictions and releases.
- `errors.log` — errors and their stack traces.

The default logging mode is `FrameSummary`; `Detailed` and `Trace` remain available when deeper investigation is needed. Detailed categories are rate-limited to avoid flooding the files with repeated events. Logging remains opt-in through the viewer settings.

## Local checks

Run the source/render coordinate contract, fragment parity, shared-halo, spatial-index and source-feature checks:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --resolution-contract-only
```

Run only the spatial-index and shared-halo checks:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --column-index-only
```

Full local renderer test harness:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release
```

The focused contract is CPU-side. It does not replace a live GPU visual test or target-PC profiling. Existing broader adapter-metadata and Surface Nets boundary checks must also be evaluated separately; a passing focused run is not a claim that all historical tests pass.

## Build

```powershell
dotnet restore .\RimClone.sln
dotnet build .\RimClone.sln --configuration Release
dotnet run --project .\App\App.csproj --configuration Release
```
