# VRAGE / Space Engineers terrain-storage port

## Decision

RimClone will follow the storage and surface pipeline used by Space Engineers 1 (VRAGE), rather than extend the current sparse override-brick format or invent a second terrain representation.

Reference source: `KeenSoftwareHouse/SpaceEngineers`, archived source tree.

This is an architectural port, not a source-code copy. Names and data layouts may be adapted to .NET 10 and RimClone's existing public API, but the storage behavior must remain equivalent.

## What VRAGE actually does

### 1. One octree per data channel

`MyOctreeStorage` owns two independent macro hierarchies:

- Content: occupancy / signed-distance samples.
- Material: material IDs.

They do not share one mixed payload. Each has its own node map and leaf map, its own aggregation filter, and its own invalidation flags.

A macro node is an eight-way node:

- one 8-bit child mask;
- eight values, one summary per child region;
- a child node is allocated only when that child needs more detail;
- if a child region becomes uniform, the child node is removed and its value is kept in the parent.

Content and material use different filters. Content uses the signed-distance reduction rules. Material uses a histogram / majority rule and ignores the null-material sentinel.

### 2. Macro tree and 16³ leaves

The storage rounds its dimensions to a power-of-two cube. Macro nodes address the large volume. The leaf boundary is 16 voxels per axis:

- `LeafLodCount = 4`;
- `LeafSizeInVoxels = 16`;
- a leaf has a separate content representation and material representation.

A leaf is not automatically a dense 16³ array. The editable leaf type, `MyMicroOctreeLeaf`, contains another sparse octree over those 16³ values. This second tree folds uniform subregions in exactly the same way as the macro tree.

### 3. Provider leaves are part of the storage design

An untouched procedural region is represented by a read-only provider leaf. Reads are evaluated by `IMyStorageDataProvider`; no voxel page is allocated just because the world exists.

When an edit reaches a provider leaf, only the affected path is split. The provider is retained for untouched siblings. The edited 16³ leaf is materialized and stored as a micro-octree.

This is important for RimClone: the existing procedural base sampler must remain the source for untouched terrain. We must not pre-fill the entire 2304 × 2304 × 50 m world.

### 4. Range-based access and cache

VRAGE reads and writes rectangular ranges through `MyStorageData`. The request includes an LOD and data-channel flags. The tree traverses only intersecting branches and fills a contiguous 3D buffer.

The 8³ `VoxelChunk` in `MyStorageBase.Cache` is a temporary read/write cache. It is not the authoritative spatial tree and is not a reason to replace the 16³ micro-octree leaf with 8³ permanent pages.

### 5. Surface extraction and geometry cache

The visible surface is generated from Content samples by `MyDualContouringMesher`, not by rendering voxel cubes.

The mesher:
- requests a range from storage at one LOD;
- reads an extra border around the cell for normal calculation and stitching;
- skips regions known to be entirely empty or full;
- generates triangle positions / connectivity;
- resolves surface materials in a separate pass.

`MyVoxelGeometry` caches geometry cells and invalidates only cells intersecting a changed storage range expanded by the mesher's affected border.

`MyClipmap` is a separate rendering layer. It chooses which geometry cells and LOD levels are requested based on the camera. It must not be mixed into the storage implementation.

## RimClone migration

### Current state on the source branch

The current `feature/stride-terrain-renderer` branch has:

- a procedural base density/material sampler;
- 16³ edit chunks;
- per-channel sorted sparse overrides that promote to dense values plus a presence mask;
- an outer `ConcurrentDictionary` of allocated edit chunks;
- Surface Nets / fixed-step mesh generation for the Stride prototype.

That is not the VRAGE storage architecture. In particular, the current chunk's sparse/dense override arrays do not provide the two-level macro-octree + micro-octree representation.

### Target mapping

| VRAGE | RimClone target |
|---|---|
| `MyOctreeStorage` | `VrageVoxelStorage` |
| Content macro tree | Independent sparse content macro tree |
| Material macro tree | Independent sparse material macro tree |
| `MyOctreeNode` | Packed 8-child node with mask and summaries |
| `MyProviderLeaf` | Read-only procedural base leaf |
| `MyMicroOctreeLeaf` | Editable 16³ micro-octree leaf |
| `MyStorageData` | Caller-owned contiguous range buffer |
| `VoxelChunk` write cache | Bounded 8³ staging cache only if profiling justifies it |
| `MyDualContouringMesher` | Triangle-mesh extraction from Content |
| `MyVoxelGeometry` | Revisioned geometry-cell cache |
| `MyClipmap` | Optional render-side LOD selection after base parity |

The project keeps the public `SparseVoxelField` API during migration so navigation, edits, physics and world generation do not all need to change at once. Internally, it will delegate to the new storage. There must not be two competing authoritative terrain fields.

## Implementation checkpoints

### A. Micro-octree leaf

Implemented on this branch as `VrageVoxelMicroOctree`:

- fixed 16³ address space;
- 8-value packed node payload and 8-bit child mask;
- child allocation only for non-uniform subregions;
- collapsing of a child when its values become uniform again;
- independent Content and Material channel modes;
- VRAGE-style Content reduction and Material majority reduction;
- coarse reads through the stored hierarchy;
- deep cloning for immutable edit snapshots.

The leaf currently exists as an isolated, testable storage component. It is not yet wired into `SparseVoxelField`.

The micro-tree stores the current project's signed `short` density values and `ushort` material IDs. This preserves the existing 0.1 m field precision and current material catalog while porting the VRAGE tree behavior. It is not byte-for-byte save compatible with Space Engineers.

### B. Macro storage

Implemented as an isolated Core component in `VrageVoxelStorage`:

- rounds dimensions to a power-of-two cube;
- keeps independent Content and Material macro trees;
- begins with one procedural provider leaf per channel;
- splits only the provider path touched by a write;
- retains untouched siblings as provider leaves;
- materializes only the affected 16³ leaf through the micro-octree;
- collapses a micro leaf when it becomes uniform and propagates that value upward;
- supports range reads at an LOD and range writes at native resolution.

The macro and micro components are covered by tests in `Render.Terrain.Tests`, including:
- one-point edits and sibling provider preservation;
- split / collapse behavior;
- separate Content and Material trees;
- LOD filtering;
- flat plateau versus irregular surface compression;
- deterministic micro and macro serialization round-trips.

Both storage levels now have validated serialization. The macro save stores provider-leaf markers and edited micro-octrees, not procedural base samples. Its caller must supply the same procedural providers when loading.

They are not yet wired into `SparseVoxelField`; the existing field remains authoritative until migration, undo/redo snapshots and old-save compatibility are implemented together. The C# tests have been added but were not run in this environment because the .NET SDK is unavailable.

Do not create a full-world sample array and do not convert untouched provider ranges into editable leaves.

### C. Migration and persistence

- route `GetDensity` / `GetMaterialId` / edit brushes through the new storage;
- keep one authoritative field;
- preserve existing saves with v2/v3 readers;
- write the new tree format as a new version;
- store micro/macro nodes compactly and deterministically;
- retain undo/redo by cloning only touched leaves and macro paths;
- add tests for transactional load, round-trip, and old-save migration.

### D. Triangle geometry

Port the VRAGE surface path after storage reads are stable:

- Dual Contouring over Content;
- use the requested storage LOD;
- include the same neighbour halo for normals and cell stitching;
- obtain Material separately from the surface pass;
- skip full-air/full-solid cells;
- cache geometry by cell coordinate and data revision;
- invalidate only cells touched by the expanded changed range.

Do not build a second heightmap mesh beside this volume surface.

### E. Stride backend

Only after the Core storage and mesh output are stable:

- feed the same triangle packets to Stride;
- use persistent GPU buffers and revision/hash checks;
- keep old camera, mouse controls and UI;
- compare the exact same CPU mesh packets with the Raylib reference;
- do not add camera-driven Clipmap/LOD until full-world base rendering matches the current Raylib target.

## Acceptance tests

1. Uniform 16³ content and material occupy one micro-octree root node.
2. A localized edit allocates only its path; restoring the old value collapses that path.
3. A smooth plateau stores fewer nodes than a highly irregular region of equal size.
4. Content LOD reads follow signed-distance reduction.
5. Material LOD reads return the majority material, excluding the null material.
6. Reads from an untouched provider region allocate no editable leaf.
7. An edit splits only the intersecting provider path and leaves adjacent siblings provider-backed.
8. Adjacent geometry cells have no cracks or duplicate border triangles.
9. A local edit invalidates only intersecting geometry cells and their required halo.
10. Unchanged geometry does not trigger a GPU mesh upload.

## Non-goals

- Rendering individual voxel cubes.
- Dense world-sized X×Y×Z arrays.
- A custom QEM simplifier as the primary means of reducing terrain information.
- A second independent terrain/heightmap mesh as the authoritative surface.
- Camera-driven LOD as a substitute for compact storage.
- Rebuilding all geometry or GPU buffers after a local edit.
