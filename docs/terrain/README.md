# Terrain system — start here

This directory contains the authoritative data model, renderer contract and execution context for RimClone terrain.

## Read in this order

1. [Current implementation baseline](current-baseline.md) — what the Raylib branch actually does today, including limits and known defects.
2. [Target architecture](target-architecture.md) — the chosen data model and rendering pipeline.
3. [Performance and buffer contract](performance-contract.md) — memory ceilings, packet limits, backpressure and overflow behaviour.
4. [Execution roadmap](execution-roadmap.md) — ordered implementation phases, tests and acceptance gates.
5. [Phase-1 CI baseline](performance-results/phase-1-ci-baseline.md) — verified CPU geometry/packet results and their limits.
6. [Procedural base raymarch parity](performance-results/procedural-base-raymarch-parity.md) — F10 prototype, exact field sampling, normal parity and known limits.

## Active runtime

The App entry point uses the Raylib renderer by default. The legacy SFML renderer remains available with \`--legacy-sfml\`.

Stride is not part of the active build or runtime. Its incomplete experiment is preserved in the historical branch \`feature/stride-terrain-renderer\`; do not add Stride dependencies back while working on the authoritative terrain data path.

## Core decision

Keep the current procedural base + sparse editable signed field. Do not replace it with a dense world array, a new voxel database, OpenVDB dependency or an SVO rewrite.

The production target is:

- native 0.1 m field sampling for geometry that is actually built;
- arbitrary editable 3D volume shapes, not a heightmap-only world;
- sparse storage and local CSG edits;
- fixed-resolution geometry extraction, with no distance LOD and no lossy QEM decimation;
- small spatial build tiles and 16-bit-safe mesh packets;
- bounded CPU/GPU memory measured in bytes;
- visibility-driven streaming, cache reuse and transactional mesh replacement.

Camera visibility may decide which exact geometry is needed now. It must never change the source field or substitute a coarser representation.

## Status

These documents are a plan and source-grounded audit, not a claim that every target renderer feature is already implemented. The authoritative voxel field is \`Core/Map/SparseVoxelField.cs\`; the renderer consumes that data and owns only derived mesh/GPU cache state. The normal runtime path is Raylib.

When an older terrain document conflicts with these files, this directory's README, baseline, architecture and performance contract take precedence. Historical notes remain useful for understanding earlier experiments.
