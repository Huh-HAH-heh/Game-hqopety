# VRage-style voxel storage and Stride surface pipeline

Status: **architecture selected; Stage A is committed as an isolated storage primitive with regression cases. Stage B (macro tree + providers + 16³ editable leaves) and runtime migration are not implemented yet.**

Reference: the public, archived Space Engineers 1 source tree from Keen Software House. That archive is from 2022 and is not a claim about every detail of the current commercial game. Read the [integrated Space Engineers terrain model](space-engineers-terrain-model.md) and the [per-file source analyses](space-engineers-storage-files.md), [generation/editing](space-engineers-generation-files.md), [geometry/physics/navigation](space-engineers-geometry-files.md), [render/GPU](space-engineers-render-files.md) and [supporting/environment/legacy](space-engineers-supporting-files.md) before implementing this port.

## 1. Non-negotiable direction

Follow the Space Engineers 1 / VRage storage pipeline instead of extending the current SparseVoxelField sparse-brick design.

The authoritative world is volumetric storage, not a triangle mesh. The renderer consumes a derived triangle mesh. Never make the mesh the only copy of terrain data.

The implementation must preserve:

- arbitrary 3D solid/air topology: tunnels, caves, bridges, arches, overhangs and disconnected masses;
- separately addressable content/density and material channels;
- a path for additional spatial attributes such as gameplay flags, ore/biome/occlusion metadata;
- compact storage for uniform regions, with refinement only where the data changes;
- coarse reads from stored parent summaries;
- local edits that invalidate only affected storage and surface cells;
- triangle output from Dual Contouring, not exposed cube faces.

## 2. What VRage actually does

The reference implementation is not one dense 3D array and not a terrain mesh database. It also has two distinct procedural base paths: asteroid provider uses seeded CSG filled/removed shapes plus macro/detail noise and ore deposits; planet provider uses a spherical base plus six-face height cubemap and separate material/biome/ore rules. Both feed the same storage API. The planet provider should not be described as a general 3D cave SDF; local arbitrary caves/edits live in the editable storage overlay.

Relevant Space Engineers 1 source files:

- Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeStorage.cs
- Sources/Sandbox.Game/Engine/Voxels/Storage/MySparseOctree.cs
- Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeNode.cs
- Sources/Sandbox.Game/Engine/Voxels/Storage/MyMicroOctreeLeaf.cs
- Sources/Sandbox.Game/Engine/Voxels/Storage/MyProviderLeaf.cs
- Sources/Sandbox.Game/Game/World/Generator/MyCompositeShapeProvider.cs
- Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetStorageProvider.cs
- Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs
- Sources/Sandbox.Game/Engine/Voxels/MyVoxelGeometry.cs

### 2.1 Two independent trees

MyOctreeStorage maintains separate node and leaf collections for Content and Material. A content write does not mutate the material tree, and a material paint does not rewrite density.

The RimClone port keeps this Content/Material separation. Important correction: the inspected VRage source has no third game-flags octree next to Content and Material. Occlusion exists as requested data, but in the planet provider it is calculated/read through the material provider. Any RimClone Flags/Ore/Biome channels are a deliberate extension with their own aggregation rules, not a native VRage subsystem.

### 2.2 Compact octree nodes

MyOctreeNode represents eight child regions. Its data layout is:

- one 8-bit child mask;
- eight one-byte child summary values.

A child node is allocated only when the corresponding child region needs refinement. If the child is uniform, its single value is stored directly in the parent and the child node is omitted. When edits make a region uniform again, the subtree can be collapsed.

This is the important storage compression mechanism: a large uniform region does not allocate one entry per voxel.

### 2.3 Macro octree and 16³ editable leaves

VRage separates the large storage tree from its editable leaf representation:

- MyOctreeStorage.LeafLodCount = 4;
- LeafSizeInVoxels = 16;
- an untouched region can remain backed by a data provider;
- an edited leaf is materialized as a MyMicroOctreeLeaf;
- the micro leaf itself uses MySparseOctree to compress uniform 16³ data.

When the user edits only part of a provider-backed leaf, the storage reads the original leaf data, creates an editable micro-octree leaf, and applies the local change. Other untouched regions remain provider-backed.

RimClone must preserve this distinction. A procedural base must not be expanded into a full world-sized array just because one nearby voxel was edited.

### 2.4 Separate aggregation filters

MyOctreeNode does not use one generic average for every channel:

- Content uses a signed-distance-aware reduction. At higher levels it averages; near the isosurface it preserves a signed-distance estimate and scales it for the larger cell size.
- Material uses a histogram and selects the most frequent non-null material.
- There is no third Flags octree in the inspected SE1 storage. Other RimClone channels need explicit reduction rules. A bitwise-OR Flags channel is a project-specific extension, not a feature copied from VRage.

This is why Content and Material must not be merged into a single packed value.

### 2.5 Provider-backed base data

MyProviderLeaf delegates reads to IMyStorageDataProvider, including reads at a requested LOD. The initial world can therefore be procedural or generated from compact base data. Only edited regions need owned micro-octree storage.

The provider is not a second editable world. It is the read-only base source beneath the local editable overlay.

### 2.6 Triangle extraction

MyDualContouringMesher accepts IMyStorage, an LOD and a bounded voxel range, and produces MyIsoMesh.

The correct pipeline is:

1. query Content and Material from the same storage at the requested LOD;
2. run Dual Contouring over that bounded volume;
3. produce vertices, normals, material data and triangle indices;
4. cache the resulting surface cells;
5. invalidate only cells intersecting changed storage bounds (plus the mesher's required border);
6. let the renderer upload changed mesh data.

Do not replace this with cube-face emission or send raw voxel arrays to Stride.

## 3. RimClone implementation stages

### Stage A — sparse octree primitive

**Started in this branch.**

Core/Map/VRage/SparseVoxelOctreeStorage.cs introduces:

- byte-valued sparse octree channels;
- independent Content, Material and Flags channels;
- compact eight-child nodes with a child mask;
- 64-bit packed node IDs matching the VRage MyCellCoord layout (4 LOD bits + 20 bits per axis);
- automatic collapse of uniform child subtrees;
- VRage-style Content reduction;
- dominant non-null Material reduction;
- bitwise-OR Flags reduction;
- root aggregate reads and bounded range reads/writes.

Render.Terrain.Tests includes a large logical-world test: a 32768³ uniform volume starts with one node per channel; editing one sample allocates only its root-to-leaf path; restoring the default value collapses that path.

This stage is a low-level sparse-octree primitive. It is not yet the full MyOctreeStorage macro-tree/provider/micro-leaf system.

### Stage B — macro storage and leaf providers

Implement the complete storage shape:

- power-of-two cubic root bounds, rounded from logical world dimensions;
- macro octree nodes with Content and Material summaries;
- provider-backed untouched regions;
- editable 16³ micro-octree leaves;
- conversion from provider leaf to editable leaf on the first write;
- conversion/collapse back when an entire leaf is uniform and equivalent to the provider;
- bounded range reads at native and coarser LODs;
- local change bounds and revision counters.

If RimClone needs a Flags/Ore/Biome channel, add it as an explicitly documented extension. Its aggregation might be OR, dominant value, weighted blend or provider-derived; do not attribute that third octree to Space Engineers.

### Stage C — migration of the current world

The current SparseVoxelField is preserved as a rollback path until parity is demonstrated.

Migrate in this order:

1. wrap the existing procedural base in a read-only storage provider;
2. move Content and Material edits into macro storage + 16³ editable leaves;
3. preserve CSG, paint, save/load and query semantics;
4. compare native and coarse range reads against the previous field;
5. only then switch WorldMap to the VRage-style storage.

Do not maintain two independently mutable sources of terrain truth after migration.

### Stage D — Dual Contouring

Implement a renderer-neutral VRage-style IMyStorage equivalent and a bounded Dual Contouring mesher.

Required tests:

- flat plane and sloped plane;
- sphere, capsule, box and ramp;
- open tunnel through a storage-leaf boundary;
- arch/overhang with air underneath;
- disconnected solids;
- mixed materials across one surface;
- neighboring mesh cells at the same LOD;
- coarse/fine transition borders;
- density and material edits that invalidate only intersecting surface cells.

The mesher must emit triangle lists with positions, normals and material attributes. It must not emit one quad per exposed voxel face.

### Stage E — Stride renderer

Stride receives only completed mesh packets and bounds.

- preserve the existing Raylib renderer as reference/rollback;
- preserve old camera, mouse controls and UI;
- upload each unchanged mesh revision once;
- replace only changed mesh cells;
- keep CPU mesh and GPU buffer caches with byte-based budgets;
- do not rebuild all terrain because the camera moved.

### Stage F — VRage-style clipmap

After storage and native-resolution Dual Contouring are correct, port the clipmap responsibility: select surface cells at different octree LODs around the camera and maintain parent/child coverage.

The LOD is a rendering representation over the same authoritative storage. It must not change the stored terrain or discard editable detail. Mixed-LOD seams and parent/child handoff are acceptance tests, not optional polish.

## 4. Constraints and non-goals

- No dense Width * Height * Depth allocation.
- No cube-face renderer as the final surface path.
- No QEM as a replacement for the storage hierarchy.
- No camera-dependent mutation of authoritative world data.
- No unbounded queues, scratch arrays or GPU buffer growth.
- No Thread.Sleep, Task.Delay or blocking locks for frame synchronization.
- No repeated GPU upload when the mesh revision/hash is unchanged.
- No destructive replacement of Raylib before Stride parity is proven.

## 5. Acceptance gate

The VRage-style storage is not considered complete until all of these are true:

1. a huge uniform volume has storage proportional to its octree/provider representation, not its voxel count;
2. one local edit allocates only the affected macro path and editable leaf;
3. reading outside the edited region still returns provider data;
4. Content and Material can be changed independently;
5. coarse reads use channel-specific summaries;
6. saving/loading preserves both provider identity/seed and local overrides;
7. Dual Contouring produces correct triangle surfaces for caves and overhangs;
8. neighboring LOD cells have no gaps or double faces;
9. Stride displays the same geometry and controls as the preserved Raylib reference.

Do not mark a stage complete from source inspection alone; run its local regression harness.
