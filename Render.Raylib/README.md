# Raylib volumetric terrain renderer

The default application entry point opens the Raylib terrain viewer. The legacy SFML gameplay renderer remains available with `--legacy-sfml`.

## Source data and render resolution

`WorldMap.Voxels` is the authoritative editable three-dimensional scalar field.

- Source density spacing: **0.1 m** on X, Y and Z.
- Edited storage: sparse adaptive **16³** bricks (1.6 m per side).
- Procedural base terrain: **1 m horizontal height anchors**, with height stored in decimetre units and interpolated between anchors.
- Current fixed render sampling: **Step=4**, therefore **0.4 m** between mesh samples on all axes.
- One render cell: **6.4 m**, represented by 16 intervals per axis at the current step.
- Cell capture includes a one-sample halo: **19³** density samples.
- Material IDs are a separate 16-bit channel.

These resolutions are not interchangeable. The source field can store 10 cm edits, but the current surface mesh only evaluates every fourth source sample. Features narrower than roughly 40 cm can disappear or become disconnected after this downsampling. There is currently no low-pass filter before mesh sampling, so aliasing is a known limitation to investigate around narrow cavities, thin walls and exposed terrain edges.

## Surface extraction

The active mesher is **Surface Nets**, not Greedy Meshing.

It samples the signed density field (`density > 0` is solid), places one interpolated vertex in each mixed-sign sample cell, then connects the four incident cell vertices around sign-changing lattice edges. The result is a smooth triangle surface rather than axis-aligned voxel faces.

Each 6.4 m render cell is built independently with a one-sample halo. The halo supplies neighbouring cell vertices at cell boundaries; a grid-edge ownership rule assigns each quad to one render cell to avoid duplicate or omitted boundary geometry. The focused tests cover shared source samples across face, edge and corner neighbours. They do not prove every possible Surface Nets configuration is watertight.

## Spatial traversal and worker pipeline

`VoxelTerrainRenderer` uses a 6.4 m spatial address grid. The renderer:

1. Projects the camera's visible range into a conservative X/Z column rectangle.
2. Uses the vertical potential-cell index to skip empty columns and levels.
3. Tests candidate cell bounds against the camera frustum and view distance.
4. Keeps visible draw candidates separate from the 26-cell neighbour preparation halo.
5. Captures only the local edit bricks needed by the requested cell and its one-sample halo.
6. Builds CPU Surface Nets packets on persistent background workers. Workers do not call Raylib/OpenGL.
7. Accepts completed packets and updates GPU buffers on the render thread.

This branch uses a fixed 0.4 m render step. Adaptive LOD and cutaway rendering are disabled in this path. The 6.4 m address cell is a spatial/indexing unit, not a requirement to allocate a dense 6.4 m volume.

## Terrain edits and GPU cache

The scalar field remains authoritative for CSG edits, material painting, raycasts and navigation queries. The available edit tools include sphere/capsule/box carve and add, paint, smooth, ramp and plane flattening.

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

The separate Heightmap fallback remains available from the terrain settings.

## Persistence

The Raylib viewer restores edited voxel chunks at startup and autosaves after a short idle period, with a final save on exit. Default file: `%LOCALAPPDATA%\RimClone\voxel-terrain.rvx`. Override it with `RIMCLONE_VOXEL_SAVE_PATH`. The file stores sparse edit chunks and is versioned against a fingerprint of the generated base terrain.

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

Focused spatial-index and shared-halo checks:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release -- --column-index-only
```

Full local renderer test harness:

```powershell
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release
```

The branch still has known failures in broader pre-existing adapter-metadata and Surface Nets boundary tests. Passing the focused index/halo tests is not a claim that the full harness passes, nor a replacement for a live GPU visual check on the target machine.

## Build

```powershell
dotnet restore .\RimClone.sln
dotnet build .\RimClone.sln --configuration Release
dotnet run --project .\App\App.csproj --configuration Release
```
