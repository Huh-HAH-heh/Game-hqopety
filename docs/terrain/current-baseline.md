# Terrain implementation — verified baseline

**Repository:** Huh-HAH-heh/Game-hqopety  
**Branch inspected:** feature/raylib-terrain-renderer  
**Runtime configuration baseline:** 45f86734ef7373be9a6a0160d59dd7256e27ed2e  
**CPU test harness extended through:** 6b5b51cfeaf472802376c5f08a460264dc9e6445  
**GPU byte diagnostics added through:** 3ce9998952e3fac567017d5685d4f4695d302305  
**Base raymarch prototype:** b000ed2488e99ca191f34b19e2c91aecb25216f0  
**Verified parity run:** 46203859368  
**Inspection date:** 2026-11-28

> Historical snapshot of `feature/raylib-terrain-renderer`. Its 10 cm/0.1 m figures predate the active `feature/terrain-source-resolution` branch, which standardizes the authoritative field to 1 m isotropic cells. Use `surface-intermediate-spec.md` for the active resolution decision.

This document records source-level facts. It does not claim that GPU behaviour or target-PC performance was measured during this inspection.

## 1. World dimensions

The current Raylib bootstrap creates a 12 × 12 region world.

- One region: 192 × 192 metres.
- Horizontal world: 2304 × 2304 metres.
- Voxel vertical range: 500 samples × 0.1 m = 50 m.
- Logical field dimensions: 23040 × 500 × 23040 samples.
- Theoretical dense sample count: 265,420,800,000 values.

The dense count is a theoretical coordinate-space size. The code does not allocate a dense array of that size.

The base canyon is generated procedurally from the existing world data. The base density and material are callbacks. The current base source is not yet a universal arbitrary 3D shape description; volumetric overhangs and custom shapes are added through the editable field.

## 2. Authoritative field storage

File: Core/Map/SparseVoxelField.cs

Current source-level properties:

- 0.1 m isotropic voxel spacing.
- Storage brick size: 16 × 16 × 16.
- Density scale: 32; edited density overrides use signed 16-bit values.
- Material identifiers use unsigned 16-bit values and are stored separately from density.
- Unmodified cells are evaluated through procedural base-density and base-material delegates.
- Edited density and material channels begin as sorted sparse entries.
- A channel promotes to a dense values array plus bit mask at 2048 overrides.
- Compact() can demote a channel below 1024 overrides.
- Empty edit bricks are removed.
- Worker snapshots copy edited bricks and expose immutable data to builders.
- Save format version is 3; the loader retains a legacy version-2 path.
- The field already contains CSG-style sphere, capsule, box and ramp operations, painting, smoothing, ray queries, edit history and change bounds.

The field is the source of truth. A rendered mesh is derived/cache data and must never become the only copy of terrain geometry.

Important terminology: the code calls its scalar channel density/SDF. The zero crossing defines the isosurface. Before relying on sphere-tracing step lengths, verify that the magnitude is a conservative distance estimate in the units expected by the ray marcher; sign correctness alone is not enough.

## 3. Active renderer configuration

File: Render.Raylib/VoxelTerrainRenderer.cs

The branch is currently in a temporary full-field acceptance mode:

- Render chunk width: 128 cells per axis.
- Fixed sampling step: 4 source samples.
- Effective sampling interval: 0.4 m.
- One render chunk spans 51.2 m.
- Adaptive LOD is disabled.
- Cutaway and cut-cap generation are disabled.
- Camera frustum culling is disabled in Draw().
- Maximum view distance and viewport dimensions are currently ignored by the terrain candidate path.
- Candidates are collected over the complete field bounds and camera distance only prioritizes build order.
- The worker count is clamped to 1–6, currently derived from half the reported processor count.
- Pending request capacity is 4096. Requests are metadata; density capture arrays are allocated by active workers.
- GPU upload work has a 3 ms per-frame budget.
- The cache uses a fixed chunk-count limit rather than a complete CPU/GPU byte budget.

For the 2304 m base world at fixed Step=4:

- Chunk sample span: 128 × 4 = 512 samples = 51.2 m.
- Horizontal candidate grid: 45 × 45.
- One vertical render band covers the current 50 m height.
- Approximate base-world candidate count: 2025 render chunks, before extra edited vertical volumes.

This is a diagnostic full-coverage mode, not the target streaming policy.

## 4. Active geometry builder

File: Render.Raylib/VoxelChunkMesher.cs

The runtime worker currently calls BuildNaiveSurfaceData.

That builder:
- scans every sampled solid cell in a build chunk;
- checks the six axis neighbours;
- emits one independent quad for every exposed face;
- uses four vertices and six ushort indices per quad;
- does not share vertices or merge adjacent faces;
- does not call Surface Nets or QEM.

The previous BuildSurfaceData implementation remains in the source. It is a Surface Nets implementation with density-gradient normals and a QEM decimation stage. It is not the active worker path at this baseline.

The naive builder is useful as a diagnostic correctness baseline, but its output can grow dramatically on detailed surfaces. It is not an acceptable final high-performance mesher.

At Step=4, features narrower than the 0.4 m sample interval can be skipped. The authoritative field still contains 0.1 m source data, but this renderer configuration does not display all of it.

## 5. Mesh and GPU page limits

Current mesher packet constants:

- Maximum vertices per Mesh packet: 60,000.
- Maximum indices per packet: 270,000.
- Index storage: ushort.

The vertex ceiling is intentionally below the 65,536 addressable values of a 16-bit index. The index count may exceed 65,535 because each index is an independent ushort element; every individual index value must still address a vertex inside that packet.

Current renderer element ceilings:

- Maximum world/page vertices: 48,000,000.
- Maximum total physical GPU-page vertices: 64,000,000.
- Maximum world/page indices: 72,000,000.
- Maximum total physical GPU-page indices: 96,000,000.

Approximate raw payload allowed by the total physical limits:

- Position: 12 bytes per vertex.
- Normal: 12 bytes per vertex.
- Color: 4 bytes per vertex.
- Index: 2 bytes per index.
- 64 million vertices × 28 bytes = 1,792,000,000 bytes.
- 96 million indices × 2 bytes = 192,000,000 bytes.
- Combined: 1,984,000,000 bytes, approximately 1.85 GiB.

This excludes allocator fragmentation, driver overhead, other game assets and temporary upload copies. The current element caps therefore do not constitute a safe memory budget for an ordinary graphics card.

The existing page allocator already tracks live, reserved and physical counts, free ranges, hashes and replacement regions. It supports transactional replacement in important paths. The next implementation must preserve these properties but enforce a byte ceiling, not merely a large element ceiling.

## 6. Temporary CPU memory cost

Current build chunk size is 128³ cells at Step=4.

The density capture has (128 + 3)³ = 2,248,091 float samples, or approximately 8.58 MiB per active worker.

The dormant Surface Nets path allocates per build approximately:
- two int maps for about 130³ cells;
- position and normal Vector3 arrays;
- one material byte array;
- the density capture array.

Its large scratch arrays would approach tens of MiB per worker at this chunk size. They are not allocated by the active naive path, but they matter before reactivating Surface Nets or implementing Dual Contouring.

## 7. Current known risks

1. The full-field candidate collector builds work for regions outside the camera frustum.
2. Step=4 is not native 0.1 m geometry.
3. The active exposed-face builder duplicates vertices and emits excessive geometry.
4. The current GPU caps can permit approximately 1.85 GiB of raw terrain buffer payload.
5. Element-count limits do not account for physical page capacities and fragmentation in bytes.
6. A fixed chunk-count cache limit does not correspond to a predictable memory ceiling.
7. The 128³ build tile causes expensive sampling and large scratch requirements.
8. The renderer log currently identifies the builder as Surface Nets even though the active worker path calls BuildNaiveSurfaceData; correct diagnostics when the mesher path is changed.
9. The target machine's frame-time, CPU memory, GPU memory and upload measurements remain unverified.

## 8. Phase-1 CPU harness additions

File: Render.Raylib.Tests/Program.cs

The deterministic console suite now includes:

- A procedural box-union arch with two supports and a lintel. The test checks that the central opening remains air, the supports and lintel remain solid, the produced surface is genuinely three-dimensional, and every packet/index/normal is valid.
- Shared density halo comparisons across X, Y and Z neighbouring render tiles.
- A solid block ending exactly on an X tile boundary. The test checks the shared plane is emitted once, with no duplicate opposite-facing surface in the adjacent empty tile.
- A 32³ checkerboard worst-case field. It has 16,384 solid samples and 98,304 exposed quads. The exact expected result is 393,216 vertices, 589,824 indices and 196,608 triangles. The result must split into multiple packets without exceeding the 60,000-vertex and 270,000-index limits.
- Pre-cancelled density capture and mesher work.
- Existing flat surface, empty/enclosed field, internal tunnel, cut geometry, interpolation, normal and QEM boundary tests remain in the suite.

Byte counters were added to VoxelChunkBuildInput and VoxelMeshData:

- DensityPayloadBytes: used sample count × 4.
- DensityArrayCapacityBytes: actual rented float-array length × 4.
- CpuPayloadBytes: used vertices × 28 + used indices × 2.
- CpuArrayCapacityBytes: actual backing-array lengths for position, normal, color and index arrays.

The worst-case test also prints density capture time, mesh time, approximate managed allocations during meshing, used payload bytes and actual ArrayPool array capacities. The managed allocation delta is diagnostic, not a peak-memory measurement.

The console harness deliberately does not create a Raylib window. GPU upload, draw time, physical GPU page capacity, driver overhead, staging copies and cache-eviction behaviour are not measured by these CPU tests. They remain explicit runtime acceptance work.


## 9. GPU byte diagnostics added after the baseline

File: Render.Raylib/VoxelTerrainRenderer.cs

The renderer now reports payload estimates using the current vertex layout:

- 28 bytes per vertex: position 12 + normal 12 + RGBA color 4.
- 2 bytes per index: ushort.

Frame diagnostics distinguish:
- live: actual vertices/indices referenced by committed chunk regions;
- reserved: capacities reserved by committed page regions;
- physical: total allocated page buffer capacities;
- free: reusable free ranges plus unused page tails;
- uploadMiB: geometry payload bytes successfully submitted during this frame and lifetime total;
- pageBuffers: number of new page buffers created this frame and lifetime total.

The geometry upload counter no longer counts empty page-buffer creation as a mesh upload. Page buffer creations have a separate counter.

These are payload/capacity estimates derived from the four Raylib Mesh arrays. They do not include OpenGL driver metadata, alignment overhead, hidden staging copies or other non-terrain GPU resources. A live viewer run is still required to verify physical GPU behaviour.


## 11. Experimental full-world procedural base + sparse-edit raymarch

Files:
- Core/Map/WorldMap.cs: CopyBaseSurfaceData exports compact 1 m height/material anchors.
- Core/Map/SparseVoxelField.cs: allocation-free export of non-empty edited 16³ bricks, values and density/material presence masks.
- Render.Raylib/VoxelEditAtlasData.cs: bounded CPU snapshot, packing and open-addressed chunk lookup.
- Render.Raylib/ProceduralBaseRaymarchRenderer.cs: one fullscreen shader pass over base density plus edit overrides.
- Render.Raylib/RaylibTerrainViewer.cs: F10-only experiment toggle.

This remains an isolated renderer experiment, not the active default voxel renderer.

### Base texture

The 2304 × 2304 m world has one compact height/material anchor per 1 m tile. The experiment uploads one 2304 × 2304 RGBA8 texture:

- R/G encode the 16-bit height value.
- B/A encode the 16-bit material ID.
- Raw payload: 21,233,664 bytes = 20.25 MiB.

The texture is refreshed only when Voxels.BaseVersion changes.

### Sparse edit atlas

Only non-empty edited 16³ bricks are packed. A 64 × 64 texel tile represents one 4096-sample brick:

- RGBA8 edit data: signed density short in R/G, material ID ushort in B/A.
- R8 presence texture: bit 0 = density override present; bit 1 = material override present.
- RGBA8 hash-key texture and RG8 slot texture map global brick coordinates to atlas tiles.
- Hashing and slot lookup use the same 32-bit key/hash and 16³ local-index order as the CPU packer.
- Maximum supported edit bricks: 3072. F10 startup refuses larger snapshots rather than silently omitting edits.

At the maximum cap:
- edit data: 48 MiB;
- presence flags: 12 MiB;
- hash lookup: approximately 48 KiB;
- total raw edit texture payload: approximately 60.05 MiB.

The current atlas is rebuilt only when Voxels.Version changes. All replacement textures are created before the previous set is unloaded. A failed build/upload keeps the previous handles alive until the error is reported.

### Density and material sampling

Every ray sample evaluates the eight surrounding 0.1 m base/edit density lattice samples, then applies the same X → Y → Z trilinear interpolation as SparseVoxelField.SampleDensity. At each lattice corner, an explicit density presence bit chooses the signed edit override; an unset bit falls back to the procedural base formula. A zero-valued override remains distinguishable from no override.

The eight corners share four unique XZ base height/slope columns, fetched once and reused for both Y layers. The trilinear gradient is derived from those same eight edited/base density values, so edit geometry participates in the surface normal.

At the hit cell, an explicit material override wins; otherwise the shader reads the base material ID from the compact base texture. Material IDs 2 and 3 use the same sedimentary/ore colors as VoxelChunkMesher.

### CI results

Run 46205723810, tested source revision a7be61decded4f8d59faadc4cfa4bd1502da7fb2:

- base lattice samples: 21,632; mismatches: 0;
- base subvoxel samples: 21,294; mismatches: 0; maximum density error: 0.015236 voxel units (~1.52 mm);
- base corner samples: 170,352; mismatches: 0;
- base normal direction: 21,294; maximum angle error: 0.048° (acceptance limit: 0.5°);
- relative base gradient-length error: 0.0981%;
- sparse export: 4 bricks, 1331 density overrides, 160 material overrides; zero mismatches;
- packed edit atlas: 5 bricks, 1409 density overrides, 164 material overrides; zero density/material mismatches;
- mixed atlas/base interpolation: 7581 subvoxel samples; zero mismatches; maximum error 0;
- zero-valued density override: presence bit preserved;
- empty atlas: zero payload arrays and successful fallback.

The terrain suite ended with RESULT: PASS | failed=0. The full workflow still reported separate simulation and Behaviac failures after the terrain test step.

These are CPU reference and data-pack tests. The headless CI runner does not compile the GLSL string or execute it on a graphics driver.

### F10 behaviour and limitations

F10 toggles the experiment while the viewer menu is closed. It releases the normal voxel renderer and issues one fullscreen draw. Press F10 again to recreate the normal voxel renderer.

While the experiment is active:
- existing sparse edited density and material overrides are rendered through the edit atlas;
- interactive voxel editing remains disabled;
- cutaway remains disabled;
- shader compilation, visual output and GPU performance have not been verified on the target GPU;
- no actual physical-VRAM reading exists.

The log field cpuSubmitMs measures CPU command submission around DrawRectangle, not GPU execution time. The frame summary separately reports estimated base/edit texture payload, edit-brick count and upload counters.

Do not promote this experiment to the default renderer until GLSL execution, camera/surface/cave visual behaviour, live-GPU frame time and physical allocation are validated on the target PC.

## 12. Baseline rule

Do not silently treat this diagnostic baseline as the target design. The roadmap must remove the full-field work queue, replace the active naive mesher, add explicit byte budgets and preserve the sparse field as the only terrain source of truth.
