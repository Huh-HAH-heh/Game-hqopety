using Core.Map;
using FlaxEngine;

/// <summary>
/// Runtime integration smoke test backed by the real RimClone Core field.
/// Builds one bounded render page and verifies that an unchanged hash is skipped.
/// The field/page are intentionally small; this is not yet the full world streamer.
/// </summary>
public sealed class TerrainRuntimeBootstrap : Script
{
    private SparseVoxelField _field;
    private FlaxTerrainPage _page;

    public override void OnStart()
    {
        _field = TerrainCoreFieldProbe.CreateField();

        TerrainCoreFieldProbe.BuildPage(
            _field,
            out Float3[] vertices,
            out ushort[] indices,
            out Float3[] normals,
            out Color32[] colors);

        _page = new FlaxTerrainPage();
        _page.Initialize(Actor, "RimClone Core Terrain Page");

        ulong geometryHash = unchecked((ulong)_field.Version);
        bool updated = _page.TryUpdate(
            geometryHash, vertices, indices, normals, colors);
        bool skippedUnchanged = !_page.TryUpdate(
            geometryHash, vertices, indices, normals, colors);

        Debug.Log(
            $"FLAX_CORE_TERRAIN_READY source=SparseVoxelField " +
            $"field={_field.Width}x{_field.Height}x{_field.Depth} " +
            $"editedBricks={_field.ChunkCount} fieldBytes={_field.EstimatedStorageBytes} " +
            $"vertices={_page.VertexCount} triangles={_page.IndexCount / 3} " +
            $"pageBytes={_page.PayloadBytes} meshUpdateSubmissions={_page.UploadSubmissions} " +
            $"firstUpdate={updated} unchangedSkipped={skippedUnchanged}");
    }

    public override void OnDestroy()
    {
        _page?.Dispose();
        _page = null;
        _field = null;
    }
}
