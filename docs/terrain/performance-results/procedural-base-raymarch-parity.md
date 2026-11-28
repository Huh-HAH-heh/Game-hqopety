# Procedural base raymarch — parity results and remaining work

**Repository:** Huh-HAH-heh/Game-hqopety  
**Branch:** feature/raylib-terrain-renderer  
**CI run:** 46203859368  
**Verified source:** b000ed2488e99ca191f34b19e2c91aecb25216f0

## Prototype

The procedural base field is represented by a 1 m height/material anchor grid plus deterministic 3D density/noise. The raymarch experiment exports that compact grid through `WorldMap.CopyBaseSurfaceData` and uploads it into a 2304 × 2304 RGBA8 texture.

Raw texture payload: 21,233,664 bytes (20.25 MiB).

F10 selects the experiment; F10 again recreates the normal voxel renderer. The regular renderer remains the default.

## Exact base-density sampling

Each shader ray sample evaluates the eight base-density lattice samples surrounding its 0.1 m position and performs X → Y → Z trilinear interpolation, matching `SparseVoxelField.SampleDensity`.

The eight corner samples share four XZ height/slope columns. Those are fetched once and reused across the two Y layers.

## CI result

Release build: PASS  
Portable Windows publish: PASS  
Voxel terrain suite: PASS — `RESULT: PASS | failed=0`

| Check | Samples | Mismatches | Maximum error |
|---|---:|---:|---:|
| Exact 0.1 m lattice density | 21,632 | 0 | 0.000034 |
| Subvoxel density | 21,294 | 0 | 0.015236 voxel units |
| Eight surrounding density corners | 170,352 | 0 | 0 |
| Normal direction | 21,294 | 0 | 0.048° |

Maximum relative gradient-length error was 0.000981 (0.0981%). The renderer normalizes the gradient, so the normal-direction comparison is the acceptance criterion for lighting orientation. The angle threshold is 0.5°.

These tests compare CPU reference implementations with the authoritative `SparseVoxelField`. They do not execute the GLSL or verify a graphics driver.

## Current limitations

The experiment renders only the procedural base field:
- sparse edited density/material chunks are not rendered;
- material IDs are packed into the texture but not used for shading;
- voxel editing and cutaway are disabled while F10 mode is active;
- shader compilation, visual output and GPU performance have not been verified on the target GPU;
- no actual physical-VRAM reading exists.

The frame log uses `cpuSubmitMs`, which measures CPU command submission around the fullscreen draw, not GPU execution.

Do not promote this experiment to the default renderer until sparse-edit lookup, material shading, cutaway and live-GPU acceptance are implemented and verified.
