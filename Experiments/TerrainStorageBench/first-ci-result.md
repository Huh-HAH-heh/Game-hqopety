# Region-indexed storage prototype — first CI result

Date: 2026-12-05  
Workflow: [Terrain storage prototype / run 47561674432](https://github.com/Huh-HAH-heh/Game-hqopety/actions/runs/47561674432)  
Environment: GitHub Actions Windows Server 2025, .NET SDK 10.0.404

## Functional checks

All checks passed:

- Addressing at brick edges, 192 m region edges and final world coordinates for 16³, 32³ and 64³ bricks.
- Density sparse-to-dense promotion for all three sizes.
- 40,000 deterministic density/material probes per brick size after the same sphere carve/add operations against the existing `SparseVoxelField`.
- Render-owner arithmetic and mesh-limit check for a 1 m base heightfield region.

## Single-run microbenchmark

The same deterministic edit set and 250,000 density probes were run against each implementation.

| Implementation | Edit time | Read time | Read cost | Bricks | Estimated backing/payload |
|---|---:|---:|---:|---:|---:|
| Existing SparseVoxelField 16³ | 89.35 ms | 15.37 ms | 61.5 ns/query | 353 | 2.941 MiB |
| Region pool 16³ | 100.94 ms | 7.60 ms | 30.4 ns/query | 353 | 3.053 MiB |
| Region pool 32³ | 129.01 ms | 12.72 ms | 50.9 ns/query | 90 | 4.065 MiB |
| Region pool 64³ | 152.35 ms | 23.98 ms | 95.9 ns/query | 32 | 8.441 MiB |

The query checksums matched in all four runs: `1159810.16`.

## Interpretation

1. **16³ region pool is the best first read-path candidate.** On this one runner/workload it cut read time from 15.37 ms to 7.60 ms (about 2.0× faster), while edit time increased from 89.35 ms to 100.94 ms (about 13% slower).
2. **32³ reduces brick count by about 74.5%** (353 → 90), but edit time increased about 44% and read time was slower than the 16³ region-pool candidate. It is not a clear winner.
3. **64³ loses this comparison.** It has the fewest brick records, but both edits and reads are slower, and the estimated backing footprint is highest.
4. The memory columns are **not an apples-to-apples physical-memory measurement**. The candidate includes directory arrays and estimated record headers; the current `SparseVoxelField.EstimatedStorageBytes` does not include dictionary/object overhead. These values must not be presented as exact RAM use.
5. This is one microbenchmark run on a hosted runner, not a target-PC performance acceptance result. It covers only sphere carve/add and density sampling near the edited areas.

## Decision after this run

- Do not migrate the active storage or save format yet.
- Keep the regional address directory + flat brick-record pool as the direction to investigate.
- Keep 16³ as the provisional brick size while optimizing edit insertion and measuring actual process allocations.
- Keep 32³ as a candidate only if later large-volume workloads show a clear benefit.
- Reject 64³ for the current design based on this comparison.
- Do not conflate storage brick size with render surface-page size. The active renderer remains unchanged.
- The 144 base-surface owners refer only to the compact 1 m heightfield. Cave walls, overhang undersides and edited volume surfaces still need separately bounded surface pages.

## Next benchmark expansion

1. Repeat runs and measure allocations/GC, not only elapsed time.
2. Add small brush drags, long capsules/tunnels, fill/paint, dense region edits, undo/snapshot and region-crossing edits.
3. Compare sparse insertion strategies (sorted arrays versus append/unsorted entries with a compact/sort phase) without introducing per-voxel object allocation.
4. Add full memory accounting for array capacities, object/dictionary overhead and page directory allocations.
5. Only then freeze brick size and plan save-format migration.
