# Terrain system — start here

This directory contains the authoritative design and execution context for the next RimClone terrain-renderer implementation.

## Read in this order

0. [Space Engineers terrain function map](space-engineers-function-map.md) — source-grounded catalogue of VRage storage, editing, meshing, geometry queries, physics and navigation.
1. [Space Engineers render pipeline](space-engineers-render-pipeline.md) — how clipmap requests become CPU triangles, render-cell batches, GPU buffers and draw calls.
2. [VRage storage port](vrage-storage-port.md) — the independent RimClone implementation plan and acceptance gates.
3. [Stride renderer integration](stride-renderer-integration.md) — migration status, runtime ownership, GPU page contract and acceptance gates.

4. [Current implementation baseline](current-baseline.md) — what the branch actually does today, including limits and known defects.
5. [Target architecture](target-architecture.md) — the chosen data model and rendering pipeline.
6. [Performance and buffer contract](performance-contract.md) — memory ceilings, packet limits, backpressure and overflow behaviour.
7. [Execution roadmap](execution-roadmap.md) — ordered implementation phases, tests and acceptance gates.
8. [Phase-1 CI baseline](performance-results/phase-1-ci-baseline.md) — verified CPU geometry/packet results and their limits.
9. [Procedural base raymarch parity](performance-results/procedural-base-raymarch-parity.md) — F10 prototype, exact field sampling, normal parity and known limits.

## Current decision

The storage direction has changed: implement the Space Engineers 1 / VRage-style volumetric storage pipeline on the dedicated branch `feature/stride-vrage-voxel-storage`.

Use the two Space Engineers analysis documents as the source reference, then read [VRage storage port](vrage-storage-port.md) for RimClone's independent implementation stages. It supersedes the earlier sparse-brick target in [target architecture](target-architecture.md) for the new branch.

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

When an older terrain document conflicts with these files, this directory's README, baseline, architecture and performance contract take precedence. Historical notes remain useful for understanding earlier experiments.
