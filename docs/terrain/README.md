# Terrain system — start here

This directory contains the terrain data model, renderer contract, measurable performance requirements and implementation history.

## Active design specification

1. [Surface intermediate specification](surface-intermediate-spec.md) — current decision log, confirmed constraints, open questions, architecture risks and the complete phased implementation plan.
2. [Current implementation baseline](current-baseline.md) — source-grounded description of the existing Raylib code and its limitations.
3. [Performance and buffer contract](performance-contract.md) — existing resource measurements and starting budgets; values must be revalidated against the new packet format and selected source spacing.
4. [Execution roadmap](execution-roadmap.md) — historical implementation roadmap; see the notice at its top before using it.
5. [Target architecture](target-architecture.md) — earlier architecture proposal, retained as technical history and reference.
6. [Phase-1 CI baseline](performance-results/phase-1-ci-baseline.md) — previous CPU geometry/packet results and their limits.
7. [Procedural base raymarch parity](performance-results/procedural-base-raymarch-parity.md) — F10 prototype, exact field sampling, normal parity and known limits.

## Active runtime and working branch

The App entry point uses the Raylib renderer by default. The legacy SFML renderer remains available with `--legacy-sfml`.

Stride is not part of the active build or runtime. Its incomplete experiment is preserved in the historical branch `feature/stride-terrain-renderer`.

Terrain redesign work is being planned on `feature/terrain-render-data-baseline`. Do not implement on `main` or continue the historical Stride branch.

## Current implementation versus target

The existing `SparseVoxelField` uses a 10 cm isotropic lattice. A 20 cm isotropic source lattice is under consideration, but it is not approved until a 10 cm/20 cm geometry and gameplay comparison is completed.

The intended target architecture is:
- authoritative volumetric source data for terrain shape, density, materials and edits;
- a CPU surface builder that extracts the actual solid/air boundary triangles;
- self-contained intermediate packets with geometry and triangle attributes;
- a Raylib renderer with persistent CPU/GPU caches and no redundant uploads;
- independent view effects (cutaway, section cap and fog-of-war) that do not invalidate unchanged terrain geometry.

The surface mesh is the actual renderable boundary geometry, not a low-detail preview. The source volume remains necessary for edits and volumetric occupancy operations.

Older documents remain useful for understanding existing code and test results. When they conflict with `surface-intermediate-spec.md`, the new specification is the active decision log; contradictions must be reconciled before implementation.
