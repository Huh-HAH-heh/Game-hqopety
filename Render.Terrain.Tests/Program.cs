using System.Numerics;
using Core.Map;
using RimClone.Render.Terrain;

internal static class Program
{
    private static int Main()
    {
        try
        {
            ValidateVrageMicroOctree();
            ValidateVrageMacroStorage();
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


    private static void ValidateVrageMicroOctree()
    {
        const short flatContent = 1200;
        VrageVoxelMicroOctree content = new(
            VrageVoxelMicroOctree.Channel.Content,
            unchecked((ushort)flatContent));

        Require(content.NodeCount == 1, "Uniform content must occupy only the root node.");
        Require(content.TryGetUniformValue(out ushort initial) &&
            unchecked((short)initial) == flatContent,
            "Uniform content root did not retain its value.");

        content.SetContent(0, 0, 0, -1200);
        Require(content.GetContent(0, 0, 0) == -1200,
            "Content write was not readable.");
        Require(content.GetContent(15, 15, 15) == flatContent,
            "Content write changed an unrelated sample.");
        Require(content.NodeCount > 1,
            "A non-uniform content edit did not split the octree.");

        content.SetContent(0, 0, 0, flatContent);
        Require(content.NodeCount == 1 &&
            content.TryGetUniformValue(out ushort restored) &&
            unchecked((short)restored) == flatContent,
            "Uniform content subtree did not collapse after restoring the original value.");

        VrageVoxelMicroOctree coarseContent = new(
            VrageVoxelMicroOctree.Channel.Content,
            unchecked((ushort)(short)1200));
        coarseContent.SetContent(0, 0, 0, -1200);
        Require(
            unchecked((short)coarseContent.GetValueAtLod(1, 0, 0, 0)) == -600,
            "Content LOD reduction did not preserve the signed-distance halving rule.");

        VrageVoxelMicroOctree material = new(
            VrageVoxelMicroOctree.Channel.Material,
            defaultValue: 0);
        ushort[] block =
        {
            1, 1, 1, 2,
            2, 2, 2, 0
        };
        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            int index = x + y * 2 + z * 4;
            material.SetMaterial(x, y, z, block[index]);
        }

        Require(material.GetValueAtLod(1, 0, 0, 0) == 2,
            "Material LOD reduction did not choose the majority material.");

        ushort[] source = new ushort[VrageVoxelMicroOctree.ValueCount];
        for (int z = 0; z < VrageVoxelMicroOctree.Side; z++)
        for (int y = 0; y < VrageVoxelMicroOctree.Side; y++)
        for (int x = 0; x < VrageVoxelMicroOctree.Side; x++)
        {
            source[x + y * 16 + z * 256] =
                (ushort)(1 + ((x * 17 + y * 31 + z * 47) % 7));
        }

        material.Fill(source);
        ushort[] copied = new ushort[VrageVoxelMicroOctree.ValueCount];
        material.CopyValues(copied);
        Require(source.AsSpan().SequenceEqual(copied),
            "Micro-octree Fill/CopyValues did not round-trip the complete 16^3 field.");

        using MemoryStream serialized = new();
        using (BinaryWriter writer = new(serialized, System.Text.Encoding.UTF8, leaveOpen: true))
            material.WriteTo(writer);

        serialized.Position = 0;
        VrageVoxelMicroOctree restoredTree;
        using (BinaryReader reader = new(serialized, System.Text.Encoding.UTF8, leaveOpen: true))
            restoredTree = VrageVoxelMicroOctree.ReadFrom(reader);

        ushort[] restoredValues = new ushort[VrageVoxelMicroOctree.ValueCount];
        restoredTree.CopyValues(restoredValues);
        Require(source.AsSpan().SequenceEqual(restoredValues) &&
            restoredTree.NodeCount == material.NodeCount,
            "Micro-octree serialization did not preserve data and tree structure.");

        VrageVoxelMicroOctree clone = material.Clone();
        clone.SetMaterial(0, 0, 0, 99);
        Require(material.GetMaterial(0, 0, 0) != 99 &&
            clone.GetMaterial(0, 0, 0) == 99,
            "Micro-octree clone shares mutable node state.");

        VrageVoxelMicroOctree smooth = new(
            VrageVoxelMicroOctree.Channel.Material,
            defaultValue: 1);
        VrageVoxelMicroOctree rough = new(
            VrageVoxelMicroOctree.Channel.Material,
            defaultValue: 1);
        for (int z = 0; z < 16; z++)
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
        {
            if (((x * 13 + y * 7 + z * 3) & 1) != 0)
                rough.SetMaterial(x, y, z, 2);
        }

        Require(smooth.NodeCount < rough.NodeCount,
            "A uniform plateau did not use less octree data than a highly irregular region.");

        ushort[] plateauValues = new ushort[VrageVoxelMicroOctree.ValueCount];
        ushort[] mountainValues = new ushort[VrageVoxelMicroOctree.ValueCount];
        for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
        {
            int mountainHeight = 8 + (int)MathF.Round(
                2.5f * MathF.Sin(x * 0.61f) * MathF.Cos(z * 0.47f));

            for (int y = 0; y < 16; y++)
            {
                int index = x + y * 16 + z * 256;
                plateauValues[index] = unchecked((ushort)(
                    y < 8 ? short.MaxValue : short.MinValue));
                mountainValues[index] = unchecked((ushort)(
                    y < mountainHeight ? short.MaxValue : short.MinValue));
            }
        }

        VrageVoxelMicroOctree plateau = new(
            VrageVoxelMicroOctree.Channel.Content,
            unchecked((ushort)short.MinValue));
        VrageVoxelMicroOctree mountain = new(
            VrageVoxelMicroOctree.Channel.Content,
            unchecked((ushort)short.MinValue));
        plateau.Fill(plateauValues);
        mountain.Fill(mountainValues);

        Require(plateau.NodeCount < mountain.NodeCount,
            $"A flat plateau must compress better than a rough surface ({plateau.NodeCount} vs {mountain.NodeCount}).");

        Console.WriteLine(
            $"PASS VrageMicroOctree nodes={smooth.NodeCount}/{rough.NodeCount} " +
            $"materialLod1={material.GetValueAtLod(1, 0, 0, 0)} " +
            $"plateauNodes={plateau.NodeCount} mountainNodes={mountain.NodeCount}");
    }


    private static void ValidateVrageMacroStorage()
    {
        VrageVoxelStorage storage = new(
            width: 64,
            height: 64,
            depth: 64,
            contentProvider: static (_, _, _, _) => 1000,
            materialProvider: static (_, _, _, _) => 1);

        Require(storage.RootSize == 64 && storage.RootLod == 6,
            "VRAGE storage did not round dimensions to the expected root cube.");
        Require(storage.ContentProviderLeafCount == 1 &&
            storage.ContentMacroNodeCount == 0 &&
            storage.ContentMicroLeafCount == 0,
            "Untouched world must remain one procedural provider leaf.");

        Require(storage.GetContent(40, 9, 11) == 1000 &&
            storage.GetMaterial(40, 9, 11) == 1,
            "Initial provider reads returned incorrect data.");
        Require(storage.ContentProviderLeafCount == 1,
            "A read-only provider query allocated storage nodes.");

        storage.SetContent(7, 9, 11, -1200);
        Require(storage.GetContent(7, 9, 11) == -1200 &&
            storage.GetContent(6, 9, 11) == 1000 &&
            storage.GetContent(40, 9, 11) == 1000,
            "A local content edit changed unrelated provider samples.");

        Require(storage.ContentMacroNodeCount == 2 &&
            storage.ContentProviderLeafCount == 14 &&
            storage.ContentMicroLeafCount == 1,
            "A local edit did not split only its macro path and one 16^3 micro leaf.");
        Require(storage.MaterialProviderLeafCount == 1 &&
            storage.MaterialMacroNodeCount == 0 &&
            storage.MaterialMicroLeafCount == 0,
            "Content edits unexpectedly modified the independent material tree.");

        storage.SetMaterial(7, 9, 11, 2);
        Require(storage.GetMaterial(7, 9, 11) == 2 &&
            storage.GetMaterial(6, 9, 11) == 1,
            "Material edit did not preserve neighboring provider values.");
        Require(storage.GetContent(7, 9, 11) == -1200,
            "Material edit modified Content.");

        using MemoryStream storageStream = new();
        using (BinaryWriter writer = new(
                   storageStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            storage.WriteTo(writer);
            writer.Flush();
        }

        storageStream.Position = 0;
        VrageVoxelStorage restoredStorage;
        using (BinaryReader reader = new(
                   storageStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            restoredStorage = VrageVoxelStorage.ReadFrom(
                reader,
                static (_, _, _, _) => 1000,
                static (_, _, _, _) => 1);
        }

        Require(restoredStorage.GetContent(7, 9, 11) == -1200 &&
            restoredStorage.GetContent(6, 9, 11) == 1000 &&
            restoredStorage.GetMaterial(7, 9, 11) == 2 &&
            restoredStorage.GetMaterial(6, 9, 11) == 1 &&
            restoredStorage.ContentMicroLeafCount == storage.ContentMicroLeafCount &&
            restoredStorage.MaterialMicroLeafCount == storage.MaterialMicroLeafCount,
            "VRAGE macro storage serialization did not preserve edited and provider-backed regions.");

        Span<short> contentRange = stackalloc short[2];
        storage.ReadContentRange(
            lod: 0, minX: 6, minY: 9, minZ: 11,
            sizeX: 2, sizeY: 1, sizeZ: 1,
            contentRange);
        Require(contentRange[0] == 1000 && contentRange[1] == -1200,
            "Range read did not combine provider and editable leaf data.");

        Span<ushort> materialRange = stackalloc ushort[2];
        storage.ReadMaterialRange(
            lod: 0, minX: 6, minY: 9, minZ: 11,
            sizeX: 2, sizeY: 1, sizeZ: 1,
            materialRange);
        Require(materialRange[0] == 1 && materialRange[1] == 2,
            "Material range read did not combine provider and editable leaf data.");

        Require(storage.GetContent(-1, 9, 11) == -32,
            "Out-of-bounds range sample did not return the configured outside value.");

        storage.SetContent(7, 9, 11, 1000);
        Require(storage.GetContent(7, 9, 11) == 1000 &&
            storage.ContentMicroLeafCount == 0,
            "Restoring a uniform provider-backed leaf did not collapse its micro-octree.");

        VrageVoxelStorage untouched = new(
            width: 64,
            height: 64,
            depth: 64,
            contentProvider: static (_, _, _, _) => 1000,
            materialProvider: static (_, _, _, _) => 1);
        Require(!untouched.ResetContentLeafToProvider(0, 0, 0) &&
            untouched.ContentProviderLeafCount == 1 &&
            untouched.ContentMacroNodeCount == 0,
            "Resetting an untouched provider region must not split the octree.");

        storage.ResetContentLeafToProvider(0, 0, 0);
        storage.ResetMaterialLeafToProvider(0, 0, 0);
        Require(storage.GetContent(7, 9, 11) == 1000 &&
            storage.GetMaterial(7, 9, 11) == 1 &&
            storage.ContentMacroNodeCount == 0 &&
            storage.MaterialMacroNodeCount == 0 &&
            storage.ContentProviderLeafCount == 1 &&
            storage.MaterialProviderLeafCount == 1,
            "Resetting the final edited leaf did not collapse the octree back to its procedural root.");

        VrageVoxelStorage singleLeafWorld = new(
            width: 16,
            height: 16,
            depth: 16,
            contentProvider: static (_, _, _, _) => 1000,
            materialProvider: static (_, _, _, _) => 1);
        singleLeafWorld.SetContent(2, 3, 4, -500);
        singleLeafWorld.SetContent(2, 3, 4, 1000);
        Require(singleLeafWorld.GetContent(2, 3, 4) == 1000 &&
            singleLeafWorld.ContentMicroLeafCount == 1 &&
            singleLeafWorld.ContentMacroNodeCount == 0,
            "A uniform micro-octree that is also the storage root was lost.");

        Console.WriteLine(
            $"PASS VrageMacroStorage root={storage.RootSize} " +
            $"contentNodes={storage.ContentMacroNodeCount} " +
            $"providerLeaves={storage.ContentProviderLeafCount} " +
            $"microLeaves={storage.ContentMicroLeafCount}");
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
