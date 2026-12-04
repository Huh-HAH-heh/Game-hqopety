# Stride renderer attempt — archived

**Status: disabled and removed from the active build.**

The Stride renderer is not used by \`App\`, is not referenced by the solution, and is not compiled in the active terrain branch. The default runtime has returned to the Raylib renderer.

The experiment was removed because its implementation only created a fixed set of mesh pages during startup. Camera-driven streaming, edit invalidation, stable GPU mesh reuse and terrain cutaway were not implemented. Repairing this path would have meant continuing the incomplete renderer rather than returning to the authoritative terrain data pipeline.

The original source and its history remain available on the preserved branch:

- [\`feature/stride-terrain-renderer\`](https://github.com/Huh-HAH-heh/Game-hqopety/tree/feature/stride-terrain-renderer)

Do not treat this archive as an implementation guide. Continue terrain work from \`Core/Map/SparseVoxelField.cs\`, the Raylib renderer and the current terrain architecture documents.
