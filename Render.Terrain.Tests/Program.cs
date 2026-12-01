using System.Numerics;
using Core.Map;
using Core.Map.VRage;
using RimClone.Render.Terrain;

internal static class Program
{
    private static int Main()
    {
        try
        {
            ValidateVrageOctreeStorage();

            TerrainMeshPalette palette = new();
            SparseVoxelField field = CreateField();

            VoxelMeshData[] left = BuildTile(field, palette, chunkX: 0);
            VoxelMeshData[] right = BuildTile(field, palette, chunkX: 1);
            ValidateEmptyInteriorDoesNotGenerateMeshes(palette);

            VoxelMeshData[] cut = VoxelChunkMesher.BuildCutSurfaceData(
                field, layer: 20, palette, step: 1);

            try
            {
                MeshSummary leftSummary = ValidatePackets(left, "left");
                MeshSummary rightSummary = ValidatePackets(right, "right");
                MeshSummary cutSummary = ValidatePackets(cut, "cut");

                Require(leftSummary.Vertices > 0, "Left tile produced no surface.");
                Require(rightSummary.Vertices > 0, "Right tile produced no surface.");
                Require(cutSummary.Triangles > 0, "Cut surface produced no triangles.");

                Console.WriteLine(
                    $"PASS SurfaceNets coarseStep=4 samplesPerTile=1331 " +
                    $"left={leftSummary.Vertices}v/{leftSummary.Triangles}t " +
                    $"right={rightSummary.Vertices}v/{rightSummary.Triangles}t " +
                    $"cut={cutSummary.Vertices}v/{cutSummary.Triangles}t");
                return 0;
            }
            finally
            {
                Return(left);
                Return(right);
                Return(cut);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }


    private static void ValidateVrageOctreeStorage()
    {
        const int worldSize = 32_768;
        SparseVoxelOctreeStorage storage = new(worldSize);

        Require(storage.Content.IsUniform, "New content octree is not uniform.");
        Require(storage.Material.IsUniform, "New material octree is not uniform.");
        Require(storage.Flags.IsUniform, "New flags octree is not uniform.");
        Require(storage.Content.AllocatedNodeCount == 1,
            "A uniform world must allocate only the root content node.");

        // A 32768^3 world is represented without allocating a world-sized array.
        storage.SetContent(20_000, 17, 30_000, 255);
        Require(storage.GetContent(20_000, 17, 30_000) == 255,
            "Edited content was not read back.");
        Require(storage.GetContent(19_999, 17, 30_000) == 0,
            "An adjacent unedited voxel changed.");
        Require(storage.Content.AllocatedNodeCount <= 16,
            "One voxel edit expanded more than one root-to-leaf path.");

        // Returning the edited sample to the inherited value must collapse the path.
        storage.SetContent(20_000, 17, 30_000, 0);
        Require(storage.Content.IsUniform &&
                storage.Content.AllocatedNodeCount == 1,
            "Uniform octree path did not collapse after restoring the default value.");

        storage.SetMaterial(100, 8, 100, 12);
        Require(storage.GetMaterial(100, 8, 100) == 12,
            "Material channel did not preserve the native sample.");
        storage.SetMaterial(101, 8, 100, 12);
        storage.SetMaterial(100, 9, 100, 13);
        Require(storage.GetMaterial(100, 8, 100, lod: 1) == 12,
            "Material LOD aggregation did not select the dominant non-null material.");

        storage.SetFlags(100, 8, 100, 0b0001);
        storage.SetFlags(101, 8, 100, 0b0100);
        Require(storage.GetFlags(100, 8, 100, lod: 1) == 0b0101,
            "Flags LOD aggregation did not preserve the union of child flags.");

        byte[] writeRange = { 5, 6, 7, 8, 9, 10, 11, 12 };
        storage.Content.WriteRange(16, 16, 16, 2, 2, 2, writeRange);
        byte[] readRange = new byte[8];
        storage.Content.ReadRange(16, 16, 16, 2, 2, 2, lod: 0, readRange);
        Require(readRange.AsSpan().SequenceEqual(writeRange),
            "Octree range read/write did not preserve sample order.");

        Require(storage.Content.GetRootSummary() == 0,
            "Content root summary should retain the predominant empty volume.");

        Console.WriteLine(
            $"PASS VrageSparseOctree size={worldSize}^3 " +
            $"contentNodes={storage.Content.AllocatedNodeCount} " +
            $"materialNodes={storage.Material.AllocatedNodeCount} " +
            $"flagNodes={storage.Flags.AllocatedNodeCount} " +
            $"contentUniform={storage.Content.IsUniform}");
    }

    private static SparseVoxelField CreateField()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (x, y, z) =>
            {
                float height =
                    31.0f +
                    MathF.Sin(x * 0.07f) * 1.5f +
                    MathF.Cos(z * 0.08f) * 1.0f;

                return (height - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters;
            },
            baseMaterial: static (_, _, _) => (ushort)1);

        // Horizontal tunnel crosses the render-tile boundary at X=3.2 m.
        field.CarveCapsule(
            new Vector3(1.0f, 2.0f, 1.6f),
            new Vector3(5.4f, 2.0f, 1.6f),
            0.8f);

        return field;
    }

    private static VoxelMeshData[] BuildTile(
        SparseVoxelField field,
        TerrainMeshPalette palette,
        int chunkX)
    {
        using VoxelChunkBuildInput input = new(
            field,
            chunkX,
            chunkY: 0,
            chunkZ: 0,
            step: 4,
            cellsPerAxis: 8);

        Require(input.TotalSamples == 1331, "Coarse render capture did not use the expected 11^3 density samples.");

        input.CaptureAll();
        return VoxelChunkMesher.BuildSurfaceData(input, palette);
    }

    private static void ValidateEmptyInteriorDoesNotGenerateMeshes(TerrainMeshPalette palette)
    {
        foreach (float density in new[] { 1f, -1f })
        {
            SparseVoxelField uniform = new(
                width: 96,
                height: 96,
                depth: 96,
                baseDensity: (_, _, _) => density,
                baseMaterial: static (_, _, _) => (ushort)1);

            using VoxelChunkBuildInput input = new(
                uniform,
                chunkX: 1,
                chunkY: 1,
                chunkZ: 1,
                step: 4,
                cellsPerAxis: 8);

            input.CaptureAll();
            VoxelMeshData[] packets = VoxelChunkMesher.BuildSurfaceData(input, palette);
            try
            {
                Require(packets.Length == 0,
                    density > 0f
                        ? "Uniform solid interior generated mesh geometry."
                        : "Uniform air volume generated mesh geometry.");
            }
            finally
            {
                Return(packets);
            }
        }
    }

    private static MeshSummary ValidatePackets(VoxelMeshData[] packets, string label)
    {
        int vertices = 0;
        int indices = 0;

        foreach (VoxelMeshData packet in packets)
        {
            Require(packet.VertexCount > 0, $"{label}: empty packet was returned.");
            Require(packet.IndexCount > 0 && packet.IndexCount % 3 == 0,
                $"{label}: invalid index count.");
            Require(packet.VertexCount <= VoxelChunkMesher.MaximumVerticesPerMesh,
                $"{label}: vertex packet limit exceeded.");
            Require(packet.IndexCount <= VoxelChunkMesher.MaximumIndicesPerMesh,
                $"{label}: index packet limit exceeded.");

            ReadOnlySpan<Vector3> positions = packet.Vertices;
            ReadOnlySpan<Vector3> normals = packet.Normals;
            ReadOnlySpan<ushort> meshIndices = packet.Indices;

            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 p = positions[i];
                Vector3 n = normals[i];

                Require(IsFinite(p), $"{label}: non-finite position.");
                Require(IsFinite(n), $"{label}: non-finite normal.");

                float normalLength = n.Length();
                Require(normalLength is > 0.90f and < 1.10f,
                    $"{label}: non-normalized normal ({normalLength}).");
            }

            foreach (ushort index in meshIndices)
            {
                int localIndex = index - packet.IndexBase;
                Require((uint)localIndex < (uint)packet.VertexCount,
                    $"{label}: index references outside packet.");
            }

            vertices += packet.VertexCount;
            indices += packet.IndexCount;
        }

        return new MeshSummary(vertices, indices / 3);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);

    private static void Return(VoxelMeshData[] packets)
    {
        foreach (VoxelMeshData packet in packets)
            packet.ReturnCpuArrays();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct MeshSummary(int Vertices, int Triangles);
}
