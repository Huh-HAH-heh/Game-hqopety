# Phase 1 — hosted CI CPU baseline

**Date:** 2026-11-28  
**Repository:** Huh-HAH-heh/Game-hqopety  
**Branch:** feature/raylib-terrain-renderer  
**Verified source for the final listed run:** 3ce9998952e3fac567017d5685d4f4695d302305

## Verification

GitHub Actions run 46200284887 completed these steps successfully:

- Release build;
- portable Windows publish;
- terrain geometry and CPU benchmark suite.

The terrain console suite ended with:

    RESULT: PASS | failed=0

The full workflow was marked failed later by unrelated project-wide steps:
- simulation self-tests: PASS=96 FAIL=20;
- Behaviac unit-intent decision tests: failed.

Those failures occur after the terrain suite and are not evidence of a terrain test failure.

## Geometry and packet stress case

Test: TestWorstCasePacketSplitting.

Synthetic input: 32 × 32 × 32 checkerboard, one sample per cell.

Expected and observed output:

| Metric | Expected | Observed |
|---|---:|---:|
| Solid cells | 16,384 | 16,384 |
| Exposed quads | 98,304 | 98,304 |
| Vertices | 393,216 | 393,216 |
| Indices | 589,824 | 589,824 |
| Triangles | 196,608 | 196,608 |
| Mesh packets | More than 1 | 7 |
| Invalid local indices | 0 | 0 |
| Invalid normals | 0 | 0 |

Each packet passed the existing caps: at most 60,000 vertices and 270,000 indices. No geometry was truncated to make the test pass.

## Measurements on the hosted Windows runner

Three completed runs of the same deterministic stress case:

| Source revision | Capture | Meshing | Geometry payload | ArrayPool capacity | Approx. GC allocation |
|---|---:|---:|---:|---:|---:|
| 6b5b51c | 0.855 ms | 14.394 ms | 11.63 MiB | 19.25 MiB | 15.00 MiB |
| 8ea3832 | 0.844 ms | 22.341 ms | 11.63 MiB | 19.25 MiB | 15.00 MiB |
| 3ce9998 | 0.421 ms | 10.054 ms | 11.63 MiB | 19.25 MiB | 15.00 MiB |

Capture and meshing timings vary with the shared CI runner. Do not use them as fixed release thresholds and do not treat them as measurements from the user's PC.

The fixed memory numbers are for this one CPU test case:
- density payload: 0.16 MiB;
- rented density array: 0.25 MiB;
- mesh payload: 11.63 MiB;
- actual rented mesh backing arrays: 19.25 MiB.

managedAllocated is the delta from GC.GetTotalAllocatedBytes around the meshing call. It is not peak process memory and does not include GPU memory or all ArrayPool buckets retained after return.

## Shape and seam tests

The same run also passed:

- shared density halo equality on X, Y and Z: zero mismatches;
- implicit arch union: central opening stayed air, both pillars and lintel stayed solid; geometry had non-zero extents on all three axes;
- chunk-boundary ownership: 2,304 vertices on the one exposed side, zero duplicate opposite-facing vertices in the adjacent empty tile;
- pre-cancelled meshing: cancelled before emitting geometry.

## What this does not prove

This is a CPU test of the temporary exposed-face mesher. It does not validate:

- the planned Surface Nets/Dual Contouring production path;
- real Raylib/OpenGL uploads or draw performance;
- actual driver VRAM use, staging copies or fragmentation;
- cache reuse during camera movement;
- failure handling after a real GPU allocation/upload failure;
- 60 FPS on the target PC.

Renderer-side byte diagnostics have since been added. A live viewer run is still required to capture gpuMiB.live/reserved/physical, uploadMiB, page-buffer creation count, GPU upload milliseconds and draw/frame time.

The full terrain acceptance gate must not be marked complete until that run and GPU failure-path testing are performed.
