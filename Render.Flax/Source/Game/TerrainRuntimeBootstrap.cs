using Core.Map;
using FlaxEngine;
using NVector3 = System.Numerics.Vector3;

/// <summary>
/// Runtime smoke test using the extracted production CPU mesher.
/// G carves, Z undoes and Y redoes. Only changed mesh pages are uploaded.
/// </summary>
public sealed class TerrainRuntimeBootstrap : Script
{
    private SparseVoxelField _field;
    private FlaxTerrainTile _tile;

    public override void OnStart()
    {
        _field = TerrainDemoWorld.Create();
        _tile = new FlaxTerrainTile();
        _tile.Rebuild(_field, Actor, 0, 0, 0);

        Debug.Log(
            $"FLAX_TERRAIN_READY source=Core.SparseVoxelField " +
            $"mesher=Render.Terrain.VoxelChunkMesher step=0.1m " +
            $"pages={_tile.PageCount} uploads={_tile.UploadSubmissions} " +
            $"bytes={_tile.UploadedBytes} editedBricks={_field.ChunkCount}");
    }

    public override void OnUpdate()
    {
        if (Input.GetKeyDown(KeyboardKeys.G))
        {
            _field.CarveSphere(new NVector3(4.0f, 3.0f, 4.0f), 0.45f);
            Rebuild("carve");
        }
        else if (Input.GetKeyDown(KeyboardKeys.Z))
        {
            if (_field.Undo())
                Rebuild("undo");
        }
        else if (Input.GetKeyDown(KeyboardKeys.Y))
        {
            if (_field.Redo())
                Rebuild("redo");
        }
    }

    public override void OnDestroy()
    {
        _tile?.Dispose();
        _tile = null;
        _field = null;
    }

    private void Rebuild(string reason)
    {
        int before = _tile.UploadSubmissions;
        long bytesBefore = _tile.UploadedBytes;

        _tile.Rebuild(_field, Actor, 0, 0, 0);

        Debug.Log(
            $"FLAX_TERRAIN_EDIT reason={reason} fieldVersion={_field.Version} " +
            $"editedBricks={_field.ChunkCount} fieldBytes={_field.EstimatedStorageBytes} " +
            $"pages={_tile.PageCount} newUploads={_tile.UploadSubmissions - before} " +
            $"uploadBytes={_tile.UploadedBytes - bytesBefore}");
    }
}
