using Core.Map;
using FlaxEngine;
using NVector3 = System.Numerics.Vector3;

/// <summary>
/// One-page vertical slice backed by the real RimClone Core field.
/// G carves a sphere, Z undoes and Y redoes. Each edit rebuilds only this test page.
/// The production asynchronous/budgeted page scheduler is a later migration phase.
/// </summary>
public sealed class TerrainRuntimeBootstrap : Script
{
    private SparseVoxelField _field;
    private FlaxTerrainPage _page;

    public override void OnStart()
    {
        _field = TerrainCoreFieldProbe.CreateField();
        _page = new FlaxTerrainPage();
        _page.Initialize(Actor, "RimClone Core Terrain Page");

        RebuildPage("initial");
    }

    public override void OnUpdate()
    {
        if (Input.GetKeyDown(KeyboardKeys.G))
        {
            _field.CarveSphere(new NVector3(4.0f, 3.0f, 4.0f), 0.45f);
            RebuildPage("carve");
        }
        else if (Input.GetKeyDown(KeyboardKeys.Z))
        {
            if (_field.Undo())
                RebuildPage("undo");
        }
        else if (Input.GetKeyDown(KeyboardKeys.Y))
        {
            if (_field.Redo())
                RebuildPage("redo");
        }
    }

    public override void OnDestroy()
    {
        _page?.Dispose();
        _page = null;
        _field = null;
    }

    private void RebuildPage(string reason)
    {
        TerrainCoreFieldProbe.BuildPage(
            _field,
            out Float3[] vertices,
            out ushort[] indices,
            out Float3[] normals,
            out Color32[] colors);

        ulong geometryHash = unchecked((ulong)_field.Version);
        bool updated = _page.TryUpdate(
            geometryHash, vertices, indices, normals, colors);

        Debug.Log(
            $"FLAX_CORE_TERRAIN_PAGE reason={reason} source=SparseVoxelField " +
            $"field={_field.Width}x{_field.Height}x{_field.Depth} " +
            $"editedBricks={_field.ChunkCount} fieldBytes={_field.EstimatedStorageBytes} " +
            $"vertices={_page.VertexCount} triangles={_page.IndexCount / 3} " +
            $"pageBytes={_page.PayloadBytes} meshUpdateSubmissions={_page.UploadSubmissions} " +
            $"updated={updated}");
    }
}
