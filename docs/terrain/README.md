# Terrain system — start here

This directory contains the authoritative design and execution context for the next RimClone terrain-renderer implementation.

## Space Engineers source model — start here

1. [Integrated terrain model](space-engineers-terrain-model.md) — the whole system: asteroid CSG and planetary cubemap sources, provider/overlay storage, meshing, physics, navigation and clipmap rendering.
2. [Storage and octree files](space-engineers-storage-files.md) — per-file technology of storage API, macro tree, editable leaves, write cache and coordinates.
3. [Generation and editing files](space-engineers-generation-files.md) — per-file technology of asteroid/planet generation, materials, brushes and world entities.
4. [Geometry, physics and navigation files](space-engineers-geometry-files.md) — per-file technology of Dual Contouring, geometry caches, Havok and navmesh.
5. [Render and GPU files](space-engineers-render-files.md) — per-file technology of active clipmap, request protocol, batches, GPU buffers and draw proxies.
6. [Supporting, environment and legacy files](space-engineers-supporting-files.md) — remaining terrain-adjacent files, their role and which similarly named code is inactive.
7. [Voxel HLSL material shaders](space-engineers-voxel-shaders.md) — triplanar projection, material texture arrays, voxel LOD/dithering and depth/GBuffer/forward shader paths.
8. [Native IsoMesher ABI and reuse feasibility](space-engineers-native-iso-mesher.md) — public native exports, x86/x64 split, mesh extraction ABI and an isolated integration probe plan.

## Supporting indexes and implementation plan

9. [Function index](space-engineers-function-map.md) — quick member/method lookup only; it is not the architecture description.
10. [Render flow summary](space-engineers-render-pipeline.md) — compact sequence diagram of the active render path.
11. [VRage storage port](vrage-storage-port.md) — independent RimClone implementation stages and acceptance gates.
12. [Stride renderer integration](stride-renderer-integration.md) — migration status, runtime ownership, GPU page contract and acceptance gates.

13. [Current implementation baseline](current-baseline.md) — what the branch actually does today, including limits and known defects.
14. [Target architecture](target-architecture.md) — the chosen data model and rendering pipeline.
15. [Performance and buffer contract](performance-contract.md) — memory ceilings, packet limits, backpressure and overflow behaviour.
16. [Execution roadmap](execution-roadmap.md) — ordered implementation phases, tests and acceptance gates.
17. [Phase-1 CI baseline](performance-results/phase-1-ci-baseline.md) — verified CPU geometry/packet results and their limits.
18. [Procedural base raymarch parity](performance-results/procedural-base-raymarch-parity.md) — F10 prototype, exact field sampling, normal parity and known limits.

## Current decision

The storage direction has changed: implement the Space Engineers 1 / VRage-style volumetric storage pipeline on the dedicated branch `feature/stride-vrage-voxel-storage`.

Use the integrated model, six per-file analyses, shader analysis and native IsoMesher ABI investigation as the Space Engineers source reference, then read [VRage storage port](vrage-storage-port.md) for RimClone's independent implementation stages. It supersedes the earlier sparse-brick target in [target architecture](target-architecture.md) for the new branch.

The intended pipeline is:

- independent sparse octree channels for Content and Material;
- provider-backed untouched regions;
- 16³ editable micro-octree leaves;
- channel-specific parent aggregation;
- Dual Contouring to triangle meshes;
- cached mesh cells and VRage-style clipmap coverage;
- Stride as renderer only, with the existing Raylib renderer retained as the reference and rollback path.

The existing `feature/stride-terrain-renderer` branch remains the baseline and must not be destructively rewritten until storage, mesher and rendering parity have passed their acceptance gates.

## Status

The documents are a plan and a source-grounded audit, not a claim that the target renderer has already been implemented. The CPU geometry/packet, base-density/normal and sparse-edit atlas parity suites pass. The F10 experiment now samples sparse density/material overrides through a bounded edit atlas, but GLSL execution and GPU performance are not verified on the target GPU. The normal runtime path remains the fixed-step exposed-face renderer.

When a compact summary conflicts with the source-grounded per-file documents and integrated terrain model, prefer the per-file documents and trace back to the linked source path. The function map is only an index.
