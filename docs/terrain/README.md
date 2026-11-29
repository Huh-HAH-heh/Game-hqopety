# Terrain system — start here

This directory contains the authoritative terrain design, baseline audit and renderer migration contracts.

## Read in this order

1. [Current implementation baseline](current-baseline.md) — what the Raylib branch actually does today, including limits and known defects.
2. [Target architecture](target-architecture.md) — authoritative field, geometry extraction and build-tile design.
3. [Performance and buffer contract](performance-contract.md) — memory ceilings, packet limits, backpressure and overflow behaviour.
4. [Execution roadmap](execution-roadmap.md) — the existing Raylib implementation roadmap.
5. [Flax renderer integration](flax-renderer-integration.md) — isolated Flax 1.13.2 migration contract, exact responsibilities, resource budgets, API limitations and acceptance gates.
6. [Phase-1 CI baseline](performance-results/phase-1-ci-baseline.md) — verified CPU geometry/packet results and their limits.
7. [Procedural base raymarch parity](performance-results/procedural-base-raymarch-parity.md) — F10 prototype, exact field sampling, normal parity and known limits.

## Core decision

Keep the procedural base + sparse editable signed field as the single authoritative terrain source. Do not replace it with a dense world array, a second voxel database, an OpenVDB dependency or an SVO rewrite.

The world is editable at 0.1 m source spacing and supports arbitrary three-dimensional forms. Geometry is a derived cache. Camera visibility may select which exact geometry is needed now; it must never change source field data or silently substitute a coarser representation.

## Renderer status

- The existing Raylib renderer remains the current runtime baseline and rollback path.
- The Flax experiment is isolated on `feature/flax-terrain-renderer`; it is not the production renderer and has not passed runtime/GPU acceptance yet.
- Flax must receive bounded mesh pages only, never the voxel density volume.
- The documented high-level Flax `Mesh.UpdateMesh` updates one virtual mesh payload; no arbitrary byte-range update is assumed. Unchanged pages must not be updated at all.
- Headless build and actual GPU rendering are separate verification gates.
- No old renderer is removed until Flax passes the real Core field, tunnel, cutaway, partial-update and memory-budget gates.

When an older terrain document conflicts with this README, the baseline, target architecture, performance contract or the Flax-specific integration contract, use the more specific source-grounded document and record the discrepancy rather than silently changing behaviour.
