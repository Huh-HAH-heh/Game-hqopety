> **Status note:** the byte-accounting principles and test observations below remain useful, but the packet layout, page dimensions and worker/cache budgets must be revalidated against [surface-intermediate-spec.md](surface-intermediate-spec.md). This file describes prior 10 cm renderer experiments; the active authoritative source pitch is now 1 m isotropic. Do not transfer the historical sampling and timing figures to the active branch.

# Terrain performance and buffer contract

This is the hard resource contract for the target implementation. The first values are conservative starting budgets for profiling, not claims that the current renderer already meets them.

## 1. Goals

- No out-of-range ushort index.
- No packet larger than its Raylib Mesh allocation.
- No page allocation beyond the terrain byte budget.
- No unbounded CPU build backlog.
- No full-world mesh generation just because the world exists.
- No loss of valid visible terrain when a replacement upload cannot be reserved.
- No GPU upload/unload for unchanged geometry.

## 2. Per-packet limits

Current code constants in VoxelChunkMesher:

| Resource | Hard packet limit |
|---|---:|
| Vertices | 60,000 |
| Index elements | 270,000 |
| Index element type | ushort |
| Maximum addressable vertex index | 59,999 |

The 60,000-vertex limit stays below the 65,536 distinct values addressable by ushort. The number of index elements may be greater than 65,535; what matters is that each individual index value is within the packet's vertex range.

The packet writer must check capacities before every append. Overflow closes the current packet and starts another. It must never cast an out-of-range vertex index to ushort.

A representative fully reserved packet payload is:

- 60,000 vertices × 28 bytes (position, normal, RGBA) = 1,680,000 bytes.
- 270,000 indices × 2 bytes = 540,000 bytes.
- Total raw payload = 2,220,000 bytes, approximately 2.12 MiB.

Actual page allocations must be measured using physical capacity, not only used element counts.

## 3. Why current global element caps are unsafe

The inspected code permits up to 64 million physical vertices and 96 million physical indices globally.

At 28 bytes per vertex plus 2 bytes per index this permits approximately 1,984,000,000 bytes, or 1.85 GiB, of raw terrain buffers. This excludes driver allocation overhead, alignment, allocator fragmentation, staging copies and all other graphics resources.

A large element count is not a memory budget. Production limits must be expressed in bytes.

## 4. Initial target budgets

Use these starting limits and make them configurable:

| Budget | Initial hard cap | Notes |
|---|---:|---|
| Physical GPU terrain buffers | 512 MiB | Includes allocated page capacity and free ranges |
| CPU resident terrain mesh cache | 256 MiB | Includes pooled arrays retained for cached meshes |
| In-flight CPU build memory | 64 MiB | Capture + mesher scratch + output not yet uploaded |
| One build result | 8 MiB | If exceeded, split the tile at the same sample step |
| Pending build descriptors | 256 | Metadata only; no density buffers in the queue |
| Active meshing workers | 3 initially | Benchmark 2, 3 and 4 on the target CPU |
| Upload work per frame | 3 ms | Existing starting point; track bytes as well as elapsed time |
| Render tile | 32³ cells, Step=1 | 3.2 m per side at 10 cm |

The physical GPU budget is independent of the per-packet ushort limits. Many packets can share a page system, but their aggregate physical capacity must remain below 512 MiB.

Keep a safety margin for graphics-driver allocations. The first measured implementation should target no more than 80% of the configured physical budget under the acceptance scene.

## 5. Exact size estimates

A 32³ render tile at Step=1 captures 35³ float density samples when one halo sample is included on both sides of the core.

- 35³ = 42,875 floats.
- 42,875 × 4 bytes = 171,500 bytes, approximately 168 KiB.

For one vertex per mixed cell, the core has at most 32³ = 32,768 cell vertices. This fits under the 60,000 packet vertex limit. Indices may still require multiple packets and must be split by both vertex and index capacities.

The existing 128³ tile at Step=4 captures 131³ float samples:

- 131³ = 2,248,091 floats.
- 2,248,091 × 4 bytes = 8,992,364 bytes, approximately 8.58 MiB per active worker.

The dormant current Surface Nets implementation also creates several large per-cell scratch arrays. It must not be re-enabled with 128³ tiles without first reducing tile size and applying an in-flight byte budget.

## 6. Accounting rules

Every allocator reports both live and physical bytes.

CPU accounting includes:
- rented capture arrays by actual array length;
- mesher scratch arrays;
- output vertex, normal, color and index arrays;
- completed worker results waiting for upload;
- CPU copies retained by mesh caches;
- pool-retained capacity.

GPU accounting includes:
- vertex buffers;
- normal buffers;
- color buffers;
- index buffers;
- unused capacity inside allocated pages;
- pending replacement ranges;
- temporary staging allocations where measurable.

For the current interleaved accounting estimate, one vertex costs 28 bytes and one ushort index costs 2 bytes. If a future vertex layout adds UVs, tangents or other attributes, update the accounting formula before changing the allocation limit.

ArrayPool.Shared is a reuse mechanism, not a hard memory ceiling. Any arrays retained in pools must be counted by capacity. If Shared pooling prevents predictable accounting, replace the large terrain scratch arrays with a bounded size-class pool or explicit per-worker reusable buffers.

## 7. Backpressure and overload behaviour

When a budget is nearly full:

1. Stop admitting new low-priority build descriptors.
2. Cancel stale work that is no longer visible or whose revision was superseded.
3. Discard completed CPU results whose request revision is stale.
4. Evict non-visible clean GPU cache entries using byte-based LRU.
5. Coalesce adjacent dirty bounds when several edits occur before a build starts.
6. Defer new uploads until a range becomes available.
7. Preserve the currently displayed valid mesh until a replacement is committed.

If one build result exceeds 8 MiB, split its spatial work into smaller same-resolution tiles. Do not increase Step and do not decimate the geometry to fit.

If the smallest supported build tile still exceeds its budget, record an explicit oversize failure with the field revision, tile coordinates, vertex/index counts and byte estimate. Never silently truncate triangles.

If all budget is occupied by currently visible exact geometry, the renderer must report visible-demand saturation and apply the configured view-distance/streaming policy. It must not allocate past the hard ceiling. No implementation can guarantee arbitrary worst-case visible geometry at constant frame time under finite memory without simplifying or omitting work; that trade-off must be surfaced instead of hidden.

## 8. Upload transaction

A replacement is committed only after the following steps succeed:

- exact counts are known;
- all packet constraints pass;
- all replacement page ranges are reserved within the byte budget;
- Raylib uploads succeed;
- new region metadata is valid.

Only then may the old regions be released. When upload fails, release only the incomplete replacement and retain the old valid region.

For unchanged geometry hashes, skip upload and unload entirely.

## 9. Metrics required in every profiling run

Log at least:

- frame time and render-thread time;
- number of macro regions tested;
- candidate, visible, cached and dirty tiles;
- queued, active, completed, cancelled and stale build jobs;
- capture, classify, mesh and upload milliseconds;
- vertices, indices, packets and triangles built;
- CPU live/physical/pooled bytes;
- GPU live/reserved/physical bytes;
- largest free vertex and index range;
- page count and fragmentation;
- upload failures and deferred uploads;
- unchanged-mesh upload skips;
- cache evictions and reasons.

A test that passes without these counters cannot demonstrate the resource contract.

### Current CPU harness instrumentation

The CPU test harness measures capture and meshing separately on a deterministic 32³ checkerboard field.

It reports:
- used density payload bytes and actual rented float-array capacity;
- capture milliseconds;
- used mesh payload bytes;
- actual ArrayPool backing-array capacity for vertices, normals, colors and indices;
- mesh milliseconds;
- approximate managed allocation delta around meshing;
- packet count, vertex/index/triangle totals and invalid index/normal counts.

These counters do not include the complete process working set, retained capacity inside all shared ArrayPool buckets, GPU driver allocation, GPU staging copies or draw time. They are useful for CPU builder comparison, not a substitute for live renderer profiling.

The checkerboard case deliberately produces many exposed faces to force packet splitting. Expected exact geometry is 98,304 quads, 393,216 vertices, 589,824 indices and 196,608 triangles. Any lower count is a failed test, not an acceptable memory optimization.

Live GPU upload/draw metrics and injected page-allocation failure tests remain pending.


### Renderer-side GPU byte diagnostics

The Raylib renderer now emits the following values in frame and periodic summaries:

- gpuMiB.live: used vertex/index payload belonging to committed chunk regions;
- gpuMiB.reserved: capacities reserved by committed page regions;
- gpuMiB.physical: all allocated GPU page capacities, including free space;
- gpuMiB.free: free ranges plus unused page tails;
- uploadMiB: mesh payload successfully written during the frame and lifetime total;
- pageBuffers: newly allocated page buffers, counted separately from mesh uploads.

The estimate assumes the current Mesh layout: 28 bytes per vertex (position, normal, RGBA) and 2 bytes per ushort index. It is a resource-accounting estimate, not a direct reading of VRAM from the driver. It excludes driver overhead, alignment, other game resources and staging allocations.

The code-level instrumentation is present, but no live Raylib viewer/GPU log has yet been captured. Do not claim a 512 MiB physical-GPU acceptance result from CI's headless CPU test.


### Experimental full-world base + sparse-edit raymarch

F10 now uploads one 2304 × 2304 RGBA8 base anchor texture (20.25 MiB raw payload) plus a sparse edit atlas for non-empty 16³ bricks. One fullscreen draw evaluates the base field and overlays signed density/material overrides at the same 0.1 m lattice samples.

The edit atlas uses:
- RGBA8 data: signed density short + material ID ushort;
- R8 presence flags: separate bits for density and material overrides;
- RGBA8 chunk keys + RG8 atlas slots for bounded open-addressed lookup;
- a hard limit of 3072 edit bricks.

Maximum raw edit texture payload is approximately 60.05 MiB including lookup. The shader falls back to the procedural base if a presence bit is unset; an explicit zero-valued override remains valid.

CPU CI run 46205723810 passed:
- 21,632 lattice samples and 21,294 subvoxel samples: zero mismatches;
- 170,352 base density corners: zero mismatches;
- maximum normal-direction error: 0.048°;
- sparse export: 4 chunks, 1331 density and 160 material overrides, zero mismatches;
- packed atlas: 5 chunks, 1409 density and 164 material overrides, zero mismatches;
- 7581 mixed base/edit subvoxel samples: zero mismatches;
- zero-valued density override presence bit preserved;
- empty edit atlas returns empty payload arrays.

This is not yet a production renderer:
- GLSL compilation/execution and visual output are not verified on the target GPU;
- actual GPU frame time and physical VRAM are unmeasured;
- interactive editing and cutaway remain disabled in F10 mode.

The experiment is not the default path. cpuSubmitMs measures CPU command submission, not GPU execution. Its estimated resource accounting does not include driver overhead or hidden staging allocations.
## 12. Acceptance thresholds

Initial release gate on the target PC:

- no allocation or index overflow during the complete terrain test suite;
- no GPU terrain allocation above 512 MiB;
- no CPU mesh cache above 256 MiB;
- no active build-memory accounting above 64 MiB;
- no unbounded queue growth;
- no repeat upload of unchanged chunks;
- no visible chunk disappearance during successful replacement;
- average frame time under 16.6 ms in the agreed representative scene, with p95 reported separately;
- edit latency and worst-case build time recorded separately from steady-state frame time.

If the thresholds cannot be met, tune the scheduler and representation first. Do not silently lower geometry resolution or change the source data.
