using System.Buffers;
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
            ValidateSharedHalo(field);

            SurfacePacket[] left = BuildTile(field, chunkX: 0);
            SurfacePacket[] right = BuildTile(field, chunkX: 1);
            ValidateEmptyInteriorDoesNotGenerateMeshes();
            ValidateTriangleMaterialBoundary();
            ValidateWideMaterialId();
            ValidateZeroMaterialId();
            ValidatePacketViewOffsets();

            SurfacePacket[] cut = VoxelChunkMesher.BuildCutSurfaceData(
                field,
                layer: 2,
                step: 1,
                sourceVersion: 37,
                baseVersion: 31,
                requestRevision: 29);

            try
            {
                MeshSummary leftSummary = ValidatePackets(left, "left");
                MeshSummary rightSummary = ValidatePackets(right, "right");
                MeshSummary cutSummary = ValidatePackets(cut, "cut");

                Require(leftSummary.Vertices > 0, "Left tile produced no surface.");
                Require(rightSummary.Vertices > 0, "Right tile produced no surface.");
                Require(cutSummary.Triangles > 0, "Cut surface produced no triangles.");
                ValidateSurfaceMetadata(left, chunkX: 0);
                ValidateSurfaceMetadata(right, chunkX: 1);
                ValidateCutMetadata(cut, layer: 2, sourceVersion: 37, baseVersion: 31, requestRevision: 29);
                ValidateCutSectionPreservesTunnel(cut);
                ValidateNoDuplicateTriangles(left, right);

                Console.WriteLine(
                    $"PASS SurfaceNets nativeStep=1 samplesPerTile=6859 " +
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
                    6.2f +
                    MathF.Sin(x * 0.35f) * 0.3f +
                    MathF.Cos(z * 0.4f) * 0.2f;

                return (height - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters;
            },
            baseMaterial: static (_, _, _) => (ushort)1);

        // Horizontal tunnel crosses the native 1 m render-tile boundary at X=16 m.
        field.CarveCapsule(
            new Vector3(13.8f, 2.0f, 1.6f),
            new Vector3(18.2f, 2.0f, 1.6f),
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
            step: 1,
            cellsPerAxis: 16,
            sourceVersion: 19,
            baseVersion: 23,
            requestRevision: 17);

        Require(input.TotalSamples == 6859, "Native render capture did not use the expected 19^3 density samples.");

        input.CaptureAll();
        return VoxelChunkMesher.BuildSurfaceData(input);
    }

    private static void ValidateSurfaceMetadata(
        SurfacePacket[] packets,
        int chunkX)
    {
        Require(packets.Length > 0, "Metadata validation received no surface packets.");
        foreach (SurfacePacket packet in packets)
        {
            SurfacePacketMetadata metadata = packet.Metadata;
            Require(metadata.ChunkX == chunkX,
                $"Surface metadata chunk X mismatch: {metadata.ChunkX}.");
            Require(metadata.ChunkY == 0 && metadata.ChunkZ == 0,
                "Surface metadata chunk coordinates are incorrect.");
            Require(metadata.OriginX == chunkX * 16 &&
                    metadata.OriginY == 0 &&
                    metadata.OriginZ == 0,
                "Surface metadata origin is incorrect.");
            Require(metadata.Step == 1 && metadata.CellsPerAxis == 16,
                "Surface metadata sampling scale is incorrect.");
            Require(metadata.SourceVersion == 19 &&
                    metadata.BaseVersion == 23 &&
                    metadata.RequestRevision == 17,
                "Surface metadata source/base/request revisions are incorrect.");
            Require(metadata.MesherVersion == VoxelChunkMesher.MesherVersion,
                "Surface metadata mesher version is incorrect.");
            Require(!metadata.IsCutSurface && metadata.CutLayer == -1,
                "Regular surface packet was tagged as a cut surface.");
        }
    }

    private static void ValidateCutMetadata(
        SurfacePacket[] packets,
        int layer,
        long sourceVersion,
        long baseVersion,
        long requestRevision)
    {
        Require(packets.Length > 0, "Cut metadata validation received no packets.");
        foreach (SurfacePacket packet in packets)
        {
            SurfacePacketMetadata metadata = packet.Metadata;
            Require(metadata.IsCutSurface && metadata.CutLayer == layer,
                "Cut packet metadata does not identify the requested section.");
            Require(metadata.Step == 1 && metadata.OriginY == layer,
                "Cut packet metadata contains an incorrect slice coordinate.");
            Require(metadata.SourceVersion == sourceVersion &&
                    metadata.BaseVersion == baseVersion &&
                    metadata.RequestRevision == requestRevision,
                "Cut packet metadata source/base/request revisions are incorrect.");
            Require(metadata.MesherVersion == VoxelChunkMesher.MesherVersion,
                "Cut packet metadata mesher version is incorrect.");
        }
    }

    private static void ValidateCutSectionPreservesTunnel(SurfacePacket[] packets)
    {
        // Cut rectangles are greedily merged, so triangle centroids may be far
        // from a covered point. Test geometric coverage instead of centroid location.
        Vector3 solidProbe = new(16.0f, 0f, 3.0f);
        Vector3 tunnelProbe = new(16.0f, 0f, 1.6f);
        bool hasSolidCap = false;
        bool filledTunnelInterior = false;

        foreach (SurfacePacket packet in packets)
        {
            ReadOnlySpan<Vector3> vertices = packet.Vertices;
            ReadOnlySpan<ushort> indices = packet.Indices;

            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector3 a = vertices[indices[i] - packet.IndexBase];
                Vector3 b = vertices[indices[i + 1] - packet.IndexBase];
                Vector3 c = vertices[indices[i + 2] - packet.IndexBase];

                hasSolidCap |= TriangleContainsPointXZ(solidProbe, a, b, c);
                filledTunnelInterior |= TriangleContainsPointXZ(tunnelProbe, a, b, c);
            }
        }

        Require(hasSolidCap,
            "The neutral cut builder did not cover solid terrain outside the tunnel.");
        Require(!filledTunnelInterior,
            "The neutral cut builder filled the tunnel opening.");
    }

    private static bool TriangleContainsPointXZ(
        Vector3 point,
        Vector3 a,
        Vector3 b,
        Vector3 c)
    {
        static float Cross(Vector3 from, Vector3 to, Vector3 point) =>
            (to.X - from.X) * (point.Z - from.Z) -
            (to.Z - from.Z) * (point.X - from.X);

        const float epsilon = 1e-5f;
        float ab = Cross(a, b, point);
        float bc = Cross(b, c, point);
        float ca = Cross(c, a, point);

        return (ab >= -epsilon && bc >= -epsilon && ca >= -epsilon) ||
               (ab <= epsilon && bc <= epsilon && ca <= epsilon);
    }

    private static void ValidateSharedHalo(SparseVoxelField field)
    {
        using VoxelChunkBuildInput left = new(
            field, chunkX: 0, chunkY: 0, chunkZ: 0,
            step: 4, cellsPerAxis: 8);
        using VoxelChunkBuildInput right = new(
            field, chunkX: 1, chunkY: 0, chunkZ: 0,
            step: 4, cellsPerAxis: 8);

        left.CaptureAll();
        right.CaptureAll();

        for (int z = -1; z <= 9; z++)
        for (int y = -1; y <= 9; y++)
        {
            Require(
                left.GetDensity(8, y, z) == right.GetDensity(0, y, z),
                $"Shared boundary density differs at y={y}, z={z}.");
            Require(
                left.GetDensity(9, y, z) == right.GetDensity(1, y, z),
                $"Shared halo density differs at y={y}, z={z}.");
            Require(
                left.GetMaterialId(8, y, z) == right.GetMaterialId(0, y, z),
                $"Shared boundary material differs at y={y}, z={z}.");
        }
    }

    private static void ValidateNoDuplicateTriangles(
        SurfacePacket[] left,
        SurfacePacket[] right)
    {
        HashSet<TriangleKey> leftTriangles = new();
        foreach (SurfacePacket packet in left)
            AddTriangleKeys(packet, leftTriangles, rejectDuplicates: true);

        HashSet<TriangleKey> rightTriangles = new();
        foreach (SurfacePacket packet in right)
            AddTriangleKeys(packet, rightTriangles, rejectDuplicates: true);

        int duplicateCount = 0;
        foreach (TriangleKey triangle in rightTriangles)
            if (leftTriangles.Contains(triangle))
                duplicateCount++;

        Require(duplicateCount == 0,
            $"Adjacent chunks generated {duplicateCount} identical triangles.");
    }

    private static void AddTriangleKeys(
        SurfacePacket packet,
        HashSet<TriangleKey> destination,
        bool rejectDuplicates)
    {
        ReadOnlySpan<Vector3> vertices = packet.Vertices;
        ReadOnlySpan<ushort> indices = packet.Indices;
        for (int i = 0; i < indices.Length; i += 3)
        {
            Vector3 a = vertices[indices[i] - packet.IndexBase];
            Vector3 b = vertices[indices[i + 1] - packet.IndexBase];
            Vector3 c = vertices[indices[i + 2] - packet.IndexBase];
            TriangleKey key = MakeTriangleKey(a, b, c);
            bool added = destination.Add(key);
            if (rejectDuplicates && !added)
                throw new InvalidOperationException("A packet contains a duplicate triangle.");
        }
    }

    private static TriangleKey MakeTriangleKey(Vector3 a, Vector3 b, Vector3 c)
    {
        if (Compare(a, b) > 0) (a, b) = (b, a);
        if (Compare(b, c) > 0) (b, c) = (c, b);
        if (Compare(a, b) > 0) (a, b) = (b, a);
        return new TriangleKey(a, b, c);
    }

    private static int Compare(Vector3 a, Vector3 b)
    {
        int result = a.X.CompareTo(b.X);
        if (result != 0) return result;
        result = a.Y.CompareTo(b.Y);
        return result != 0 ? result : a.Z.CompareTo(b.Z);
    }

    private static void ValidateTriangleMaterialBoundary()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (_, y, _) =>
                (30.5f - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters,
            baseMaterial: static (x, _, _) => x < 16 ? (ushort)2 : (ushort)3);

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

                    if (center.X < 14.0f)
                    {
                        Require(materialId == 2,
                            $"Left terrain triangle has MaterialId={materialId}, expected 2.");
                        leftMaterialTriangles++;
                    }
                    else if (center.X > 18.0f)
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

            int triangleCount = 0;
            foreach (SurfacePacket packet in packets)
                triangleCount += packet.TriangleCount;

            Vector3[] soupVertices = new Vector3[triangleCount * 3];
            Vector3[] soupNormals = new Vector3[triangleCount * 3];
            ushort[] soupMaterials = new ushort[triangleCount];
            ushort[] soupFlags = new ushort[triangleCount];
            int copiedVertices = VoxelChunkMesher.CopyTriangleSoup(
                packets,
                soupVertices,
                soupNormals,
                soupMaterials,
                soupFlags);

            Require(copiedVertices == triangleCount * 3,
                "Triangle-soup export copied an unexpected vertex count.");

            int soupLeftTriangles = 0;
            int soupRightTriangles = 0;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int offset = triangle * 3;
                Vector3 center =
                    (soupVertices[offset] +
                     soupVertices[offset + 1] +
                     soupVertices[offset + 2]) / 3f;

                if (center.X < 14.0f)
                {
                    Require(soupMaterials[triangle] == 2,
                        "Triangle-soup export lost the left MaterialId.");
                    soupLeftTriangles++;
                }
                else if (center.X > 18.0f)
                {
                    Require(soupMaterials[triangle] == 3,
                        "Triangle-soup export lost the right MaterialId.");
                    soupRightTriangles++;
                }

                Require(soupFlags[triangle] == 0,
                    "Triangle-soup export changed the per-triangle flags.");
            }

            Require(soupLeftTriangles == leftMaterialTriangles &&
                    soupRightTriangles == rightMaterialTriangles,
                "Triangle-soup export changed the per-material triangle counts.");

            Console.WriteLine(
                $"PASS Per-triangle MaterialId boundary: left={leftMaterialTriangles} material=2 " +
                $"right={rightMaterialTriangles} material=3 soup={copiedVertices / 3} triangles");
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

    private static void ValidateZeroMaterialId()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (_, y, _) =>
                (30.5f - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters,
            baseMaterial: static (_, _, _) => (ushort)0);

        using VoxelChunkBuildInput input = new(
            field, chunkX: 0, chunkY: 0, chunkZ: 0,
            step: 1, cellsPerAxis: 64);

        input.CaptureAll();
        SurfacePacket[] packets = VoxelChunkMesher.BuildSurfaceData(input);
        try
        {
            int triangles = 0;
            foreach (SurfacePacket packet in packets)
            foreach (ushort materialId in packet.TriangleMaterials)
            {
                Require(materialId == 0,
                    $"Zero MaterialId changed during surface build: {materialId}.");
                triangles++;
            }

            Require(triangles > 0, "Zero MaterialId test produced no surface triangles.");
            Console.WriteLine($"PASS zero MaterialId preserved: triangles={triangles}");
        }
        finally
        {
            Return(packets);
        }
    }

    private static void ValidatePacketViewOffsets()
    {
        Vector3[] vertices = ArrayPool<Vector3>.Shared.Rent(6);
        Vector3[] normals = ArrayPool<Vector3>.Shared.Rent(6);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(6);
        ushort[] materials = ArrayPool<ushort>.Shared.Rent(2);
        ushort[] flags = ArrayPool<ushort>.Shared.Rent(2);

        for (int i = 0; i < 6; i++)
        {
            vertices[i] = new Vector3(i, 0f, 0f);
            normals[i] = Vector3.UnitY;
            indices[i] = (ushort)i;
        }
        materials[0] = 11;
        materials[1] = 29;
        flags[0] = 0x0002;
        flags[1] = 0x0040;

        SurfacePacketMetadata metadata = new(
            ChunkX: 3,
            ChunkY: 2,
            ChunkZ: 1,
            OriginX: 96,
            OriginY: 64,
            OriginZ: 32,
            Step: 4,
            CellsPerAxis: 16,
            SourceVersion: 31,
            BaseVersion: 37,
            RequestRevision: 41,
            MesherVersion: VoxelChunkMesher.MesherVersion,
            CutLayer: -1);

        SurfacePacket packet = new(
            vertices, normals, indices, materials, flags,
            vertexCount: 6, indexCount: 6,
            metadata: metadata);
        try
        {
            SurfacePacket view = packet.CreateView(
                vertexOffset: 3,
                vertexCount: 3,
                indexOffset: 3,
                indexCount: 3);
            try
            {
                Require(view.VertexCount == 3 && view.TriangleCount == 1,
                    "Packet view has incorrect geometry counts.");
                Require(view.IndexBase == 3 &&
                        view.Indices[0] == 3 &&
                        view.Indices[1] == 4 &&
                        view.Indices[2] == 5,
                    "Packet view did not preserve absolute index base.");
                Require(view.TriangleMaterials.Length == 1 &&
                        view.TriangleMaterials[0] == 29 &&
                        view.TriangleFlags[0] == 0x0040,
                    "Packet view did not offset triangle metadata with its index range.");
                Require(view.Metadata == metadata,
                    "Packet view did not preserve source metadata.");
            }
            finally
            {
                view.ReturnCpuArrays();
            }
        }
        finally
        {
            packet.ReturnCpuArrays();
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

    private readonly record struct TriangleKey(Vector3 A, Vector3 B, Vector3 C);

    private readonly record struct MeshSummary(int Vertices, int Triangles);
}
