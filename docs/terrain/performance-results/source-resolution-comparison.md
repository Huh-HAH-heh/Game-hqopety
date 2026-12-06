# Source resolution history — 20 cm active vs 40 cm coarse control

**Status:** 20 cm authoritative source pitch selected on `feature/terrain-source-resolution`.
**Branch:** `feature/terrain-source-resolution`
**Test:** `Render.Raylib.Tests/Program.cs::TestSourceResolutionComparison`

## Purpose

Decide whether reducing the authoritative isotropic source grid from 10 cm to 20 cm preserves the terrain features required by RimClone while lowering source sampling and surface extraction cost.

Historical 10 cm/20 cm measurements below informed the resolution choice. The active source, world coordinates and renderer have since moved to 20 cm; save format v4 records the source pitch.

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
- it now sweeps square tunnel cross-sections from 0.1 m to 1.0 m at two grid phases, but still does not cover the complete range of hills, slopes, arches, arbitrary caves, thin wall orientations and brush operations;
- CI timing is diagnostic only; target-PC measurements are required;
- it does not test serialization migration, navigation, collision/support queries or the physical coordinate migration;
- it does not yet compare the 3D output against an independent high-resolution geometric reference.

## Next comparison cases

1. smooth terrain with low- and high-frequency height variation;
2. arch and overhang with different lintel/thickness sizes;
3. **Added to the harness:** square tunnel cross-sections 0.1–1.0 m (source-cell widths 1, 2, 3, 4, 6, 8, 10) at aligned and half-step-offset Y/Z phases;
4. thin walls and openings placed in multiple orientations and both on and between coarse sample planes;
5. small spheres, capsules, boxes and ramps as CSG edits;
6. material boundaries and paint-only changes;
7. save/load and gameplay query parity after a real 20 cm source-grid prototype.

## Results

### Current active builder status — 2026-12-04

The 10 cm/20 cm comparison in `Render.Raylib.Tests::TestSourceResolutionComparison` has been migrated to the active `Render.Terrain.VoxelChunkMesher.BuildSurfaceData` implementation. It now records `SurfacePacket` payload/capacity and validates packet indices, normals, MaterialId and flags. The 14-case tunnel width/phase matrix also uses this same neutral builder.

**No result has been recorded for this migrated test yet.** It is committed for local execution only. The CI measurements below were produced before the Raylib renderer switched from its old mesher to `Render.Terrain`; keep them as historical reference, not as acceptance evidence for the active builder or a reason to change the authoritative source pitch.



### Expanded tunnel-width / grid-phase CI run — 2026-12-04

GitHub Actions run: [47427032292](https://github.com/Huh-HAH-heh/Game-hqopety/actions/runs/47427032292)

The expanded matrix passed all 14 cases:
- square tunnel cross-section widths: 0.1, 0.2, 0.3, 0.4, 0.6, 0.8 and 1.0 m;
- each width tested at an even-aligned phase and at a 10 cm offset phase;
- each tunnel extends along X through the same 6.4 m build region;
- 10 cm source sampling detected all 14 cases;
- 20 cm sampling detected the 0.1 m aligned case and all cases 0.2–1.0 m in both tested phases;
- 20 cm sampling missed only the 0.1 m tunnel shifted between coarse sample planes.

The same run reported:
- 10 cm: 300,763 samples; capture 6.540 ms; meshing 150.096 ms; 223 vertices / 442 triangles;
- 20 cm candidate: 42,875 samples; capture 0.869 ms; meshing 15.442 ms; 59 vertices / 114 triangles;
- sample count -85.7%; mesh payload -73.7%.

**Important interpretation:** the test proves that the mesher detects a tunnel-sized air region at both phases. It does not prove that a 0.2 m opening has a sufficiently accurate shape or enough physical clearance for a character. At 20 cm, an opening can be represented by only one coarse sample across its width. Follow-up tests must measure reconstructed contour dimensions and character capsule clearance against the original 10 cm reference. The minimum *gameplay-safe* tunnel diameter is therefore still undetermined.

### First CI run — 2026-12-04

GitHub Actions run: [47426439184](https://github.com/Huh-HAH-heh/Game-hqopety/actions/runs/47426439184)

The new resolution comparison passed with these measurements:

| Metric | 10 cm | 20 cm candidate | Change |
|---|---:|---:|---:|
| Captured density samples | 300,763 | 42,875 | -85.7% |
| Density capture time | 4.665 ms | 0.400 ms | 11.7× faster |
| Surface build time | 78.194 ms | 5.603 ms | 14.0× faster |
| Vertices | 223 | 59 | -73.5% |
| Triangles | 442 | 114 | -74.2% |
| CPU mesh payload | 0.008 MiB | 0.002 MiB | -73.7% |
| Pooled backing capacity | 0.011 MiB | 0.003 MiB | -72.7% |

Feature checks:
- broad internal tunnel (0.8 m × 0.4 m × 0.8 m): preserved by both;
- deliberately 0.1 m thin air slot between coarse sample planes: detected at 10 cm and lost at 20 cm, as expected;
- packet indices/normals validation: passed for both outputs;
- all existing Raylib CPU geometry/packet tests: passed.

**Second independent CI run:** the standard `.NET build` workflow repeated the same test and returned the same geometry counts (223/442 at 10 cm; 59/114 at 20 cm). Timings were 2.784 → 0.405 ms for capture and 58.713 → 9.371 ms for meshing. The two runs differ in wall-clock timings, as expected on CI, but the output counts and feature checks matched.

**Interpretation:** on this one synthetic enclosed-volume test, the 20 cm sampling path reduced density samples by 85.7%, CPU mesh build time by about 14× and triangle count by about 74%. It also demonstrably loses a 10 cm feature. These values are not a world-wide forecast: the test has a small synthetic mesh and one specific shape/alignment, and CI timings are not target-PC timings.

The result supports continuing the 20 cm prototype; it does **not** authorize changing the authoritative storage yet. Expand the test matrix and run on the target PC before deciding that 20 cm is the final source pitch.

| Run | Status | Notes |
|---|---|---|
| Historical terrain CI, initial | **PASS** | `47426439184`; tested the old Raylib mesher before migration to `Render.Terrain` |
| Historical terrain CI, expanded matrix | **PASS** | `47427032292`; 14 tunnel width/phase cases tested the old Raylib mesher before migration |
| Standard .NET workflow | **PARTIAL / FAILED OUT-OF-SCOPE TESTS** | `47426438949`; solution build, publish, GLSL, and Raylib terrain tests passed; simulation self-tests (20 failures) and Behaviac decision tests failed. No terrain test failed. |
| Active neutral builder local run | Pending | Run the updated `Render.Raylib.Tests` locally; GitHub Actions are not used for terrain tests on this branch |
| Target PC | Not run | Required before final resolution decision |

Do not declare 20 cm accepted solely from the current test matrix. Choose the coarsest spacing that preserves the agreed minimum terrain feature and gameplay correctness.

### Historical 10 cm static-renderer baseline — 2026-12-06

At the earlier head of `feature/terrain-source-resolution` (before the 20 cm decision below), the static Surface Nets renderer used **Step=1** on the 10 cm scalar lattice. The spatial address was 6.4 m, so each render build captured 67³ = 300,763 density samples including the one-sample halo. This is a historical baseline, not the current branch configuration.

GitHub Actions run: [47678447987](https://github.com/Huh-HAH-heh/Game-hqopety/actions/runs/47678447987)

The active neutral mesher reported the following on the same synthetic 6.4 m volume:

| Metric | 10 cm (Step=1) | 20 cm comparison (Step=2) |
|---|---:|---:|
| Captured samples | 300,763 | 42,875 |
| Capture time, focused run | 6.281 ms | 0.815 ms |
| Surface build time, focused run | 82.120 ms | 9.451 ms |
| Vertices | 258 | 66 |
| Triangles | 512 | 128 |
| Mesh payload | 0.011 MiB | 0.003 MiB |

The full geometry suite repeated the same case and measured 8.480 ms / 108.278 ms for the 10 cm capture/build and 0.850 ms / 10.050 ms for the 20 cm comparison. CI wall-clock timings vary; treat **about 80–110 ms per full 6.4 m cell** as an observed CI range for this particular synthetic shape, not as a target-PC guarantee.

The 14-case width/phase matrix passed at 10 cm. The 20 cm comparison lost the 0.1 m tunnel when it was shifted between coarse sample planes. The historical renderer used Step=1; Step=2 was comparison-only at that time. The current 20 cm source-pitch decision is recorded in the final section below.

The native renderer limits the worker pool to at most two simultaneous builds to cap scratch-memory usage. Builds remain asynchronous and camera-local, and the unchanged GPU page cache remains in place. This does not remove the higher CPU cost: **target-PC profiling is still required**, especially during initial visibility and after large edits. The 6.4 m build cell has not yet been subdivided into smaller independently rebuilt mesh tiles.


### Authoritative 20 cm source pitch — 2026-12-06

The project now uses **20 cm as its authoritative isotropic source pitch**, not
merely as a render decimation step.

- `SparseVoxelField.SamplesPerMeter=5`; one source interval is 0.2 m.
- Static Surface Nets uses Step=1 on that source lattice.
- The spatial render/index cell remains 6.4 m: 32 intervals per axis and a
  35³ = 42,875 density capture including the mesher halo.
- Sparse edit bricks remain 16³, now 3.2 m per side. Two brick bands make one
  6.4 m spatial cell.
- Default vertical extent remains 50 m (`DefaultTerrainLayerCount=250`).
- Procedural cave/overhang extents remain 12.8 m / 3.2 m (64 / 16 samples).
- Navigation remains 0.5 m, equivalent to 2.5 source intervals.
- The optional raymarch path and its CPU parity reference use the same pitch.
- Save format v4 records SamplesPerMeter. Previous v2/v3 files are identified
  as 10 cm and rejected instead of being silently reinterpreted. The old
  default save file remains untouched; the viewer uses
  `voxel-terrain-20cm.rvx`.

The active focused comparison now uses the 20 cm source against a 40 cm coarse
control over the same 6.4 m spatial cell:

| Metric | 20 cm active (Step=1) | 40 cm control (Step=2) |
|---|---:|---:|
| Intervals per axis | 32 | 16 |
| Captured samples incl. halo | 42,875 | 6,859 |
| Physical cell edge | 6.4 m | 6.4 m |

These are expected capture sizes, not measured target-PC timings. The new test
must pass in CI before the implementation is considered validated. No target-PC
FPS or live GPU continuity claim is made by a CPU-only CI pass.
