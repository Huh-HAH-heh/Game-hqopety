using NVector3 = System.Numerics.Vector3;
using Core.Map;
using RimClone.Render.Terrain;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering;

internal static class SparseVoxelFieldFactory
{
    // Render at 0.4 m while Core keeps its native editable 0.1 m density field.
    // 16 cells * 0.4 m preserves the same 6.4 m page extent as 64 cells * 0.1 m.
    private const int CellsPerAxis = 16;
    private const int RenderStep = 4;

    private readonly record struct TileStats(
        long CapturedSamples,
        int MeshPages,
        int SurfaceVertices,
        int Triangles);

    public static void Create(Scene scene, Game game, Material terrainMaterial)
    {
        SparseVoxelField field = new(
            width: 128,
            height: 48,
            depth: 128,
            baseDensity: static (x, y, z) =>
            {
                float height =
                    31.0f +
                    MathF.Sin(x * 0.105f) * 2.0f +
                    MathF.Cos(z * 0.087f) * 1.5f +
                    MathF.Sin((x + z) * 0.045f) * 0.8f;

                return (height - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters;
            },
            baseMaterial: static (_, _, _) => (ushort)1);

        // One open tunnel runs across the boundary between the two visible tiles.
        field.CarveCapsule(
            new NVector3(4.0f, 2.0f, 0.35f),
            new NVector3(4.0f, 2.0f, 12.45f),
            0.8f);

        TerrainMeshPalette palette = new();

        TileStats left = BuildTile(scene, game, field, palette, terrainMaterial, 0);
        TileStats right = BuildTile(scene, game, field, palette, terrainMaterial, 1);

        long capturedSamples = left.CapturedSamples + right.CapturedSamples;
        int pages = left.MeshPages + right.MeshPages;
        int vertices = left.SurfaceVertices + right.SurfaceVertices;
        int triangles = left.Triangles + right.Triangles;

        Console.WriteLine(
            $"STRIDE_TERRAIN_READY source=Core.SparseVoxelField " +
            $"mesher=SurfaceNets renderStep={RenderStep} resolution=0.4m " +
            $"tileCells={CellsPerAxis}^3 capturedSamples={capturedSamples} " +
            $"surfaceOnly=true pages={pages} surfaceVertices={vertices} triangles={triangles} " +
            $"cameraCulling=Frustum pageAabb=true backFaceCulling=GPU " +
            $"storageStep=0.1m editedBricks={field.ChunkCount} fieldBytes={field.EstimatedStorageBytes}");
    }

    private static TileStats BuildTile(
        Scene scene,
        Game game,
        SparseVoxelField field,
        TerrainMeshPalette palette,
        Material material,
        int chunkZ)
    {
        using VoxelChunkBuildInput input = new(
            field,
            chunkX: 0,
            chunkY: 0,
            chunkZ,
            step: RenderStep,
            cellsPerAxis: CellsPerAxis);

        input.CaptureAll();
        VoxelMeshData[] packets = VoxelChunkMesher.BuildSurfaceData(input, palette);

        int vertices = 0;
        int triangles = 0;

        try
        {
            for (int i = 0; i < packets.Length; i++)
            {
                VoxelMeshData packet = packets[i];
                Entity page = CreatePage(game, packet, material,
                    $"Terrain Z{chunkZ} Page {i}");
                scene.Entities.Add(page);
                vertices += packet.VertexCount;
                triangles += packet.TriangleCount;
            }

            return new TileStats(input.TotalSamples, packets.Length, vertices, triangles);
        }
        finally
        {
            foreach (VoxelMeshData packet in packets)
                packet.ReturnCpuArrays();
        }
    }

    private static Entity CreatePage(
        Game game,
        VoxelMeshData source,
        Material material,
        string name)
    {
        ReadOnlySpan<System.Numerics.Vector3> sourcePositions = source.Vertices;
        ReadOnlySpan<System.Numerics.Vector3> sourceNormals = source.Normals;
        ReadOnlySpan<byte> sourceColors = source.Colors;
        ReadOnlySpan<ushort> sourceIndices = source.Indices;

        VertexPositionNormalColor[] vertices =
            new VertexPositionNormalColor[source.VertexCount];
        int[] indices = new int[source.IndexCount];

        Vector3 minimum = new(float.MaxValue);
        Vector3 maximum = new(float.MinValue);

        for (int i = 0; i < source.VertexCount; i++)
        {
            System.Numerics.Vector3 p = sourcePositions[i];
            System.Numerics.Vector3 n = sourceNormals[i];

            Vector3 position = new(p.X, p.Y, p.Z);
            Vector3 normal = new(n.X, n.Y, n.Z);
            int colorOffset = i * 4;
            Color color = new(
                sourceColors[colorOffset],
                sourceColors[colorOffset + 1],
                sourceColors[colorOffset + 2],
                sourceColors[colorOffset + 3]);

            vertices[i] = new VertexPositionNormalColor(position, normal, color);
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
        }

        // Stride's custom mesh API accepts 32-bit index buffers. Convert packet-local
        // indices here; the source packets still retain their ushort validation limits.
        for (int i = 0; i < source.IndexCount; i++)
        {
            int localIndex = sourceIndices[i] - source.IndexBase;
            if ((uint)localIndex >= (uint)source.VertexCount)
                throw new InvalidOperationException("Terrain packet index exceeds its local vertex range.");
            indices[i] = localIndex;
        }

        Stride.Graphics.Buffer vertexBuffer =
            Stride.Graphics.Buffer.Vertex.New(game.GraphicsDevice, vertices);
        Stride.Graphics.Buffer indexBuffer =
            Stride.Graphics.Buffer.Index.New(game.GraphicsDevice, indices);

        Mesh mesh = new()
        {
            BoundingBox = new BoundingBox(minimum, maximum),
            Draw = new MeshDraw
            {
                PrimitiveType = PrimitiveType.TriangleList,
                DrawCount = indices.Length,
                IndexBuffer = new IndexBufferBinding(indexBuffer, true, indices.Length),
                VertexBuffers = new[]
                {
                    new VertexBufferBinding(
                        vertexBuffer,
                        VertexPositionNormalColor.Layout,
                        vertices.Length)
                }
            }
        };

        Model model = new()
        {
            BoundingBox = new BoundingBox(minimum, maximum)
        };
        model.Meshes.Add(mesh);
        model.Materials.Add(material);

        Entity entity = new(name)
        {
            new ModelComponent(model)
        };

        return entity;
    }
}
