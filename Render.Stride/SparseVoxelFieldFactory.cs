using Core.Map;
using RimClone.Render.Terrain;
using RimClone.Render.Stride;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering;

internal static class SparseVoxelFieldFactory
{
    internal const int CellsPerAxis = 16;
    internal const int RenderStep = 4;
    internal const int PageSpanSamples = CellsPerAxis * RenderStep;
    private const int VisibleRadiusPages = 6;
    private const int StorageChunksPerPageAxis =
        PageSpanSamples / SparseVoxelField.ChunkSize;

    private readonly record struct TileStats(
        long CapturedSamples,
        int CandidatePages,
        int EmptyPages,
        int MeshPages,
        int SurfaceVertices,
        int Triangles);

    public static void Create(
        Scene scene,
        Game game,
        SparseVoxelField field,
        Material terrainMaterial,
        StridePaletteSettings settingsPalette,
        int centerPageX,
        int centerPageZ)
    {
        TerrainMeshPalette palette = new()
        {
            BaseRock = new TerrainColor(
                (byte)settingsPalette.BaseRock.R,
                (byte)settingsPalette.BaseRock.G,
                (byte)settingsPalette.BaseRock.B,
                255)
        };

        int pageCountX = (field.Width + PageSpanSamples - 1) / PageSpanSamples;
        int pageCountZ = (field.Depth + PageSpanSamples - 1) / PageSpanSamples;
        int firstPageX = Math.Max(0, centerPageX - VisibleRadiusPages);
        int firstPageZ = Math.Max(0, centerPageZ - VisibleRadiusPages);
        int lastPageX = Math.Min(pageCountX - 1, centerPageX + VisibleRadiusPages);
        int lastPageZ = Math.Min(pageCountZ - 1, centerPageZ + VisibleRadiusPages);
        int pageCountY = (field.Height + PageSpanSamples - 1) / PageSpanSamples;

        TileStats total = default;
        for (int pageZ = firstPageZ; pageZ <= lastPageZ; pageZ++)
        for (int pageX = firstPageX; pageX <= lastPageX; pageX++)
        {
            // The Core spatial index stores potential vertical occupancy in 16^3
            // edit-brick units. One render page spans four such bricks per axis.
            ulong verticalMask = field.GetPotentialVerticalChunkMask(
                pageX, pageZ, PageSpanSamples);

            for (int pageY = 0; pageY < pageCountY; pageY++)
            {
                int firstStorageChunkY = pageY * StorageChunksPerPageAxis;
                ulong pageBits = (verticalMask >> firstStorageChunkY) &
                    ((1UL << StorageChunksPerPageAxis) - 1UL);
                if (pageBits == 0)
                    continue;

                TileStats built = BuildPage(
                    scene, game, field, palette, terrainMaterial,
                    pageX, pageY, pageZ);
                total = new TileStats(
                    total.CapturedSamples + built.CapturedSamples,
                    total.CandidatePages + built.CandidatePages,
                    total.EmptyPages + built.EmptyPages,
                    total.MeshPages + built.MeshPages,
                    total.SurfaceVertices + built.SurfaceVertices,
                    total.Triangles + built.Triangles);
            }
        }

        Console.WriteLine(
            $"STRIDE_TERRAIN_READY source=WorldMap.Voxels " +
            $"world={field.Width}x{field.Height}x{field.Depth} " +
            $"renderStep={RenderStep} resolution=0.4m page={CellsPerAxis}^3 " +
            $"candidatePages={total.CandidatePages} emptyPages={total.EmptyPages} " +
            $"meshPages={total.MeshPages} surfaceVertices={total.SurfaceVertices} " +
            $"triangles={total.Triangles} capturedSamples={total.CapturedSamples} " +
            $"surfaceOnly=true verticalIndex=Core.GetPotentialVerticalChunkMask " +
            $"cameraCulling=Stride.Frustum storageStep=0.1m " +
            $"editedBricks={field.ChunkCount} fieldBytes={field.EstimatedStorageBytes} " +
            $"viewPages={firstPageX}:{lastPageX},{firstPageZ}:{lastPageZ}");
    }

    private static TileStats BuildPage(
        Scene scene,
        Game game,
        SparseVoxelField field,
        TerrainMeshPalette palette,
        Material material,
        int pageX,
        int pageY,
        int pageZ)
    {
        using VoxelChunkBuildInput input = new(
            field,
            pageX,
            pageY,
            pageZ,
            step: RenderStep,
            cellsPerAxis: CellsPerAxis);

        input.CaptureAll();
        if (!input.HasPotentialSurface)
            return new TileStats(input.TotalSamples, 1, 1, 0, 0, 0);

        VoxelMeshData[] packets = VoxelChunkMesher.BuildSurfaceData(input, palette);
        int vertices = 0;
        int triangles = 0;

        try
        {
            for (int i = 0; i < packets.Length; i++)
            {
                VoxelMeshData packet = packets[i];
                Entity page = CreatePage(
                    game,
                    packet,
                    material,
                    $"Terrain {pageX}:{pageY}:{pageZ} Page {i}");
                scene.Entities.Add(page);
                vertices += packet.VertexCount;
                triangles += packet.TriangleCount;
            }

            return new TileStats(
                input.TotalSamples, 1, packets.Length == 0 ? 1 : 0,
                packets.Length, vertices, triangles);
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

        for (int i = 0; i < source.IndexCount; i++)
        {
            int localIndex = sourceIndices[i] - source.IndexBase;
            if ((uint)localIndex >= (uint)source.VertexCount)
                throw new InvalidOperationException(
                    "Terrain packet index exceeds its local vertex range.");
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

        return new Entity(name)
        {
            new ModelComponent(model)
        };
    }
}
