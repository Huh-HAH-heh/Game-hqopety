using System.Numerics;
using Core.Map;
using RimClone.Render.Terrain;

internal static class Program
{
    private static int Main()
    {
        try
        {
            SparseVoxelField field = CreateField();

            SurfacePacket[] left = BuildTile(field, chunkX: 0);
            SurfacePacket[] right = BuildTile(field, chunkX: 1);
            ValidateEmptyInteriorDoesNotGenerateMeshes();
            ValidateTriangleMaterialBoundary();
            ValidateWideMaterialId();

            SurfacePacket[] cut = VoxelChunkMesher.BuildCutSurfaceData(
                field, layer: 20, step: 1);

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

    private static SurfacePacket[] BuildTile(
        SparseVoxelField field,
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
        return VoxelChunkMesher.BuildSurfaceData(input);
    }

    private static void ValidateTriangleMaterialBoundary()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (_, y, _) =>
                (30.5f - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters,
            baseMaterial: static (x, _, _) => x < 32 ? (ushort)2 : (ushort)3);

        using VoxelChunkBuildInput input = new(
            field,
            chunkX: 0,
            chunkY: 0,
            chunkZ: 0,
            step: 1,
            cellsPerAxis: 64);

        input.CaptureAll();
        SurfacePacket[] packets = VoxelChunkMesher.BuildSurfaceData(input);
        try
        {
            int leftMaterialTriangles = 0;
            int rightMaterialTriangles = 0;

            foreach (SurfacePacket packet in packets)
            {
                ReadOnlySpan<Vector3> positions = packet.Vertices;
                ReadOnlySpan<ushort> indices = packet.Indices;
                ReadOnlySpan<ushort> materials = packet.TriangleMaterials;

                Require(materials.Length == packet.TriangleCount,
                    "MaterialId count must match the triangle count.");

                for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
                {
                    int indexOffset = triangle * 3;
                    int i0 = indices[indexOffset] - packet.IndexBase;
                    int i1 = indices[indexOffset + 1] - packet.IndexBase;
                    int i2 = indices[indexOffset + 2] - packet.IndexBase;
                    Vector3 center =
                        (positions[i0] + positions[i1] + positions[i2]) / 3f;
                    ushort materialId = materials[triangle];

                    if (center.X < 2.5f)
                    {
                        Require(materialId == 2,
                            $"Left terrain triangle has MaterialId={materialId}, expected 2.");
                        leftMaterialTriangles++;
                    }
                    else if (center.X > 4.0f)
                    {
                        Require(materialId == 3,
                            $"Right terrain triangle has MaterialId={materialId}, expected 3.");
                        rightMaterialTriangles++;
                    }
                }
            }

            Require(leftMaterialTriangles > 0,
                "No triangles were attributed to the left terrain material.");
            Require(rightMaterialTriangles > 0,
                "No triangles were attributed to the right terrain material.");

            Console.WriteLine(
                $"PASS Per-triangle MaterialId boundary: left={leftMaterialTriangles} material=2 " +
                $"right={rightMaterialTriangles} material=3");
        }
        finally
        {
            Return(packets);
        }
    }

    private static void ValidateWideMaterialId()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (_, y, _) =>
                (30.5f - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters,
            baseMaterial: static (_, _, _) => (ushort)513);

        using VoxelChunkBuildInput input = new(
            field,
            chunkX: 0,
            chunkY: 0,
            chunkZ: 0,
            step: 1,
            cellsPerAxis: 64);

        input.CaptureAll();
        SurfacePacket[] packets = VoxelChunkMesher.BuildSurfaceData(input);
        try
        {
            int triangles = 0;
            foreach (SurfacePacket packet in packets)
            {
                ReadOnlySpan<ushort> materials = packet.TriangleMaterials;
                Require(materials.Length == packet.TriangleCount,
                    "Wide MaterialId count does not match triangle count.");

                foreach (ushort materialId in materials)
                {
                    Require(materialId == 513,
                        $"16-bit MaterialId was truncated: actual={materialId}, expected=513.");
                    triangles++;
                }
            }

            Require(triangles > 0, "Wide MaterialId test produced no surface triangles.");
            Console.WriteLine($"PASS 16-bit MaterialId preserved: id=513 triangles={triangles}");
        }
        finally
        {
            Return(packets);
        }
    }

    private static void ValidateEmptyInteriorDoesNotGenerateMeshes()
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
            SurfacePacket[] packets = VoxelChunkMesher.BuildSurfaceData(input);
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

    private static MeshSummary ValidatePackets(SurfacePacket[] packets, string label)
    {
        int vertices = 0;
        int indices = 0;

        foreach (SurfacePacket packet in packets)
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
            ReadOnlySpan<ushort> triangleMaterials = packet.TriangleMaterials;
            ReadOnlySpan<ushort> triangleFlags = packet.TriangleFlags;
            Require(triangleMaterials.Length == packet.TriangleCount,
                $"{label}: MaterialId count does not match triangle count.");
            Require(triangleFlags.Length == packet.TriangleCount,
                $"{label}: flags count does not match triangle count.");
            Require(triangleMaterials.IndexOf((ushort)0) < 0,
                $"{label}: generated surface contains an unassigned MaterialId.");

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

    private static void Return(SurfacePacket[] packets)
    {
        foreach (SurfacePacket packet in packets)
            packet.ReturnCpuArrays();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct MeshSummary(int Vertices, int Triangles);
}
