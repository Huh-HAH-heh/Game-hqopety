# Procedural base + sparse-edit raymarch — parity results and remaining work

**Repository:** Huh-HAH-heh/Game-hqopety  
**Branch:** feature/raylib-terrain-renderer  
**CI run:** 46205723810  
**Tested source revision:** a7be61decded4f8d59faadc4cfa4bd1502da7fb2  
**Current log-only revision after that run:** fb21707092fa3bc0a549e6c3c62cacdd78962909

## Architecture

F10 renders a fullscreen procedural base field plus sparse edited 16³ bricks. The base source uses one 2304 × 2304 RGBA8 anchor texture (20.25 MiB raw payload).

Sparse edits are exported as an allocation-free CPU snapshot and packed into:
- RGBA8 data texture: signed density short + material ID ushort;
- R8 presence texture: density bit + material bit;
- RGBA8 chunk key texture and RG8 slot texture for open-addressed lookup.

One 64 × 64 texture tile stores one 16³ brick. The hard cap is 3072 non-empty bricks. Maximum raw edit texture payload is 48 MiB data + 12 MiB flags + approximately 48 KiB lookup (~60.05 MiB). If the cap is exceeded, F10 initialization fails explicitly; it does not render a partial subset.

The shader uses an explicit presence bit for every edit channel. An absent density bit falls back to procedural base density; an explicit zero density remains an override. The eight surrounding density samples are then trilinearly interpolated exactly like SparseVoxelField.SampleDensity. Material override wins at the hit cell; otherwise the material ID comes from the base anchor texture.

## CPU CI verification

Release build: PASS  
Portable Windows publish: PASS  
Voxel terrain suite: PASS — RESULT: PASS | failed=0

| Check | Samples / values | Mismatches |
|---|---:|---:|
| Base 0.1 m lattice density | 21,632 | 0 |
| Base subvoxel density | 21,294 | 0 |
| Base density corners | 170,352 | 0 |
| Normal direction, maximum angular error 0.048° | 21,294 | 0 |
| Sparse brick export | 4 bricks, 1331 density + 160 material overrides | 0 |
| Packed sparse atlas | 5 bricks, 1409 density + 164 material overrides | 0 |
| Mixed base/edit trilinear samples | 7581 | 0 |
| Explicit zero-density override presence | 1 required sample | preserved |
| Empty edit atlas | zero payload arrays | valid |

The mixed base/edit test compares interpolation of atlas overrides plus procedural fallback with SparseVoxelField.SampleDensity. Maximum error was 0.

The full CI workflow later reported simulation and Behaviac failures. Those are separate from the successful terrain suite.

## What remains unverified

The CI runner is headless. It builds the C# shader host and tests CPU reference data; it does not compile the GLSL string or execute it on the graphics driver.

Still required on the target PC:
- GLSL compilation and sampler/texture format validation;
- visual check of surface orientation, caves, edited holes and material IDs;
- GPU frame time and physical VRAM usage;
- validation that atlas texture replacement remains correct under repeated version changes.

F10 remains experimental. It renders existing sparse edits, but interactive voxel editing and cutaway are disabled. The normal voxel renderer remains the default; F10 again recreates it when leaving the experiment.

The cpuSubmitMs field measures CPU submission around the fullscreen draw, not GPU execution time.
