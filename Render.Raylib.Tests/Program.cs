using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Threading;
using Core.Map;
using Core.Unit;
using RimClone.Render.Raylib;
using TerrainBuildInput = RimClone.Render.Terrain.VoxelChunkBuildInput;
using TerrainSurfaceMesher = RimClone.Render.Terrain.VoxelChunkMesher;
using SurfacePacket = RimClone.Render.Terrain.SurfacePacket;
using SurfacePacketMetadata = RimClone.Render.Terrain.SurfacePacketMetadata;

internal static class Program
{
    private static int Main(string[] args)
    {
        int failures = 0;
        Console.WriteLine("=== RimClone voxel terrain geometry and packet tests ===");
        Console.WriteLine($"Runtime: {Environment.Version} | CPU: {Environment.ProcessorCount}");

        if (Array.Exists(args, static arg =>
            string.Equals(arg, "--column-index-only", StringComparison.Ordinal)))
        {
            Run("Adjacent spatial cells share cardinal and diagonal halo samples", TestSharedHalo, ref failures);
            Run("32 m spatial index groups vertical edits and captures local snapshots", TestSpatialCellIndex, ref failures);
            Console.WriteLine();
            Console.WriteLine($"COLUMN INDEX RESULT: {(failures == 0 ? "PASS" : "FAIL")} | failed={failures}");
            return failures == 0 ? 0 : 1;
        }

        if (Array.Exists(args, static arg =>
            string.Equals(arg, "--resolution-contract-only", StringComparison.Ordinal)))
        {
            Run("World, render, storage and navigation resolutions are consistent", TestNativeResolutionContract, ref failures);
            Run("Voxel save stores the 1 m pitch and rejects legacy 10/20 cm edits", TestVoxelSavePitch, ref failures);
            Run("Chunk input captures all 1 m samples with a one-sample halo", TestDensityCapture, ref failures);
            Run("GPU base-field formula matches the authoritative 1 m density samples", TestBaseDensityParity, ref failures);
            Run("Detached fragments use native source sampling and preserve 16-bit materials", TestDetachedFragmentMeshing, ref failures);
            Run("Surface Nets assigns the native shared chunk boundary once", TestChunkBoundarySurface, ref failures);
            Run("Adjacent spatial cells share cardinal and diagonal halo samples", TestSharedHalo, ref failures);
            Run("32 m spatial index groups vertical edits and captures local snapshots", TestSpatialCellIndex, ref failures);
            Run("Source-resolution comparison retains thin feature checks", TestSourceResolutionComparison, ref failures);
            Console.WriteLine();
            Console.WriteLine($"RESOLUTION CONTRACT RESULT: {(failures == 0 ? "PASS" : "FAIL")} | failed={failures}");
            return failures == 0 ? 0 : 1;
        }

        Run("World, render, storage and navigation resolutions are consistent", TestNativeResolutionContract, ref failures);
        Run("Voxel save stores the 1 m pitch and rejects legacy 10/20 cm edits", TestVoxelSavePitch, ref failures);
        Run("Detached fragments use native source sampling and preserve 16-bit materials", TestDetachedFragmentMeshing, ref failures);
        Run("Chunk input captures a flat 35^3 density window", TestDensityCapture, ref failures);
        Run("Base surface snapshot copies exact height and material anchors", TestBaseSurfaceCopy, ref failures);
        Run("Neutral material packets adapt into shared-vertex Raylib material groups", TestSurfacePacketMaterialAdapter, ref failures);
        Run("Raylib adapter preserves distinct per-triangle flags", TestAdapterPreservesTriangleFlags, ref failures);
        Run("Raylib adapter isolates many independent material groups", TestManyMaterialGroups, ref failures);
        Run("GPU surface hash changes when only MaterialId or flags change", TestSurfaceHashIncludesTriangleMetadata, ref failures);
        Run("Sparse edit bricks export exact values and presence masks", TestSparseEditBrickExport, ref failures);
        Run("Packed sparse edit atlas round-trips overrides and hash slots", TestPackedSparseEditAtlas, ref failures);
        Run("GPU base-field formula matches the authoritative 1 m density samples", TestBaseDensityParity, ref failures);
        Run("Adjacent chunks sample the same shared halo plane, including diagonals", TestSharedHalo, ref failures);
        Run("32 m spatial index groups vertical edit bands and snapshots locally", TestSpatialCellIndex, ref failures);
        Run("1 m and 2 m extraction steps compare geometry cost and feature loss", TestSourceResolutionComparison, ref failures);
        Run("Flat procedural density produces a continuous horizontal surface", TestFlatSurface, ref failures);
        Run("Legacy naive-face baseline emits only exposed cubes", TestNaiveFlatSurface, ref failures);
        Run("Arbitrary arch field preserves its opening and 3D geometry", TestArbitraryArchSurface, ref failures);
        Run("Active Surface Nets assigns a shared chunk boundary once", TestChunkBoundarySurface, ref failures);
        Run("Worst-case checkerboard stays inside packet limits and reports memory", TestWorstCasePacketSplitting, ref failures);
        Run("Cut plane does not modify or regenerate the terrain surface", TestCutSurface, ref failures);
        Run("Density-derived cut geometry fills solids and preserves tunnel openings", TestCutSurfaceGeometry, ref failures);
        Run("Cut contour uses linear density interpolation", TestCutSurfaceInterpolation, ref failures);
        Run("Enclosed solid chunk exits without creating a surface", TestEnclosedSolid, ref failures);
        Run("Three-dimensional tunnel walls are meshed inside solid terrain", TestTunnelSurface, ref failures);
        Run("Empty chunks exit before Surface Nets", TestEmptyField, ref failures);
        Run("Density capture observes cancellation", TestCaptureCancellation, ref failures);
        Run("Mesher cancellation stops a stale build", TestMesherCancellation, ref failures);
        Run("Surface normals are finite and normalized", TestNormalQuality, ref failures);
        Run("Legacy QEM diagnostic preserves boundaries and hole", TestQemPreservesBoundariesAndHole, ref failures);

        Console.WriteLine();
        Console.WriteLine($"RESULT: {(failures == 0 ? "PASS" : "FAIL")} | failed={failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(
        string name,
        Func<(bool Passed, string Detail)> test,
        ref int failures)
    {
        try
        {
            (bool passed, string detail) = test();
            Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {name}: {detail}");
            if (!passed)
                failures++;
        }
        catch (Exception exception)
        {
            failures++;
            Console.WriteLine($"[FAIL] {name}: {exception}");
        }
    }

    private static (bool Passed, string Detail) TestNativeResolutionContract()
    {
        WorldMap world = new(regionsX: 1, regionsY: 1);

        bool pitchMatches =
            SparseVoxelField.SamplesPerMeter == 1 &&
            MathF.Abs(SparseVoxelField.VoxelSizeMeters - 1f) < 0.000001f &&
            WorldMap.HeightUnitsPerMeter == SparseVoxelField.SamplesPerMeter &&
            WorldMap.LayerHeightUnits == 1 &&
            MathF.Abs(WorldMap.DefaultTerrainLayerCount * SparseVoxelField.VoxelSizeMeters - 50f) < 0.0001f;

        bool worldDimensionsMatch =
            world.Voxels.Width == world.TileWidth * SparseVoxelField.SamplesPerMeter &&
            world.Voxels.Depth == world.TileHeight * SparseVoxelField.SamplesPerMeter &&
            world.Voxels.Height == world.LayerCount &&
            world.LayerCount == WorldMap.DefaultTerrainLayerCount;

        bool rendererMatchesSource =
            VoxelTerrainRenderer.FixedRenderStep == 1 &&
            VoxelTerrainRenderer.ChunkCells == SparseVoxelField.SpatialMacroSize &&
            VoxelTerrainRenderer.ChunkCells * VoxelTerrainRenderer.FixedRenderStep ==
                SparseVoxelField.SpatialMacroSize;

        bool navigationIsDerived =
            VoxelNavigationSystem.CellsPerMeter == 1 &&
            MathF.Abs(VoxelNavigationSystem.CellSizeMeters - 1f) < 0.000001f &&
            MathF.Abs(VoxelNavigationSystem.SourceSamplesPerCell - 1f) < 0.000001f &&
            UnitNavigationSystem.NavigationCellsPerMeter == 1 &&
            MathF.Abs(UnitNavigationSystem.NavigationCellSize - 1f) < 0.000001f;

        return (
            pitchMatches && worldDimensionsMatch && rendererMatchesSource && navigationIsDerived,
            $"source={SparseVoxelField.VoxelSizeMeters:0.000}m samplesPerMeter={SparseVoxelField.SamplesPerMeter} " +
            $"baseAnchor=1m nav={VoxelNavigationSystem.CellSizeMeters:0.000}m " +
            $"renderStep={VoxelTerrainRenderer.FixedRenderStep} " +
            $"renderCell={VoxelTerrainRenderer.ChunkCells * VoxelTerrainRenderer.FixedRenderStep * SparseVoxelField.VoxelSizeMeters:0.0}m " +
            $"world={world.Voxels.Width}x{world.Voxels.Height}x{world.Voxels.Depth}");
    }

    private static (bool Passed, string Detail) TestVoxelSavePitch()
    {
        static SparseVoxelField CreateField() => new(
            32, 32, 32,
            static (_, _, _) => 1f,
            static (_, _, _) => (ushort)1);

        SparseVoxelField source = CreateField();
        source.CarveSphere(new Vector3(5.5f, 5.5f, 5.5f), 0.6f);

        using MemoryStream save = new();
        source.SaveEdits(save, 0UL);
        save.Position = 0;

        int version;
        int samplesPerMeter;
        using (GZipStream gzip = new(save, CompressionMode.Decompress, leaveOpen: true))
        using (BinaryReader reader = new(gzip))
        {
            bool magicMatches = reader.ReadInt32() == 0x31585652;
            version = reader.ReadInt32();
            _ = reader.ReadInt32();
            _ = reader.ReadInt32();
            _ = reader.ReadInt32();
            samplesPerMeter = reader.ReadInt32();
            if (!magicMatches)
                return (false, "save magic is invalid");
        }

        save.Position = 0;
        SparseVoxelField restored = CreateField();
        restored.LoadEdits(save);
        bool roundTrip = restored.GetDensity(5, 5, 5) < 0f;

        using MemoryStream legacySave = new();
        using (GZipStream gzip = new(legacySave, CompressionLevel.Optimal, leaveOpen: true))
        using (BinaryWriter writer = new(gzip))
        {
            writer.Write(0x31585652);
            writer.Write(3);
            writer.Write(32);
            writer.Write(32);
            writer.Write(32);
        }

        legacySave.Position = 0;
        bool rejectedLegacy = false;
        try
        {
            CreateField().LoadEdits(legacySave);
        }
        catch (InvalidDataException exception)
        {
            rejectedLegacy = exception.Message.Contains("10 samples/m", StringComparison.Ordinal);
        }

        using MemoryStream previousPitchSave = new();
        using (GZipStream gzip = new(previousPitchSave, CompressionLevel.Optimal, leaveOpen: true))
        using (BinaryWriter writer = new(gzip))
        {
            writer.Write(0x31585652);
            writer.Write(4);
            writer.Write(32);
            writer.Write(32);
            writer.Write(32);
            writer.Write(5);
        }

        previousPitchSave.Position = 0;
        bool rejectedLegacy20Cm = false;
        try
        {
            CreateField().LoadEdits(previousPitchSave);
        }
        catch (InvalidDataException exception)
        {
            rejectedLegacy20Cm = exception.Message.Contains("5 samples/m", StringComparison.Ordinal);
        }

        bool passed = version == 5 && samplesPerMeter == 1 && roundTrip &&
            rejectedLegacy && rejectedLegacy20Cm;
        return (
            passed,
            $"format={version} samplesPerMeter={samplesPerMeter} roundTrip={roundTrip} " +
            $"legacy10cmRejected={rejectedLegacy} legacy20cmRejected={rejectedLegacy20Cm}");
    }

    private static (bool Passed, string Detail) TestDetachedFragmentMeshing()
    {
        DelegateDensityField field = new(
            32, 16, 16,
            static (x, y, z) =>
                x >= 4 && x < 28 &&
                y >= 2 && y < 14 &&
                z >= 2 && z < 14
                    ? 1f
                    : -1f,
            materialId: 513);

        VoxelMeshData[] meshes = DynamicVoxelFragmentRenderer.BuildFragmentMeshes(
            field, new TerrainPalette());
        try
        {
            bool firstChunk = false;
            bool secondChunk = false;
            bool validMetadata = meshes.Length > 0;
            bool validMaterials = meshes.Length > 0;
            bool validGeometry = meshes.Length > 0;

            foreach (VoxelMeshData mesh in meshes)
            {
                SurfacePacketMetadata metadata = mesh.Metadata;
                firstChunk |= metadata.OriginX == 0;
                secondChunk |= metadata.OriginX == 16;
                validMetadata &=
                    metadata.Step == 1 &&
                    metadata.CellsPerAxis == SparseVoxelField.ChunkSize &&
                    metadata.OriginX == metadata.ChunkX * SparseVoxelField.ChunkSize &&
                    metadata.OriginY == metadata.ChunkY * SparseVoxelField.ChunkSize &&
                    metadata.OriginZ == metadata.ChunkZ * SparseVoxelField.ChunkSize;

                ReadOnlySpan<ushort> materials = mesh.TriangleMaterials;
                ReadOnlySpan<ushort> indices = mesh.Indices;
                ReadOnlySpan<Vector3> vertices = mesh.Vertices;
                ReadOnlySpan<Vector3> normals = mesh.Normals;
                validMaterials &= materials.Length == mesh.TriangleCount;
                for (int i = 0; i < materials.Length; i++)
                    validMaterials &= materials[i] == 513;

                validGeometry &=
                    indices.Length == mesh.IndexCount &&
                    vertices.Length == mesh.VertexCount &&
                    normals.Length == mesh.VertexCount;
                for (int i = 0; i < indices.Length; i++)
                    validGeometry &= indices[i] < vertices.Length;
                for (int i = 0; i < vertices.Length; i++)
                {
                    validGeometry &= float.IsFinite(vertices[i].X) &&
                        float.IsFinite(vertices[i].Y) &&
                        float.IsFinite(vertices[i].Z) &&
                        float.IsFinite(normals[i].X) &&
                        float.IsFinite(normals[i].Y) &&
                        float.IsFinite(normals[i].Z);
                }
            }

            bool passed =
                firstChunk && secondChunk &&
                validMetadata && validMaterials && validGeometry;
            return (
                passed,
                $"meshGroups={meshes.Length} chunks=0/16 " +
                $"step=1 cellsPerAxis={SparseVoxelField.ChunkSize} " +
                $"material513={validMaterials} metadata={validMetadata} geometry={validGeometry}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestDensityCapture()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 40);
        using TerrainBuildInput input = new(field, 1, 1, 1, step: 1,
            cellsPerAxis: SparseVoxelField.SpatialMacroSize);
        input.CaptureAll();

        bool correct =
            input.CellsPerAxis == 32 &&
            input.SampleSide == 35 &&
            input.SamplePlane == 1225 &&
            input.TotalSamples == 42_875 &&
            input.Densities.Length >= input.TotalSamples &&
            input.HasPotentialSurface &&
            input.IsCaptured;

        return (correct,
            $"cells={input.CellsPerAxis}^3 samples={input.SampleSide}^3 total={input.TotalSamples} potential={input.HasPotentialSurface}");
    }

    private static (bool Passed, string Detail) TestSourceResolutionComparison()
    {
        // Both builds cover the same physical 32 m cube from the 1 m source.
        // Step=1 is native; Step=2 is a deliberate 2 m coarse extraction control.
        SyntheticDensityField broadField = new(
            256, 256, 256,
            solidAll: true,
            tunnel: true);

        using TerrainBuildInput fineInput = new(
            broadField, chunkX: 2, chunkY: 2, chunkZ: 2,
            step: 1, cellsPerAxis: 32);
        using TerrainBuildInput coarseInput = new(
            broadField, chunkX: 2, chunkY: 2, chunkZ: 2,
            step: 2, cellsPerAxis: 16);

        long fineCaptureStart = Stopwatch.GetTimestamp();
        fineInput.CaptureAll(broadField);
        double fineCaptureMs = Stopwatch.GetElapsedTime(fineCaptureStart).TotalMilliseconds;
        long coarseCaptureStart = Stopwatch.GetTimestamp();
        coarseInput.CaptureAll(broadField);
        double coarseCaptureMs = Stopwatch.GetElapsedTime(coarseCaptureStart).TotalMilliseconds;

        long fineMeshStart = Stopwatch.GetTimestamp();
        SurfacePacket[] fineMeshes = TerrainSurfaceMesher.BuildSurfaceData(fineInput);
        double fineMeshMs = Stopwatch.GetElapsedTime(fineMeshStart).TotalMilliseconds;
        long coarseMeshStart = Stopwatch.GetTimestamp();
        SurfacePacket[] coarseMeshes = TerrainSurfaceMesher.BuildSurfaceData(coarseInput);
        double coarseMeshMs = Stopwatch.GetElapsedTime(coarseMeshStart).TotalMilliseconds;

        try
        {
            long finePayloadBytes = 0, fineCapacityBytes = 0;
            long coarsePayloadBytes = 0, coarseCapacityBytes = 0;
            foreach (SurfacePacket mesh in fineMeshes)
            {
                finePayloadBytes += mesh.CpuPayloadBytes;
                fineCapacityBytes += mesh.CpuArrayCapacityBytes;
            }
            foreach (SurfacePacket mesh in coarseMeshes)
            {
                coarsePayloadBytes += mesh.CpuPayloadBytes;
                coarseCapacityBytes += mesh.CpuArrayCapacityBytes;
            }

            bool fineTunnelPresent = fineInput.HasPotentialSurface && CountTriangles(fineMeshes) > 0;
            bool coarseTunnelPresent = coarseInput.HasPotentialSurface && CountTriangles(coarseMeshes) > 0;

            // One 1 m source cell of air, deliberately placed between 2 m samples.
            DelegateDensityField thinFeatureField = new(
                256, 256, 256,
                static (x, y, z) =>
                    x == 91 && y >= 90 && y < 96 && z >= 90 && z < 98
                        ? -1f : 1f);

            using TerrainBuildInput thinFineInput = new(
                thinFeatureField, chunkX: 2, chunkY: 2, chunkZ: 2,
                step: 1, cellsPerAxis: 32);
            using TerrainBuildInput thinCoarseInput = new(
                thinFeatureField, chunkX: 2, chunkY: 2, chunkZ: 2,
                step: 2, cellsPerAxis: 16);
            thinFineInput.CaptureAll(thinFeatureField);
            thinCoarseInput.CaptureAll(thinFeatureField);

            SurfacePacket[] thinFineMeshes = TerrainSurfaceMesher.BuildSurfaceData(thinFineInput);
            SurfacePacket[] thinCoarseMeshes = TerrainSurfaceMesher.BuildSurfaceData(thinCoarseInput);
            try
            {
                bool thinFeatureDetectedAt1m =
                    thinFineInput.HasPotentialSurface && CountTriangles(thinFineMeshes) > 0;
                bool thinFeatureLostAt2m =
                    !thinCoarseInput.HasPotentialSurface && thinCoarseMeshes.Length == 0;

                string featureMatrix = string.Empty;
                bool featureMatrixPassed = true;
                int[] tunnelWidths = [1, 2, 3, 4, 6, 8, 10];

                foreach (int widthCells in tunnelWidths)
                foreach (int phase in new[] { 0, 1 })
                {
                    int start = 74 + phase;
                    DelegateDensityField tunnelField = new(
                        256, 256, 256,
                        (x, y, z) =>
                            x >= 60 && x < 100 &&
                            y >= start && y < start + widthCells &&
                            z >= start && z < start + widthCells
                                ? -1f : 1f);

                    using TerrainBuildInput tunnelFineInput = new(
                        tunnelField, chunkX: 2, chunkY: 2, chunkZ: 2,
                        step: 1, cellsPerAxis: 32);
                    using TerrainBuildInput tunnelCoarseInput = new(
                        tunnelField, chunkX: 2, chunkY: 2, chunkZ: 2,
                        step: 2, cellsPerAxis: 16);
                    tunnelFineInput.CaptureAll(tunnelField);
                    tunnelCoarseInput.CaptureAll(tunnelField);

                    SurfacePacket[] tunnelFineMeshes = TerrainSurfaceMesher.BuildSurfaceData(tunnelFineInput);
                    SurfacePacket[] tunnelCoarseMeshes = TerrainSurfaceMesher.BuildSurfaceData(tunnelCoarseInput);
                    try
                    {
                        bool detectedAt1m =
                            tunnelFineInput.HasPotentialSurface && CountTriangles(tunnelFineMeshes) > 0;
                        bool detectedAt2m =
                            tunnelCoarseInput.HasPotentialSurface && CountTriangles(tunnelCoarseMeshes) > 0;
                        bool expectedFine = true;
                        bool expectedCoarse = widthCells >= 2 || phase == 0;
                        bool casePassed =
                            detectedAt1m == expectedFine &&
                            detectedAt2m == expectedCoarse;

                        featureMatrixPassed &= casePassed;
                        featureMatrix +=
                            $" w={widthCells}m/phase{phase}:" +
                            $"1m={detectedAt1m},2m={detectedAt2m}";
                    }
                    finally
                    {
                        ReturnSurfacePackets(tunnelFineMeshes);
                        ReturnSurfacePackets(tunnelCoarseMeshes);
                    }
                }

                bool passed =
                    fineInput.TotalSamples == 42_875 &&
                    coarseInput.TotalSamples == 6_859 &&
                    fineTunnelPresent && coarseTunnelPresent &&
                    thinFeatureDetectedAt1m && thinFeatureLostAt2m &&
                    featureMatrixPassed &&
                    ValidateSurfacePackets(fineMeshes, out int fineInvalidIndices, out int fineInvalidNormals) &&
                    ValidateSurfacePackets(coarseMeshes, out int coarseInvalidIndices, out int coarseInvalidNormals) &&
                    fineInvalidIndices == 0 && fineInvalidNormals == 0 &&
                    coarseInvalidIndices == 0 && coarseInvalidNormals == 0;

                double sampleReduction = 1d - (double)coarseInput.TotalSamples / fineInput.TotalSamples;
                double payloadReduction = finePayloadBytes > 0
                    ? 1d - (double)coarsePayloadBytes / finePayloadBytes : 0d;

                return (
                    passed,
                    $"sameRegion=32m^3 " +
                    $"1m samples={fineInput.TotalSamples} capture={fineCaptureMs:0.000}ms " +
                    $"mesh={fineMeshMs:0.000}ms vertices={CountVertices(fineMeshes)} " +
                    $"triangles={CountTriangles(fineMeshes)} payload={finePayloadBytes / 1048576d:0.000}MiB " +
                    $"capacity={fineCapacityBytes / 1048576d:0.000}MiB " +
                    $"2m samples={coarseInput.TotalSamples} capture={coarseCaptureMs:0.000}ms " +
                    $"mesh={coarseMeshMs:0.000}ms vertices={CountVertices(coarseMeshes)} " +
                    $"triangles={CountTriangles(coarseMeshes)} payload={coarsePayloadBytes / 1048576d:0.000}MiB " +
                    $"capacity={coarseCapacityBytes / 1048576d:0.000}MiB " +
                    $"sampleReduction={sampleReduction:P1} meshPayloadReduction={payloadReduction:P1} " +
                    $"broadTunnel=1m:{fineTunnelPresent}/2m:{coarseTunnelPresent} " +
                    $"thinFeature=1m:{thinFeatureDetectedAt1m}/2m-lost:{thinFeatureLostAt2m}" +
                    $" featureMatrixPass={featureMatrixPassed}{featureMatrix}");
            }
            finally
            {
                ReturnSurfacePackets(thinFineMeshes);
                ReturnSurfacePackets(thinCoarseMeshes);
            }
        }
        finally
        {
            ReturnSurfacePackets(fineMeshes);
            ReturnSurfacePackets(coarseMeshes);
        }
    }

    private static (bool Passed, string Detail) TestSurfacePacketMaterialAdapter()
    {
        SparseVoxelField field = new(
            width: 64,
            height: 48,
            depth: 64,
            baseDensity: static (_, y, _) =>
                (30.5f - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters,
            baseMaterial: static (x, _, _) => x < 21 ? (ushort)2 : x < 42 ? (ushort)3 : (ushort)513);

        using TerrainBuildInput input = new(
            field,
            chunkX: 0,
            chunkY: 0,
            chunkZ: 0,
            step: 1,
            cellsPerAxis: 64,
            sourceVersion: 43,
            baseVersion: 99,
            requestRevision: 42);

        input.CaptureAll();
        SurfacePacket[] neutral = TerrainSurfaceMesher.BuildSurfaceData(input);
        VoxelMeshData[] raylib = Array.Empty<VoxelMeshData>();
        try
        {
            using (CancellationTokenSource cancelled = new())
            {
                cancelled.Cancel();
                bool cancellationObserved = false;
                try
                {
                    VoxelChunkMesher.AdaptSurfacePackets(
                        neutral, new TerrainPalette(), cancelled.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved = true;
                }

                if (!cancellationObserved)
                    return (false, "Raylib adapter ignored a pre-cancelled token.");
            }

            long adapterManagedBefore = GC.GetTotalAllocatedBytes(precise: false);
            Stopwatch adapterTimer = Stopwatch.StartNew();
            raylib = VoxelChunkMesher.AdaptSurfacePackets(neutral, new TerrainPalette());
            adapterTimer.Stop();
            long adapterManagedBytes = Math.Max(
                0L,
                GC.GetTotalAllocatedBytes(precise: false) - adapterManagedBefore);

            int sourceTrianglesForMetrics = 0;
            long neutralPayloadBytes = 0;
            long neutralCapacityBytes = 0;
            foreach (SurfacePacket packet in neutral)
            {
                sourceTrianglesForMetrics += packet.TriangleCount;
                neutralPayloadBytes += packet.CpuPayloadBytes;
                neutralCapacityBytes += packet.CpuArrayCapacityBytes;
            }

            long raylibPayloadBytes = 0;
            long raylibCapacityBytes = 0;
            foreach (VoxelMeshData mesh in raylib)
            {
                raylibPayloadBytes += mesh.CpuPayloadBytes;
                raylibCapacityBytes += mesh.CpuArrayCapacityBytes;
            }

            int vertices = 0;
            int triangles = 0;
            bool material2 = false;
            bool material3 = false;
            bool material513 = false;
            int invalidIndices = 0;
            int invalidColorGroups = 0;
            bool metadataCorrect = true;

            foreach (VoxelMeshData mesh in raylib)
            {
                vertices += mesh.VertexCount;
                triangles += mesh.TriangleCount;
                SurfacePacketMetadata metadata = mesh.Metadata;
                metadataCorrect &=
                    metadata.ChunkX == 0 &&
                    metadata.ChunkY == 0 &&
                    metadata.ChunkZ == 0 &&
                    metadata.OriginX == 0 &&
                    metadata.OriginY == 0 &&
                    metadata.OriginZ == 0 &&
                    metadata.Step == 1 &&
                    metadata.CellsPerAxis == 64 &&
                    metadata.SourceVersion == 43 &&
                    metadata.BaseVersion == 99 &&
                    metadata.RequestRevision == 42 &&
                    metadata.MesherVersion == TerrainSurfaceMesher.MesherVersion &&
                    !metadata.IsCutSurface;

                ReadOnlySpan<byte> colors = mesh.Colors;
                ReadOnlySpan<ushort> indices = mesh.Indices;
                for (int i = 0; i < indices.Length; i++)
                    if (indices[i] >= mesh.VertexCount)
                        invalidIndices++;

                ReadOnlySpan<ushort> triangleMaterials = mesh.TriangleMaterials;
                ReadOnlySpan<ushort> triangleFlags = mesh.TriangleFlags;
                ReadOnlySpan<Vector2> surfaceTags = mesh.TexCoords2;
                if (triangleMaterials.Length != mesh.TriangleCount ||
                    triangleFlags.Length != mesh.TriangleCount ||
                    surfaceTags.Length != mesh.VertexCount)
                    invalidIndices++;

                ushort materialId = triangleMaterials[0];
                ushort flags = triangleFlags[0];
                bool uniformMaterial = true;
                bool uniformFlags = true;
                for (int i = 1; i < triangleMaterials.Length; i++)
                {
                    uniformMaterial &= triangleMaterials[i] == materialId;
                    uniformFlags &= triangleFlags[i] == flags;
                }

                bool tagsMatch = true;
                foreach (Vector2 tag in surfaceTags)
                    tagsMatch &= tag == new Vector2(materialId, flags);

                byte r = colors[0];
                byte g = colors[1];
                byte b = colors[2];
                byte a = colors[3];
                bool uniformColor = true;
                for (int i = 1; i < mesh.VertexCount; i++)
                {
                    int offset = i * 4;
                    uniformColor &=
                        colors[offset] == r &&
                        colors[offset + 1] == g &&
                        colors[offset + 2] == b &&
                        colors[offset + 3] == a;
                }

                if (!uniformColor || !uniformMaterial || !uniformFlags || !tagsMatch)
                    invalidColorGroups++;

                material2 |= materialId == 2 &&
                    r == 112 && g == 91 && b == 68 && a == 255;
                material3 |= materialId == 3 &&
                    r == 82 && g == 112 && b == 136 && a == 255;
                material513 |= materialId == 513;
            }

            int sourceTriangles = 0;
            foreach (SurfacePacket packet in neutral)
                sourceTriangles += packet.TriangleCount;

            bool passed =
                neutral.Length > 0 &&
                raylib.Length == 3 &&
                material2 &&
                material3 &&
                material513 &&
                triangles == sourceTriangles &&
                vertices > 0 &&
                invalidIndices == 0 &&
                invalidColorGroups == 0 &&
                metadataCorrect;

            return (
                passed,
                $"neutralPackets={neutral.Length} materialGroups={raylib.Length} " +
                $"triangles={triangles}/{sourceTriangles} vertices={vertices} " +
                $"material2={material2} material3={material3} material513={material513} " +
                $"invalidIndices={invalidIndices} nonUniformGroups={invalidColorGroups} " +
                $"metadata={metadataCorrect} adapterMs={adapterTimer.Elapsed.TotalMilliseconds:0.000} " +
                $"adapterManaged={FormatBytes(adapterManagedBytes)} " +
                $"neutralPayload={FormatBytes(neutralPayloadBytes)} neutralCapacity={FormatBytes(neutralCapacityBytes)} " +
                $"raylibPayload={FormatBytes(raylibPayloadBytes)} raylibCapacity={FormatBytes(raylibCapacityBytes)} " +
                $"sourceTriangles={sourceTrianglesForMetrics}");
        }
        finally
        {
            foreach (SurfacePacket packet in neutral)
                packet.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in raylib)
                mesh.ReturnCpuArrays();
        }
    }

    private static (bool Passed, string Detail) TestAdapterPreservesTriangleFlags()
    {
        Vector3[] vertices = ArrayPool<Vector3>.Shared.Rent(4);
        Vector3[] normals = ArrayPool<Vector3>.Shared.Rent(4);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(6);
        ushort[] materials = ArrayPool<ushort>.Shared.Rent(2);
        ushort[] flags = ArrayPool<ushort>.Shared.Rent(2);

        vertices[0] = new Vector3(0f, 0f, 0f);
        vertices[1] = new Vector3(1f, 0f, 0f);
        vertices[2] = new Vector3(1f, 0f, 1f);
        vertices[3] = new Vector3(0f, 0f, 1f);
        normals.AsSpan(0, 4).Fill(Vector3.UnitY);
        indices[0] = 0;
        indices[1] = 1;
        indices[2] = 2;
        indices[3] = 0;
        indices[4] = 2;
        indices[5] = 3;
        materials[0] = 2;
        materials[1] = 513;
        flags[0] = 0x0001;
        flags[1] = 0x0024;

        SurfacePacketMetadata sourceMetadata = new(
            ChunkX: 4,
            ChunkY: 2,
            ChunkZ: 7,
            OriginX: 128,
            OriginY: 64,
            OriginZ: 224,
            Step: 4,
            CellsPerAxis: 32,
            SourceVersion: 101,
            BaseVersion: 103,
            RequestRevision: 107,
            MesherVersion: TerrainSurfaceMesher.MesherVersion,
            CutLayer: -1);
        SurfacePacket packet = new(
            vertices, normals, indices, materials, flags,
            vertexCount: 4, indexCount: 6,
            metadata: sourceMetadata);
        SurfacePacket[] source = [packet];
        VoxelMeshData[] adapted = Array.Empty<VoxelMeshData>();
        VoxelMeshData[] combined = Array.Empty<VoxelMeshData>();
        VoxelMeshData[] otherAdapted = Array.Empty<VoxelMeshData>();
        VoxelMeshData[] mixedCombined = Array.Empty<VoxelMeshData>();
        VoxelMeshData? combinedView = null;
        SurfacePacket? otherPacket = null;

        try
        {
            adapted = VoxelChunkMesher.AdaptSurfacePackets(
                source, new TerrainPalette());

            combined = VoxelChunkMesher.CombineSurfaceData(
                adapted,
                owners: [0, 0],
                regionCount: 1,
                out VoxelRegionMeshRange[][] rangesByRegion);

            bool combinedMetadataPreserved =
                combined.Length == 1 &&
                rangesByRegion.Length == 1 &&
                rangesByRegion[0].Length == 2 &&
                combined[0].TriangleMaterials.Length == 2 &&
                combined[0].TriangleFlags.Length == 2 &&
                combined[0].TriangleMaterials[0] == 2 &&
                combined[0].TriangleMaterials[1] == 513 &&
                combined[0].TriangleFlags[0] == 0x0001 &&
                combined[0].TriangleFlags[1] == 0x0024 &&
                combined[0].TexCoords2[0] == new Vector2(2f, 1f) &&
                combined[0].TexCoords2[3] == new Vector2(513f, 36f) &&
                combined[0].Metadata == sourceMetadata;

            bool combinedViewPreserved = false;
            if (combined.Length == 1)
            {
                combinedView = combined[0].CreateView(
                    vertexOffset: 3,
                    vertexCount: 3,
                    indexOffset: 3,
                    indexCount: 3);
                combinedViewPreserved =
                    combinedView.VertexCount == 3 &&
                    combinedView.TriangleCount == 1 &&
                    combinedView.IndexBase == 3 &&
                    combinedView.Indices[0] == 3 &&
                    combinedView.Indices[1] == 4 &&
                    combinedView.Indices[2] == 5 &&
                    combinedView.TriangleMaterials[0] == 513 &&
                    combinedView.TriangleFlags[0] == 0x0024 &&
                    combinedView.TexCoords2.Length == 3 &&
                    combinedView.TexCoords2[0] == new Vector2(513f, 36f) &&
                    combinedView.TexCoords2[1] == new Vector2(513f, 36f) &&
                    combinedView.TexCoords2[2] == new Vector2(513f, 36f) &&
                    combinedView.Metadata == sourceMetadata;
            }

            Vector3[] otherVertices = ArrayPool<Vector3>.Shared.Rent(3);
            Vector3[] otherNormals = ArrayPool<Vector3>.Shared.Rent(3);
            ushort[] otherIndices = ArrayPool<ushort>.Shared.Rent(3);
            ushort[] otherMaterials = ArrayPool<ushort>.Shared.Rent(1);
            ushort[] otherFlags = ArrayPool<ushort>.Shared.Rent(1);
            otherVertices[0] = new Vector3(2f, 0f, 0f);
            otherVertices[1] = new Vector3(3f, 0f, 0f);
            otherVertices[2] = new Vector3(3f, 0f, 1f);
            otherNormals.AsSpan(0, 3).Fill(Vector3.UnitY);
            otherIndices[0] = 0;
            otherIndices[1] = 1;
            otherIndices[2] = 2;
            otherMaterials[0] = 7;
            otherFlags[0] = 0x0080;
            SurfacePacketMetadata otherMetadata = sourceMetadata with
            {
                ChunkX = 5,
                OriginX = 160,
                SourceVersion = 102
            };
            SurfacePacket secondPacket = new(
                otherVertices, otherNormals, otherIndices,
                otherMaterials, otherFlags,
                vertexCount: 3, indexCount: 3,
                metadata: otherMetadata);
            otherPacket = secondPacket;

            otherAdapted = VoxelChunkMesher.AdaptSurfacePackets(
                [secondPacket], new TerrainPalette());
            List<VoxelMeshData> mixedSources = new(adapted.Length + otherAdapted.Length);
            mixedSources.AddRange(adapted);
            mixedSources.AddRange(otherAdapted);
            int[] mixedOwners = new int[mixedSources.Count];
            Array.Fill(mixedOwners, 0, 0, adapted.Length);
            Array.Fill(mixedOwners, 1, adapted.Length, otherAdapted.Length);
            mixedCombined = VoxelChunkMesher.CombineSurfaceData(
                mixedSources,
                mixedOwners,
                regionCount: 2,
                out VoxelRegionMeshRange[][] mixedRangesByRegion);

            bool mixedMetadataAggregated =
                mixedCombined.Length == 1 &&
                mixedCombined[0].Metadata == default &&
                mixedRangesByRegion.Length == 2 &&
                mixedRangesByRegion[0].Length == adapted.Length &&
                mixedRangesByRegion[1].Length == otherAdapted.Length;

            bool hasMaterial2 = false;
            bool hasMaterial513 = false;
            bool flagsCorrect = true;
            int triangles = 0;

            foreach (VoxelMeshData mesh in adapted)
            {
                ReadOnlySpan<ushort> meshMaterials = mesh.TriangleMaterials;
                ReadOnlySpan<ushort> meshFlags = mesh.TriangleFlags;
                if (meshMaterials.Length != mesh.TriangleCount ||
                    meshFlags.Length != mesh.TriangleCount)
                    return (false, "Raylib page metadata length differs from triangle count.");

                for (int i = 0; i < mesh.TriangleCount; i++)
                {
                    triangles++;
                    ushort id = meshMaterials[i];
                    ushort flag = meshFlags[i];

                    hasMaterial2 |= id == 2;
                    hasMaterial513 |= id == 513;
                    flagsCorrect &=
                        (id == 2 && flag == 0x0001) ||
                        (id == 513 && flag == 0x0024);
                }
            }

            bool passed =
                adapted.Length == 2 &&
                triangles == 2 &&
                hasMaterial2 &&
                hasMaterial513 &&
                flagsCorrect &&
                combinedMetadataPreserved &&
                combinedViewPreserved &&
                mixedMetadataAggregated;

            return (
                passed,
                $"groups={adapted.Length} triangles={triangles} " +
                $"material2={hasMaterial2} material513={hasMaterial513} flags={flagsCorrect} " +
                $"combinedMetadata={combinedMetadataPreserved} view={combinedViewPreserved} " +
                $"mixedMetadata={mixedMetadataAggregated}");
        }
        finally
        {
            packet.ReturnCpuArrays();
            otherPacket?.ReturnCpuArrays();
            combinedView?.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in mixedCombined)
                mesh.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in otherAdapted)
                mesh.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in combined)
                mesh.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in adapted)
                mesh.ReturnCpuArrays();
        }
    }

    private static (bool Passed, string Detail) TestManyMaterialGroups()
    {
        const int groupCount = 48;
        Vector3[] vertices = ArrayPool<Vector3>.Shared.Rent(groupCount * 3);
        Vector3[] normals = ArrayPool<Vector3>.Shared.Rent(groupCount * 3);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(groupCount * 3);
        ushort[] materials = ArrayPool<ushort>.Shared.Rent(groupCount);
        ushort[] flags = ArrayPool<ushort>.Shared.Rent(groupCount);

        for (int triangle = 0; triangle < groupCount; triangle++)
        {
            int vertex = triangle * 3;
            float x = triangle * 2f;
            vertices[vertex] = new Vector3(x, 0f, 0f);
            vertices[vertex + 1] = new Vector3(x + 1f, 0f, 0f);
            vertices[vertex + 2] = new Vector3(x, 0f, 1f);
            indices[vertex] = (ushort)vertex;
            indices[vertex + 1] = (ushort)(vertex + 1);
            indices[vertex + 2] = (ushort)(vertex + 2);
            materials[triangle] = (ushort)(triangle + 1);
            flags[triangle] = (ushort)(1 << (triangle % 15));
        }

        normals.AsSpan(0, groupCount * 3).Fill(Vector3.UnitY);
        SurfacePacket packet = new(
            vertices, normals, indices, materials, flags,
            vertexCount: groupCount * 3,
            indexCount: groupCount * 3);
        VoxelMeshData[] adapted = Array.Empty<VoxelMeshData>();

        try
        {
            adapted = VoxelChunkMesher.AdaptSurfacePackets(
                [packet], new TerrainPalette());

            int triangleCount = 0;
            bool groupsValid = adapted.Length == groupCount;
            foreach (VoxelMeshData mesh in adapted)
            {
                groupsValid &= mesh.TriangleCount == 1 &&
                    mesh.VertexCount == 3 &&
                    mesh.TriangleMaterials.Length == 1 &&
                    mesh.TriangleFlags.Length == 1 &&
                    mesh.TexCoords2.Length == mesh.VertexCount;

                if (mesh.TriangleCount != 1)
                    continue;

                ushort material = mesh.TriangleMaterials[0];
                ushort surfaceFlags = mesh.TriangleFlags[0];
                groupsValid &= material is >= 1 and <= groupCount;
                for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
                    groupsValid &= mesh.TexCoords2[vertex] == new Vector2(material, surfaceFlags);
                groupsValid &= mesh.Indices.Length == 3 &&
                    mesh.Indices[0] == 0 &&
                    mesh.Indices[1] == 1 &&
                    mesh.Indices[2] == 2;
                triangleCount += mesh.TriangleCount;
            }

            bool passed = groupsValid && triangleCount == groupCount;
            return (
                passed,
                $"sourceTriangles={groupCount} groups={adapted.Length} " +
                $"outputTriangles={triangleCount} isolated={groupsValid}");
        }
        finally
        {
            packet.ReturnCpuArrays();
            foreach (VoxelMeshData mesh in adapted)
                mesh.ReturnCpuArrays();
        }
    }

    private static (bool Passed, string Detail) TestSurfaceHashIncludesTriangleMetadata()
    {
        VoxelMeshData geometry = CreateHashTestMesh(materialId: 2, flags: 0x0001);
        VoxelMeshData materialChanged = CreateHashTestMesh(materialId: 513, flags: 0x0001);
        VoxelMeshData flagsChanged = CreateHashTestMesh(materialId: 2, flags: 0x0024);
        VoxelMeshData sourceVersionChanged = CreateHashTestMesh(
            materialId: 2,
            flags: 0x0001,
            metadata: new SurfacePacketMetadata(
                ChunkX: 1, ChunkY: 0, ChunkZ: 0,
                OriginX: 64, OriginY: 0, OriginZ: 0,
                Step: 4, CellsPerAxis: 32,
                SourceVersion: 900, BaseVersion: 3,
                RequestRevision: 12,
                MesherVersion: TerrainSurfaceMesher.MesherVersion,
                CutLayer: -1));

        try
        {
            ulong baseHash = VoxelTerrainRenderer.ComputeMeshHash([geometry]);
            ulong materialHash = VoxelTerrainRenderer.ComputeMeshHash([materialChanged]);
            ulong flagsHash = VoxelTerrainRenderer.ComputeMeshHash([flagsChanged]);
            ulong sourceVersionHash = VoxelTerrainRenderer.ComputeMeshHash([sourceVersionChanged]);

            bool materialIncluded = baseHash != materialHash;
            bool flagsIncluded = baseHash != flagsHash;
            bool sourceVersionExcluded = baseHash == sourceVersionHash;
            bool passed = materialIncluded && flagsIncluded && sourceVersionExcluded;

            return (
                passed,
                $"base={baseHash:X16} material={materialHash:X16} flags={flagsHash:X16} source={sourceVersionHash:X16} " +
                $"materialIncluded={materialIncluded} flagsIncluded={flagsIncluded} " +
                $"sourceVersionExcluded={sourceVersionExcluded}");
        }
        finally
        {
            geometry.ReturnCpuArrays();
            materialChanged.ReturnCpuArrays();
            flagsChanged.ReturnCpuArrays();
            sourceVersionChanged.ReturnCpuArrays();
        }
    }

    private static VoxelMeshData CreateHashTestMesh(
        ushort materialId,
        ushort flags,
        SurfacePacketMetadata metadata = default)
    {
        Vector3[] vertices = ArrayPool<Vector3>.Shared.Rent(3);
        Vector3[] normals = ArrayPool<Vector3>.Shared.Rent(3);
        byte[] colors = ArrayPool<byte>.Shared.Rent(12);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(3);
        ushort[] materials = ArrayPool<ushort>.Shared.Rent(1);
        ushort[] triangleFlags = ArrayPool<ushort>.Shared.Rent(1);

        vertices[0] = new Vector3(0f, 0f, 0f);
        vertices[1] = new Vector3(1f, 0f, 0f);
        vertices[2] = new Vector3(0f, 0f, 1f);
        normals.AsSpan(0, 3).Fill(Vector3.UnitY);
        colors.AsSpan(0, 12).Fill(255);
        indices[0] = 0;
        indices[1] = 1;
        indices[2] = 2;
        materials[0] = materialId;
        triangleFlags[0] = flags;

        return new VoxelMeshData(
            vertices, normals, colors, indices,
            materials, triangleFlags,
            vertexCount: 3, indexCount: 3,
            metadata: metadata);
    }

    private static (bool Passed, string Detail) TestBaseSurfaceCopy()
    {
        WorldMap world = new(regionsX: 1, regionsY: 1, layerCount: 16);
        long baseVersion = world.Voxels.BaseVersion;
        world.SetRegionSolidHeight(0, 0, height: 12, materialId: 7);

        int count = world.TileWidth * world.TileHeight;
        ushort[] heights = new ushort[count];
        ushort[] materials = new ushort[count];
        world.CopyBaseSurfaceData(heights, materials);

        bool copied = world.Voxels.BaseVersion > baseVersion &&
            heights[0] == 12 &&
            heights[count - 1] == 12 &&
            materials[0] == 7 &&
            materials[count - 1] == 7;

        return (
            copied,
            $"tiles={count} first=({heights[0]},{materials[0]}) " +
            $"last=({heights[^1]},{materials[^1]}) baseVersion={baseVersion}->{world.Voxels.BaseVersion}");
    }


    private static (bool Passed, string Detail) TestSparseEditBrickExport()
    {
        WorldMap world = new(regionsX: 1, regionsY: 1, layerCount: 24);
        Vector3 center = new(3.2f, 1.2f, 1.0f);
        world.AddVoxelSphere(center, 0.35f, materialId: 1);
        world.PaintVoxelSphere(center, 0.20f, materialId: 2);

        long version = world.Voxels.Version;
        int storageCount = world.Voxels.EditedChunkStorageCount;
        SparseVoxelField.ChunkCoordinate[] coordinates =
            new SparseVoxelField.ChunkCoordinate[storageCount];
        int chunkCount = world.Voxels.CopyEditedChunkCoordinates(coordinates);

        short[] densityValues = new short[SparseVoxelField.ChunkVoxelCount];
        ulong[] densityMask = new ulong[SparseVoxelField.ChunkMaskWordCount];
        ushort[] materialValues = new ushort[SparseVoxelField.ChunkVoxelCount];
        ulong[] materialMask = new ulong[SparseVoxelField.ChunkMaskWordCount];

        int totalDensityOverrides = 0;
        int totalMaterialOverrides = 0;
        int mismatchedDensity = 0;
        int mismatchedMaterials = 0;
        int densityMaskCount = 0;
        int materialMaskCount = 0;
        bool crossedChunkBoundary = false;
        HashSet<SparseVoxelField.ChunkCoordinate> unique = new();

        for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            SparseVoxelField.ChunkCoordinate key = coordinates[chunkIndex];
            if (!unique.Add(key))
                mismatchedDensity++;

            crossedChunkBoundary |= key.X > 0;

            bool copied = world.Voxels.TryCopyEditedChunkData(
                key,
                densityValues,
                densityMask,
                materialValues,
                materialMask,
                out int densityCount,
                out int materialCount);

            if (!copied)
            {
                mismatchedDensity++;
                continue;
            }

            int densityBits = 0;
            int materialBits = 0;
            for (int word = 0; word < SparseVoxelField.ChunkMaskWordCount; word++)
            {
                densityBits += BitOperations.PopCount(densityMask[word]);
                materialBits += BitOperations.PopCount(materialMask[word]);
            }

            densityMaskCount += densityBits;
            materialMaskCount += materialBits;
            totalDensityOverrides += densityCount;
            totalMaterialOverrides += materialCount;

            if (densityBits != densityCount || materialBits != materialCount)
                mismatchedDensity++;

            for (int index = 0; index < SparseVoxelField.ChunkVoxelCount; index++)
            {
                int localX = index % SparseVoxelField.ChunkSize;
                int localY = index / SparseVoxelField.ChunkSize % SparseVoxelField.ChunkSize;
                int localZ = index / (SparseVoxelField.ChunkSize * SparseVoxelField.ChunkSize);
                int worldX = key.X * SparseVoxelField.ChunkSize + localX;
                int worldY = key.Y * SparseVoxelField.ChunkSize + localY;
                int worldZ = key.Z * SparseVoxelField.ChunkSize + localZ;
                ulong bit = 1UL << (index & 63);
                ulong densityWord = densityMask[index >> 6];
                ulong materialWord = materialMask[index >> 6];

                if ((densityWord & bit) != 0)
                {
                    float copiedDensity =
                        densityValues[index] / SparseVoxelField.DensityScale;
                    float sourceDensity = world.Voxels.GetDensity(worldX, worldY, worldZ);
                    if (MathF.Abs(copiedDensity - sourceDensity) > 0.0001f)
                        mismatchedDensity++;
                }

                if ((materialWord & bit) != 0 &&
                    world.Voxels.GetDensity(worldX, worldY, worldZ) > 0f)
                {
                    ushort sourceMaterial =
                        world.Voxels.GetMaterialId(worldX, worldY, worldZ);
                    if (materialValues[index] != sourceMaterial)
                        mismatchedMaterials++;
                }
            }
        }

        bool passed =
            version == world.Voxels.Version &&
            chunkCount >= 2 &&
            crossedChunkBoundary &&
            totalDensityOverrides > 0 &&
            totalMaterialOverrides > 0 &&
            densityMaskCount == totalDensityOverrides &&
            materialMaskCount == totalMaterialOverrides &&
            mismatchedDensity == 0 &&
            mismatchedMaterials == 0;

        return (
            passed,
            $"chunks={chunkCount}/{storageCount} density={totalDensityOverrides} " +
            $"materials={totalMaterialOverrides} maskBits={densityMaskCount}/{materialMaskCount} " +
            $"boundaryCrossed={crossedChunkBoundary} densityMismatch={mismatchedDensity} " +
            $"materialMismatch={mismatchedMaterials} version={version}");
    }

    private static (bool Passed, string Detail) TestPackedSparseEditAtlas()
    {
        WorldMap world = new(regionsX: 1, regionsY: 1, layerCount: 24);
        Vector3 center = new(1.6f, 1.2f, 1.0f);
        world.AddVoxelSphere(center, 0.35f, materialId: 1);
        world.PaintVoxelSphere(center, 0.20f, materialId: 2);

        // Create an actual zero-valued density override at a known lattice node.
        // If the current sample is air, AddSphere places its boundary there;
        // if it is solid, CarveSphere places its boundary there.
        int zeroX = -1;
        int zeroY = -1;
        int zeroZ = -1;
        float previousZeroDensity = 0f;
        for (int z = 0; z < 16 && zeroX < 0; z++)
        for (int y = 0; y < world.Voxels.Height && zeroX < 0; y++)
        for (int x = 32; x < 48; x++)
        {
            float density = world.Voxels.GetDensity(x, y, z);
            if (MathF.Abs(density) <= 0.01f)
                continue;

            zeroX = x;
            zeroY = y;
            zeroZ = z;
            previousZeroDensity = density;
            break;
        }

        if (zeroX < 0)
            return (false, "could not find a non-zero lattice sample for zero override test");

        const float zeroBoundaryRadiusVoxels = 1.25f;
        Vector3 zeroBoundaryCenter = new(
            (zeroX + 0.5f + zeroBoundaryRadiusVoxels) * SparseVoxelField.VoxelSizeMeters,
            (zeroY + 0.5f) * SparseVoxelField.VoxelSizeMeters,
            (zeroZ + 0.5f) * SparseVoxelField.VoxelSizeMeters);
        if (previousZeroDensity > 0f)
            world.CarveVoxelSphere(
                zeroBoundaryCenter,
                zeroBoundaryRadiusVoxels * SparseVoxelField.VoxelSizeMeters);
        else
            world.AddVoxelSphere(
                zeroBoundaryCenter,
                zeroBoundaryRadiusVoxels * SparseVoxelField.VoxelSizeMeters,
                materialId: 1);

        long version = world.Voxels.Version;
        VoxelEditAtlasData atlas = VoxelEditAtlasData.Build(world.Voxels);
        SparseVoxelField.ChunkCoordinate[] coordinates =
            new SparseVoxelField.ChunkCoordinate[world.Voxels.EditedChunkStorageCount];
        int chunkCount = world.Voxels.CopyEditedChunkCoordinates(coordinates);

        int densityOverrides = 0;
        int materialOverrides = 0;
        int densityMismatches = 0;
        int materialMismatches = 0;
        int lookupMisses = 0;
        HashSet<ushort> slots = new();
        bool zeroDensityOverridePreserved =
            atlas.TryGetDensity(zeroX, zeroY, zeroZ, out short zeroOverride) &&
            zeroOverride == 0;

        for (int i = 0; i < chunkCount; i++)
        {
            SparseVoxelField.ChunkCoordinate coordinate = coordinates[i];
            if (!atlas.TryGetSlot(coordinate, out ushort slot) || !slots.Add(slot))
                lookupMisses++;

            int startX = coordinate.X * SparseVoxelField.ChunkSize;
            int startY = coordinate.Y * SparseVoxelField.ChunkSize;
            int startZ = coordinate.Z * SparseVoxelField.ChunkSize;

            for (int localZ = 0; localZ < SparseVoxelField.ChunkSize; localZ++)
            for (int localY = 0; localY < SparseVoxelField.ChunkSize; localY++)
            for (int localX = 0; localX < SparseVoxelField.ChunkSize; localX++)
            {
                int x = startX + localX;
                int y = startY + localY;
                int z = startZ + localZ;

                bool hasDensity = atlas.TryGetDensity(x, y, z, out short packedDensity);
                if (hasDensity)
                {
                    densityOverrides++;
                    float actual = packedDensity / SparseVoxelField.DensityScale;
                    float expected = world.Voxels.GetDensity(x, y, z);
                    if (MathF.Abs(actual - expected) > 0.0001f)
                        densityMismatches++;
                }

                bool hasMaterial = atlas.TryGetMaterial(x, y, z, out ushort packedMaterial);
                if (hasMaterial)
                {
                    materialOverrides++;
                    float density = world.Voxels.GetDensity(x, y, z);
                    if (density > 0f &&
                        packedMaterial != world.Voxels.GetMaterialId(x, y, z))
                    {
                        materialMismatches++;
                    }
                }
            }
        }

        int editedSubvoxelCompared = 0;
        int editedSubvoxelMismatches = 0;
        float maximumEditedSubvoxelError = 0f;
        for (float z = 5.23f; z <= 14f; z += 0.43f)
        for (float y = 7.31f; y <= 15f; y += 0.41f)
        for (float x = 12.23f; x <= 19f; x += 0.37f)
        {
            float atlasDensity = SampleEditedAtlasDensity(
                world.Voxels, atlas, x, y, z);
            float sourceDensity = world.Voxels.SampleDensity(x, y, z);
            float error = MathF.Abs(atlasDensity - sourceDensity);
            maximumEditedSubvoxelError = MathF.Max(maximumEditedSubvoxelError, error);
            editedSubvoxelCompared++;
            if (error > 0.0001f)
                editedSubvoxelMismatches++;
        }

        WorldMap emptyWorld = new(regionsX: 1, regionsY: 1, layerCount: 24);
        VoxelEditAtlasData emptyAtlas = VoxelEditAtlasData.Build(emptyWorld.Voxels);
        bool emptyIsEmpty = emptyAtlas.ChunkCount == 0 &&
            emptyAtlas.DataPixels.Length == 0 &&
            emptyAtlas.PresencePixels.Length == 0;

        bool passed =
            version == atlas.SourceVersion &&
            atlas.ChunkCount == chunkCount &&
            atlas.ChunkCount >= 2 &&
            atlas.DataPixels.Length == atlas.AtlasWidth * atlas.AtlasHeight * 4 &&
            atlas.PresencePixels.Length == atlas.AtlasWidth * atlas.AtlasHeight &&
            atlas.LookupCapacity >= atlas.ChunkCount * 2 &&
            atlas.MaximumLookupProbes > 0 &&
            lookupMisses == 0 &&
            zeroDensityOverridePreserved &&
            densityOverrides > 0 &&
            materialOverrides > 0 &&
            densityMismatches == 0 &&
            materialMismatches == 0 &&
            editedSubvoxelCompared > 0 &&
            editedSubvoxelMismatches == 0 &&
            !atlas.TryGetDensity(world.Voxels.Width, 0, 0, out _) &&
            !atlas.TryGetMaterial(0, world.Voxels.Height, 0, out _) &&
            emptyIsEmpty;

        return (
            passed,
            $"chunks={atlas.ChunkCount} atlas={atlas.AtlasWidth}x{atlas.AtlasHeight} " +
            $"data={FormatBytes(atlas.DataPixels.Length)} flags={FormatBytes(atlas.PresencePixels.Length)} " +
            $"lookup={atlas.LookupCapacity}x{atlas.MaximumLookupProbes} slots={slots.Count} " +
            $"density={densityOverrides} materials={materialOverrides} " +
            $"densityMismatch={densityMismatches} materialMismatch={materialMismatches} " +
            $"editedSubvoxel={editedSubvoxelCompared} mismatches={editedSubvoxelMismatches} " +
            $"maxError={maximumEditedSubvoxelError:0.000000} zeroOverride={zeroDensityOverridePreserved} " +
            $"lookupMiss={lookupMisses} emptyAtlas={emptyIsEmpty}");
    }

    private static (bool Passed, string Detail) TestBaseDensityParity()
    {
        WorldMap world = new(regionsX: 1, regionsY: 1, layerCount: 64);

        int[] anchorX = [0, 37, 91, 145, 191];
        int[] anchorZ = [0, 43, 88, 139, 191];
        foreach (int z in anchorZ)
        foreach (int x in anchorX)
        {
            ushort height = (ushort)MathF.Round((55 + ((x * 7 + z * 11) % 55)) * 0.5f);
            world.SetSolidHeight(x, z, height, materialId: 1);
        }

        int tileCount = world.TileWidth * world.TileHeight;
        ushort[] heights = new ushort[tileCount];
        ushort[] materials = new ushort[tileCount];
        world.CopyBaseSurfaceData(heights, materials);

        int[] sampleX = [0, 1, 2, 4, 5, 5, 24, 185, 458, 725, 955, 958, 959];
        int[] sampleZ = [0, 1, 2, 4, 5, 5, 22, 215, 440, 695, 950, 958, 959];
        int compared = 0;
        int mismatches = 0;
        int subvoxelCompared = 0;
        int subvoxelMismatches = 0;
        int gradientCompared = 0;
        int gradientAngleMismatches = 0;
        float maximumGradientError = 0f;
        float maximumNormalAngleDegrees = 0f;
        float maximumRelativeGradientLengthError = 0f;
        int cornerCompared = 0;
        int cornerMismatches = 0;
        float maximumCornerError = 0f;
        float maximumError = 0f;
        float maximumSubvoxelError = 0f;
        Vector3 maximumSubvoxelPosition = default;
        Vector3 maximumShaderGradient = default;
        Vector3 maximumSourceGradient = default;
        Vector3 maximumGradientPosition = default;
        Vector3 maximumShaderNormal = default;
        Vector3 maximumSourceNormal = default;
        float maximumShaderDensity = 0f;
        float maximumSourceDensity = 0f;
        List<string> mismatchDetails = new(20);

        foreach (int z in sampleZ)
        foreach (int x in sampleX)
        for (int y = 0; y < world.Voxels.Height; y++)
        {
            float worldX = (x + 0.5f) * SparseVoxelField.VoxelSizeMeters;
            float worldY = (y + 0.5f) * SparseVoxelField.VoxelSizeMeters;
            float worldZ = (z + 0.5f) * SparseVoxelField.VoxelSizeMeters;
            float shaderDensity = SampleShaderBaseDensity(
                heights, world.TileWidth, world.TileHeight,
                world.Voxels.Width, world.Voxels.Height, world.Voxels.Depth,
                worldX, worldY, worldZ);

            // Compare the continuous trilinear field at the exact same world position.
            // Multiplying a one-metre cell centre by one sample/m can round a few ulps
            // either side of the integer lattice coordinate, especially at the far edge.
            float sourceDensity = world.Voxels.SampleDensity(
                worldX * SparseVoxelField.SamplesPerMeter - 0.5f,
                worldY * SparseVoxelField.SamplesPerMeter - 0.5f,
                worldZ * SparseVoxelField.SamplesPerMeter - 0.5f);
            float error = MathF.Abs(shaderDensity - sourceDensity);
            maximumError = MathF.Max(maximumError, error);
            compared++;

            if (error > 0.0001f)
            {
                mismatches++;
                if (mismatchDetails.Count < 20)
                    mismatchDetails.Add(
                        $"grid=({x},{y},{z}) shader={shaderDensity:0.000000} " +
                        $"source={sourceDensity:0.000000} error={error:0.000000}");
            }

            if (y >= world.Voxels.Height - 2)
                continue;

            float subvoxelX = x + 0.23f;
            float subvoxelY = y + 0.31f;
            float subvoxelZ = z + 0.67f;
            float shaderSubvoxel = SampleShaderBaseDensity(
                heights, world.TileWidth, world.TileHeight,
                world.Voxels.Width, world.Voxels.Height, world.Voxels.Depth,
                (subvoxelX + 0.5f) * SparseVoxelField.VoxelSizeMeters,
                (subvoxelY + 0.5f) * SparseVoxelField.VoxelSizeMeters,
                (subvoxelZ + 0.5f) * SparseVoxelField.VoxelSizeMeters);

            int cornerX = (int)MathF.Floor(subvoxelX);
            int cornerY = (int)MathF.Floor(subvoxelY);
            int cornerZ = (int)MathF.Floor(subvoxelZ);
            for (int dz = 0; dz <= 1; dz++)
            for (int dy = 0; dy <= 1; dy++)
            for (int dx = 0; dx <= 1; dx++)
            {
                int sx = cornerX + dx;
                int sy = cornerY + dy;
                int sz = cornerZ + dz;
                float shaderNode = SampleShaderBaseVoxelDensity(
                    heights, world.TileWidth, world.TileHeight,
                    world.Voxels.Width, world.Voxels.Height, world.Voxels.Depth,
                    sx, sy, sz);
                float sourceNode = world.Voxels.GetDensity(sx, sy, sz);
                float nodeError = MathF.Abs(shaderNode - sourceNode);
                maximumCornerError = MathF.Max(maximumCornerError, nodeError);
                cornerCompared++;
                if (nodeError > 0.0001f)
                {
                    cornerMismatches++;
                    if (mismatchDetails.Count < 20)
                        mismatchDetails.Add(
                            $"corner=({sx},{sy},{sz}) shader={shaderNode:0.000} " +
                            $"source={sourceNode:0.000} error={nodeError:0.000}");
                }
            }

            float sourceSubvoxel = world.Voxels.SampleDensity(
                subvoxelX, subvoxelY, subvoxelZ);
            Vector3 shaderGradient = SampleShaderTrilinearGradient(
                heights,
                world.TileWidth,
                world.TileHeight,
                world.Voxels.Width,
                world.Voxels.Height,
                world.Voxels.Depth,
                subvoxelX,
                subvoxelY,
                subvoxelZ);
            // Keep both probes inside the same trilinear cell. A 0.001
            // step magnifies float rounding in density values; 0.05 remains
            // below every test fraction's distance to a cell boundary.
            const float gradientEpsilon = 0.05f;
            Vector3 sourceGradient = new(
                (world.Voxels.SampleDensity(subvoxelX + gradientEpsilon, subvoxelY, subvoxelZ) -
                 world.Voxels.SampleDensity(subvoxelX - gradientEpsilon, subvoxelY, subvoxelZ)) /
                 (2f * gradientEpsilon),
                (world.Voxels.SampleDensity(subvoxelX, subvoxelY + gradientEpsilon, subvoxelZ) -
                 world.Voxels.SampleDensity(subvoxelX, subvoxelY - gradientEpsilon, subvoxelZ)) /
                 (2f * gradientEpsilon),
                (world.Voxels.SampleDensity(subvoxelX, subvoxelY, subvoxelZ + gradientEpsilon) -
                 world.Voxels.SampleDensity(subvoxelX, subvoxelY, subvoxelZ - gradientEpsilon)) /
                 (2f * gradientEpsilon));
            float gradientError = Vector3.Distance(shaderGradient, sourceGradient);
            float sourceGradientLength = sourceGradient.Length();
            float shaderGradientLength = shaderGradient.Length();
            float relativeLengthError = gradientError /
                MathF.Max(sourceGradientLength, 1f);
            maximumRelativeGradientLengthError = MathF.Max(
                maximumRelativeGradientLengthError,
                relativeLengthError);

            float normalAngleDegrees = 0f;
            if (sourceGradientLength > 1e-4f && shaderGradientLength > 1e-4f)
            {
                float normalDot = Math.Clamp(
                    Vector3.Dot(shaderGradient, sourceGradient) /
                    (shaderGradientLength * sourceGradientLength),
                    -1f,
                    1f);
                normalAngleDegrees = MathF.Acos(normalDot) *
                    (180f / MathF.PI);
            }
            else if (sourceGradientLength <= 1e-4f &&
                     shaderGradientLength > 1e-4f)
            {
                normalAngleDegrees = 180f;
            }

            if (gradientError > maximumGradientError)
            {
                maximumGradientError = gradientError;
                maximumGradientPosition = new Vector3(subvoxelX, subvoxelY, subvoxelZ);
                maximumShaderGradient = shaderGradient;
                maximumSourceGradient = sourceGradient;
                maximumShaderNormal = shaderGradientLength > 1e-4f
                    ? shaderGradient / shaderGradientLength
                    : Vector3.Zero;
                maximumSourceNormal = sourceGradientLength > 1e-4f
                    ? sourceGradient / sourceGradientLength
                    : Vector3.Zero;
            }

            maximumNormalAngleDegrees = MathF.Max(
                maximumNormalAngleDegrees,
                normalAngleDegrees);
            gradientCompared++;

            if (normalAngleDegrees > 0.5f)
            {
                gradientAngleMismatches++;
                if (mismatchDetails.Count < 20)
                    mismatchDetails.Add(
                        $"normal p=({subvoxelX:0.00},{subvoxelY:0.00},{subvoxelZ:0.00}) " +
                        $"shader=({shaderGradient.X:0.000},{shaderGradient.Y:0.000},{shaderGradient.Z:0.000}) " +
                        $"source=({sourceGradient.X:0.000},{sourceGradient.Y:0.000},{sourceGradient.Z:0.000}) " +
                        $"angle={normalAngleDegrees:0.000}deg");
            }

            float subvoxelError = MathF.Abs(shaderSubvoxel - sourceSubvoxel);
            maximumSubvoxelError = MathF.Max(maximumSubvoxelError, subvoxelError);
            if (subvoxelError > maximumSubvoxelError - 1e-7f)
            {
                maximumSubvoxelPosition = new Vector3(subvoxelX, subvoxelY, subvoxelZ);
                maximumShaderDensity = shaderSubvoxel;
                maximumSourceDensity = sourceSubvoxel;
            }
            subvoxelCompared++;

            if (subvoxelError > 0.05f)
            {
                subvoxelMismatches++;
                if (mismatchDetails.Count < 12)
                    mismatchDetails.Add(
                        $"p=({subvoxelX:0.00},{subvoxelY:0.00},{subvoxelZ:0.00}) " +
                        $"shader={shaderSubvoxel:0.000} source={sourceSubvoxel:0.000} " +
                        $"error={subvoxelError:0.000}");
            }
        }

        return (
            mismatches == 0 && subvoxelMismatches == 0 &&
            gradientAngleMismatches == 0 && cornerMismatches == 0,
            $"grid={compared} mismatches={mismatches} maxError={maximumError:0.000000} " +
            $"subvoxel={subvoxelCompared} mismatches={subvoxelMismatches} maxError={maximumSubvoxelError:0.000000} " +
            $"corners={cornerCompared} mismatches={cornerMismatches} maxError={maximumCornerError:0.000000} " +
            $"gradient={gradientCompared} angleMismatches={gradientAngleMismatches} maxAngle={maximumNormalAngleDegrees:0.000}deg " +
            $"maxVectorError={maximumGradientError:0.000000} maxRelativeLengthError={maximumRelativeGradientLengthError:0.000000} " +
            $"gradientAt={maximumGradientPosition} shaderGradient={maximumShaderGradient} sourceGradient={maximumSourceGradient} " +
            $"shaderNormal={maximumShaderNormal} sourceNormal={maximumSourceNormal} " +
            $"maxAt={maximumSubvoxelPosition} shader={maximumShaderDensity:0.000} source={maximumSourceDensity:0.000} " +
            string.Join(" | ", mismatchDetails));
    }

    private static float SampleEditedAtlasDensity(
        SparseVoxelField field,
        VoxelEditAtlasData atlas,
        float x,
        float y,
        float z)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float tx = x - x0;
        float ty = y - y0;
        float tz = z - z0;

        float d000 = GetEditedCorner(field, atlas, x0, y0, z0);
        float d100 = GetEditedCorner(field, atlas, x0 + 1, y0, z0);
        float d010 = GetEditedCorner(field, atlas, x0, y0 + 1, z0);
        float d110 = GetEditedCorner(field, atlas, x0 + 1, y0 + 1, z0);
        float d001 = GetEditedCorner(field, atlas, x0, y0, z0 + 1);
        float d101 = GetEditedCorner(field, atlas, x0 + 1, y0, z0 + 1);
        float d011 = GetEditedCorner(field, atlas, x0, y0 + 1, z0 + 1);
        float d111 = GetEditedCorner(field, atlas, x0 + 1, y0 + 1, z0 + 1);

        float x00 = LerpShaderNoise(d000, d100, tx);
        float x10 = LerpShaderNoise(d010, d110, tx);
        float x01 = LerpShaderNoise(d001, d101, tx);
        float x11 = LerpShaderNoise(d011, d111, tx);
        return LerpShaderNoise(
            LerpShaderNoise(x00, x10, ty),
            LerpShaderNoise(x01, x11, ty),
            tz);
    }

    private static float GetEditedCorner(
        SparseVoxelField field,
        VoxelEditAtlasData atlas,
        int x,
        int y,
        int z)
    {
        if (atlas.TryGetDensity(x, y, z, out short density))
            return density / SparseVoxelField.DensityScale;

        return field.GetDensity(x, y, z);
    }

    private static float SampleShaderBaseDensity(
        ushort[] heights,
        int width,
        int depth,
        int sampleWidth,
        int sampleHeight,
        int sampleDepth,
        float worldX,
        float worldY,
        float worldZ)
    {
        float voxelX = worldX * SparseVoxelField.SamplesPerMeter - 0.5f;
        float voxelY = worldY * SparseVoxelField.SamplesPerMeter - 0.5f;
        float voxelZ = worldZ * SparseVoxelField.SamplesPerMeter - 0.5f;

        return SampleShaderTrilinearDensity(
            heights,
            width,
            depth,
            sampleWidth,
            sampleHeight,
            sampleDepth,
            voxelX,
            voxelY,
            voxelZ);
    }

    private static Vector3 SampleShaderTrilinearGradient(
        ushort[] heights,
        int width,
        int depth,
        int sampleWidth,
        int sampleHeight,
        int sampleDepth,
        float x,
        float y,
        float z)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float tx = x - x0;
        float ty = y - y0;
        float tz = z - z0;

        float d000 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0, z0);
        float d100 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0, z0);
        float d010 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0 + 1, z0);
        float d110 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0 + 1, z0);
        float d001 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0, z0 + 1);
        float d101 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0, z0 + 1);
        float d011 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0 + 1, z0 + 1);
        float d111 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0 + 1, z0 + 1);

        float x00 = LerpShaderNoise(d000, d100, tx);
        float x10 = LerpShaderNoise(d010, d110, tx);
        float x01 = LerpShaderNoise(d001, d101, tx);
        float x11 = LerpShaderNoise(d011, d111, tx);
        float dx0 = LerpShaderNoise(d100 - d000, d110 - d010, ty);
        float dx1 = LerpShaderNoise(d101 - d001, d111 - d011, ty);
        float dy0 = LerpShaderNoise(d010 - d000, d110 - d100, tx);
        float dy1 = LerpShaderNoise(d011 - d001, d111 - d101, tx);
        float dz0 = LerpShaderNoise(x00, x10, ty);
        float dz1 = LerpShaderNoise(x01, x11, ty);

        return new Vector3(
            LerpShaderNoise(dx0, dx1, tz),
            LerpShaderNoise(dy0, dy1, tz),
            dz1 - dz0);
    }

    private static float SampleShaderTrilinearDensity(
        ushort[] heights, int width, int depth,
        int sampleWidth, int sampleHeight, int sampleDepth,
        float x, float y, float z)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float tx = x - x0;
        float ty = y - y0;
        float tz = z - z0;

        float d000 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0, z0);
        float d100 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0, z0);
        float d010 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0 + 1, z0);
        float d110 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0 + 1, z0);
        float d001 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0, z0 + 1);
        float d101 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0, z0 + 1);
        float d011 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0, y0 + 1, z0 + 1);
        float d111 = SampleShaderBaseVoxelDensity(heights, width, depth, sampleWidth, sampleHeight, sampleDepth, x0 + 1, y0 + 1, z0 + 1);

        float x00 = LerpShaderNoise(d000, d100, tx);
        float x10 = LerpShaderNoise(d010, d110, tx);
        float x01 = LerpShaderNoise(d001, d101, tx);
        float x11 = LerpShaderNoise(d011, d111, tx);
        return LerpShaderNoise(
            LerpShaderNoise(x00, x10, ty),
            LerpShaderNoise(x01, x11, ty),
            tz);
    }

    private static float SampleShaderBaseVoxelDensity(
        ushort[] heights, int width, int depth,
        int sampleWidth, int sampleHeight, int sampleDepth,
        int voxelX, int voxelY, int voxelZ)
    {
        if (voxelX < 0 || voxelY < 0 || voxelZ < 0 ||
            voxelX >= sampleWidth || voxelY >= sampleHeight || voxelZ >= sampleDepth)
            return -1f;

        float worldX = (voxelX + 0.5f) * SparseVoxelField.VoxelSizeMeters;
        float worldZ = (voxelZ + 0.5f) * SparseVoxelField.VoxelSizeMeters;
        float gridX = worldX - 0.5f;
        float gridZ = worldZ - 0.5f;
        int rawX = (int)MathF.Floor(gridX);
        int rawZ = (int)MathF.Floor(gridZ);
        float tx = gridX - rawX;
        float tz = gridZ - rawZ;
        int x0 = Math.Clamp(rawX, 0, width - 1);
        int x1 = Math.Clamp(rawX + 1, 0, width - 1);
        int z0 = Math.Clamp(rawZ, 0, depth - 1);
        int z1 = Math.Clamp(rawZ + 1, 0, depth - 1);
        float h00 = heights[x0 + z0 * width];
        float h10 = heights[x1 + z0 * width];
        float h01 = heights[x0 + z1 * width];
        float h11 = heights[x1 + z1 * width];
        float h0 = h00 + (h10 - h00) * tx;
        float h1 = h01 + (h11 - h01) * tx;
        float surfaceHeight = h0 + (h1 - h0) * tz;
        float derivativeX = (h10 - h00) * (1f - tz) + (h11 - h01) * tz;
        float derivativeZ = (h01 - h00) * (1f - tx) + (h11 - h10) * tx;
        float slopeX = derivativeX * SparseVoxelField.VoxelSizeMeters;
        float slopeZ = derivativeZ * SparseVoxelField.VoxelSizeMeters;
        float gradientLength = MathF.Sqrt(1f + slopeX * slopeX + slopeZ * slopeZ);
        float baseDistance = (surfaceHeight - (voxelY + 0.5f)) / gradientLength;

        return SampleShaderContinuousBaseDensity(
            voxelX, voxelY, voxelZ, baseDistance);
    }

    private static float SampleShaderContinuousBaseDensity(
        float voxelX, float voxelY, float voxelZ, float baseDistance)
    {
        float sourceScale = 10f / SparseVoxelField.SamplesPerMeter;
        float surfaceBand = 2.4f * SparseVoxelField.SamplesPerMeter;
        float surfaceAmplitude = 0.4f * SparseVoxelField.SamplesPerMeter;
        float caveScale = 2.4f * SparseVoxelField.SamplesPerMeter;
        if (baseDistance >= -surfaceBand && baseDistance <= surfaceBand)
        {
            float displacement = SampleShaderNoise(
                voxelX * 0.014f * sourceScale,
                voxelY * 0.020f * sourceScale,
                voxelZ * 0.014f * sourceScale);
            return baseDistance + displacement * surfaceAmplitude;
        }

        if (baseDistance > surfaceBand &&
            baseDistance < SparseVoxelField.ProceduralCaveDepthVoxels)
        {
            float tunnelA = SampleShaderNoise(
                voxelX * 0.022f * sourceScale,
                voxelY * 0.037f * sourceScale,
                voxelZ * 0.022f * sourceScale);
            float tunnelB = SampleShaderNoise(
                voxelX * 0.022f * sourceScale + 19.1f,
                voxelY * 0.037f * sourceScale - 31.7f,
                voxelZ * 0.022f * sourceScale + 7.3f);
            float tunnelField = MathF.Abs(tunnelA) + MathF.Abs(tunnelB) * 0.72f;
            return MathF.Min(baseDistance, (tunnelField - 0.24f) * caveScale);
        }

        return baseDistance;
    }

    private static float SampleShaderNoise(float x, float y, float z)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);

        float tx = SmoothShaderNoise(x - x0);
        float ty = SmoothShaderNoise(y - y0);
        float tz = SmoothShaderNoise(z - z0);

        float x00 = LerpShaderNoise(
            HashShaderNoise(x0, y0, z0),
            HashShaderNoise(x0 + 1, y0, z0),
            tx);
        float x10 = LerpShaderNoise(
            HashShaderNoise(x0, y0 + 1, z0),
            HashShaderNoise(x0 + 1, y0 + 1, z0),
            tx);
        float x01 = LerpShaderNoise(
            HashShaderNoise(x0, y0, z0 + 1),
            HashShaderNoise(x0 + 1, y0, z0 + 1),
            tx);
        float x11 = LerpShaderNoise(
            HashShaderNoise(x0, y0 + 1, z0 + 1),
            HashShaderNoise(x0 + 1, y0 + 1, z0 + 1),
            tx);

        return LerpShaderNoise(
            LerpShaderNoise(x00, x10, ty),
            LerpShaderNoise(x01, x11, ty),
            tz);
    }

    private static float SmoothShaderNoise(float value) =>
        value * value * (3f - 2f * value);

    private static float LerpShaderNoise(float a, float b, float t) =>
        a + (b - a) * t;

    private static float HashShaderNoise(int x, int y, int z)
    {
        unchecked
        {
            uint hash = (uint)x * 0x8DA6B343u ^
                        (uint)y * 0xD8163841u ^
                        (uint)z * 0xCB1AB31Fu;
            hash ^= hash >> 16;
            hash *= 0x7FEB352Du;
            hash ^= hash >> 15;
            hash *= 0x846CA68Bu;
            hash ^= hash >> 16;
            return (hash & 0x00FFFFFFu) *
                (2f / 16777215f) - 1f;
        }
    }

    private static (bool Passed, string Detail) TestSharedHalo()
    {
        const int cells = SparseVoxelField.SpatialMacroSize;
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 40);
        using TerrainBuildInput center = new(field, 1, 1, 1, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput xNeighbor = new(field, 2, 1, 1, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput yNeighbor = new(field, 1, 2, 1, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput zNeighbor = new(field, 1, 1, 2, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput xyNeighbor = new(field, 2, 2, 1, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput xzNeighbor = new(field, 2, 1, 2, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput yzNeighbor = new(field, 1, 2, 2, step: 1, cellsPerAxis: cells);
        using TerrainBuildInput xyzNeighbor = new(field, 2, 2, 2, step: 1, cellsPerAxis: cells);
        center.CaptureAll(); xNeighbor.CaptureAll(); yNeighbor.CaptureAll(); zNeighbor.CaptureAll();
        xyNeighbor.CaptureAll(); xzNeighbor.CaptureAll(); yzNeighbor.CaptureAll(); xyzNeighbor.CaptureAll();

        int xMismatches = 0, yMismatches = 0, zMismatches = 0, diagonalMismatches = 0;
        for (int b = -1; b <= cells + 1; b++)
        for (int a = -1; a <= cells + 1; a++)
        {
            if (MathF.Abs(center.GetDensity(cells, a, b) - xNeighbor.GetDensity(0, a, b)) > 1e-6f) xMismatches++;
            if (MathF.Abs(center.GetDensity(a, cells, b) - yNeighbor.GetDensity(a, 0, b)) > 1e-6f) yMismatches++;
            if (MathF.Abs(center.GetDensity(a, b, cells) - zNeighbor.GetDensity(a, b, 0)) > 1e-6f) zMismatches++;
            if (MathF.Abs(center.GetDensity(cells, cells, b) - xyNeighbor.GetDensity(0, 0, b)) > 1e-6f) diagonalMismatches++;
            if (MathF.Abs(center.GetDensity(cells, a, cells) - xzNeighbor.GetDensity(0, a, 0)) > 1e-6f) diagonalMismatches++;
            if (MathF.Abs(center.GetDensity(a, cells, cells) - yzNeighbor.GetDensity(a, 0, 0)) > 1e-6f) diagonalMismatches++;
        }
        if (MathF.Abs(center.GetDensity(cells, cells, cells) - xyzNeighbor.GetDensity(0, 0, 0)) > 1e-6f) diagonalMismatches++;

        int mismatches = xMismatches + yMismatches + zMismatches + diagonalMismatches;
        return (mismatches == 0,
            $"1m halo mismatches X={xMismatches} Y={yMismatches} Z={zMismatches} diagonal={diagonalMismatches}");
    }

    private static (bool Passed, string Detail) TestSpatialCellIndex()
    {
        SparseVoxelField field = new(
            256, 256, 256,
            static (_, _, _) => 1f,
            static (_, _, _) => (ushort)1,
            static (_, _, _, _) => (-1, -1));

        field.CarveSphere(new Vector3(1.5f, 7.5f, 1.5f), 0.6f);
        field.CarveSphere(new Vector3(40.5f, 7.5f, 40.5f), 0.6f);
        ulong packedMask = field.GetPotentialVerticalSpatialCellMask(0, 0);
        bool lowLevelIndexed = (packedMask & 1UL) != 0 &&
            (packedMask & (1UL << 1)) == 0;

        IVoxelFieldSource localSnapshot = field.CreateChunkSnapshot(
            0, 0, 0, step: 1, cellsPerAxis: SparseVoxelField.ChunkSize);
        bool localEditPresent = localSnapshot.GetDensity(1, 7, 1) < 0f;
        bool distantEditExcluded = localSnapshot.GetDensity(40, 7, 40) > 0f;

        field.ExpandTo(256, 1400, 256);
        field.CarveSphere(new Vector3(1.5f, 110.5f, 1.5f), 0.6f);
        bool highLevelIndexed =
            field.HasPotentialVerticalSpatialCell(0, 0, 3) &&
            !field.HasPotentialVerticalSpatialCell(0, 0, 2);

        bool passed = lowLevelIndexed && localEditPresent && distantEditExcluded && highLevelIndexed;
        return (passed,
            $"lowMask=0x{packedMask:X} localEdit={localEditPresent} distantExcluded={distantEditExcluded} highY={highLevelIndexed}");
    }

    private static (bool Passed, string Detail) TestFlatSurface()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 40);
        using TerrainBuildInput input = new(field, 1, 1, 1, step: 1, cellsPerAxis: 32);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            int vertices = CountVertices(meshes);
            int triangles = CountTriangles(meshes);
            bool flat = AllVerticesAtHeight(meshes, 8f);
            bool upward = AllNormalsPointUp(meshes);

            return (
                vertices > 0 && triangles > 0 && flat && upward,
                $"SurfaceNets packets={meshes.Length} vertices={vertices} triangles={triangles} y=8m flat={flat} upward={upward}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestNaiveFlatSurface()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 40);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1, 32);
        VoxelMeshData[] meshes = VoxelChunkMesher.BuildNaiveSurfaceData(
            input,
            new TerrainPalette(),
            out VoxelMeshDecimationStats stats);

        try
        {
            int vertices = CountVertices(meshes);
            int triangles = CountTriangles(meshes);
            bool flat = AllVerticesAtHeight(meshes, 8f);
            bool upward = AllNormalsPointUp(meshes);

            bool correct =
                vertices == 32 * 32 * 4 &&
                triangles == 32 * 32 * 2 &&
                flat &&
                upward &&
                stats.Collapses == 0 &&
                stats.OriginalVertices == stats.OptimizedVertices;

            return (
                correct,
                $"meshes={meshes.Length} vertices={vertices} triangles={triangles} " +
                $"expectedFaces={32 * 32} flat={flat} upward={upward}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }


    private static (bool Passed, string Detail) TestArbitraryArchSurface()
    {
        DelegateDensityField field = new(
            40, 40, 40,
            static (x, y, z) =>
            {
                float px = x + 0.5f;
                float py = y + 0.5f;
                float pz = z + 0.5f;

                float leftPillar = PositiveBoxSdf(
                    px, py, pz,
                    centerX: 3.75f, centerY: 8.25f, centerZ: 8.25f,
                    halfX: 1.5f, halfY: 6f, halfZ: 1.5f);
                float rightPillar = PositiveBoxSdf(
                    px, py, pz,
                    centerX: 12.25f, centerY: 8.25f, centerZ: 8.25f,
                    halfX: 1.5f, halfY: 6f, halfZ: 1.5f);
                float lintel = PositiveBoxSdf(
                    px, py, pz,
                    centerX: 8f, centerY: 14.25f, centerZ: 8.25f,
                    halfX: 5.5f, halfY: 1.5f, halfZ: 1.5f);

                return MathF.Max(leftPillar, MathF.Max(rightPillar, lintel));
            });

        using TerrainBuildInput input = new(
            field, 0, 0, 0, step: 1, cellsPerAxis: 32);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            bool openingIsAir = field.GetDensity(8, 8, 8) < 0f;
            bool pillarIsSolid = field.GetDensity(4, 8, 8) > 0f;
            bool lintelIsSolid = field.GetDensity(8, 14, 8) > 0f;
            bool validGeometry = ValidateSurfacePackets(
                meshes, out int invalidIndices, out int invalidNormals);
            bool hasThreeDimensionalExtent = TryGetGeometryBounds(
                meshes, out Vector3 minimum, out Vector3 maximum) &&
                maximum.X - minimum.X > 2f &&
                maximum.Y - minimum.Y > 2f &&
                maximum.Z - minimum.Z > 0.4f &&
                minimum.Y < 0.6f &&
                maximum.Y > 3.0f;

            bool passed = openingIsAir && pillarIsSolid && lintelIsSolid &&
                hasThreeDimensionalExtent && validGeometry &&
                CountTriangles(meshes) > 0;

            return (
                passed,
                $"packets={meshes.Length} vertices={CountVertices(meshes)} triangles={CountTriangles(meshes)} " +
                $"openingAir={openingIsAir} pillar={pillarIsSolid} lintel={lintelIsSolid} " +
                $"bounds={minimum}..{maximum} 3dExtent={hasThreeDimensionalExtent} " +
                $"invalidIndices={invalidIndices} invalidNormals={invalidNormals}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static float PositiveBoxSdf(
        float x, float y, float z,
        float centerX, float centerY, float centerZ,
        float halfX, float halfY, float halfZ) =>
        MathF.Min(
            halfX - MathF.Abs(x - centerX),
            MathF.Min(
                halfY - MathF.Abs(y - centerY),
                halfZ - MathF.Abs(z - centerZ)));

    private static (bool Passed, string Detail) TestChunkBoundarySurface()
    {
        DelegateDensityField field = new(
            64, 40, 40,
            static (x, y, z) => x < 32 && y >= 4 && y < 28 && z >= 4 && z < 28 ? 1f : -1f);

        using TerrainBuildInput leftInput = new(
            field, chunkX: 0, chunkY: 0, chunkZ: 0, step: 1, cellsPerAxis: 32);
        using TerrainBuildInput rightInput = new(
            field, chunkX: 1, chunkY: 0, chunkZ: 0, step: 1, cellsPerAxis: 32);

        leftInput.CaptureAll(); rightInput.CaptureAll();
        SurfacePacket[] left = TerrainSurfaceMesher.BuildSurfaceData(leftInput);
        SurfacePacket[] right = TerrainSurfaceMesher.BuildSurfaceData(rightInput);
        try
        {
            // Sample centres are at 31.5m and 32.5m; the crossing is 32m.
            const float boundaryX = 32f;
            int leftBoundaryVertices = CountPlaneVertices(left, boundaryX, positiveX: true);
            int rightBoundaryVertices = CountPlaneVertices(right, boundaryX, positiveX: false);
            bool passed = leftBoundaryVertices > 0 && rightBoundaryVertices == 0 && CountTriangles(right) == 0;
            return (passed,
                $"boundaryX={boundaryX:0.00}m leftOwnedVertices={leftBoundaryVertices} rightDuplicateVertices={rightBoundaryVertices} rightTriangles={CountTriangles(right)}");
        }
        finally
        {
            ReturnSurfacePackets(left);
            ReturnSurfacePackets(right);
        }
    }

    private static int CountPlaneVertices(
        SurfacePacket[] meshes,
        float x,
        bool positiveX)
    {
        int count = 0;
        foreach (SurfacePacket mesh in meshes)
        {
            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            for (int i = 0; i < vertices.Length; i++)
                if (MathF.Abs(vertices[i].X - x) <= 0.0001f &&
                    (positiveX ? normals[i].X > 0.9f : normals[i].X < -0.9f))
                    count++;
        }

        return count;
    }

    private static int CountPlaneVertices(
        VoxelMeshData[] meshes,
        float x,
        bool positiveX)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
        {
            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            for (int i = 0; i < vertices.Length; i++)
            {
                if (MathF.Abs(vertices[i].X - x) > 0.0001f)
                    continue;

                if (positiveX ? normals[i].X > 0.99f : normals[i].X < -0.99f)
                    count++;
            }
        }

        return count;
    }

    private static (bool Passed, string Detail) TestWorstCasePacketSplitting()
    {
        const int cells = 32;
        DelegateDensityField field = new(
            40, 40, 40,
            static (x, y, z) => ((x + y + z) & 1) == 0 ? 1f : -1f);

        using TerrainBuildInput input = new(
            field, 0, 0, 0, step: 1, cellsPerAxis: cells);

        Stopwatch captureTimer = Stopwatch.StartNew();
        input.CaptureAll();
        captureTimer.Stop();

        long managedBytesBefore = GC.GetTotalAllocatedBytes(precise: false);
        Stopwatch meshTimer = Stopwatch.StartNew();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);
        meshTimer.Stop();
        long managedBytesAllocated = Math.Max(
            0L,
            GC.GetTotalAllocatedBytes(precise: false) - managedBytesBefore);

        try
        {
            int vertices = CountVertices(meshes);
            int triangles = CountTriangles(meshes);
            int indices = 0;
            long payloadBytes = 0;
            long rentedArrayBytes = 0;

            foreach (SurfacePacket mesh in meshes)
            {
                indices += mesh.IndexCount;
                payloadBytes += mesh.CpuPayloadBytes;
                rentedArrayBytes += mesh.CpuArrayCapacityBytes;
            }

            bool validPackets = ValidateSurfacePackets(
                meshes, out int invalidIndices, out int invalidNormals);
            bool splitOccurred = meshes.Length > 1;
            bool withinLimits = true;
            foreach (SurfacePacket mesh in meshes)
                withinLimits &=
                    mesh.VertexCount <= TerrainSurfaceMesher.MaximumVerticesPerMesh &&
                    mesh.IndexCount <= TerrainSurfaceMesher.MaximumIndicesPerMesh &&
                    mesh.TriangleMaterials.Length == mesh.TriangleCount &&
                    mesh.TriangleFlags.Length == mesh.TriangleCount;

            bool memoryAccountingValid = rentedArrayBytes >= payloadBytes;
            bool passed = validPackets && withinLimits && splitOccurred &&
                vertices > 0 && triangles > 0 && indices == triangles * 3 &&
                memoryAccountingValid && input.IsCaptured;

            return (
                passed,
                $"cells={cells}^3 packets={meshes.Length} vertices={vertices} " +
                $"indices={indices} triangles={triangles} split={splitOccurred} " +
                $"captureMs={captureTimer.Elapsed.TotalMilliseconds:0.000} " +
                $"meshMs={meshTimer.Elapsed.TotalMilliseconds:0.000} " +
                $"managedAllocated={FormatBytes(managedBytesAllocated)} " +
                $"meshPayload={FormatBytes(payloadBytes)} meshRentals={FormatBytes(rentedArrayBytes)} " +
                $"invalidIndices={invalidIndices} invalidNormals={invalidNormals} " +
                $"withinLimits={withinLimits} memoryAccounting={memoryAccountingValid}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static int CountIndices(VoxelMeshData[] meshes)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
            count += mesh.IndexCount;
        return count;
    }

    private static string FormatBytes(long bytes) =>
        $"{bytes / (1024d * 1024d):0.00} MiB";

    private static bool TryGetGeometryBounds(
        SurfacePacket[] meshes,
        out Vector3 minimum,
        out Vector3 maximum)
    {
        minimum = new Vector3(float.PositiveInfinity);
        maximum = new Vector3(float.NegativeInfinity);
        int count = 0;

        foreach (SurfacePacket mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
        {
            minimum = Vector3.Min(minimum, vertex);
            maximum = Vector3.Max(maximum, vertex);
            count++;
        }

        return count > 0;
    }

    private static bool IsCutSurfaceCovered(
        SurfacePacket[] meshes,
        float x,
        float z)
    {
        foreach (SurfacePacket mesh in meshes)
        {
            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<ushort> indices = mesh.Indices;
            for (int i = 0; i < indices.Length; i += 3)
            {
                int ia = indices[i] - mesh.IndexBase;
                int ib = indices[i + 1] - mesh.IndexBase;
                int ic = indices[i + 2] - mesh.IndexBase;
                if ((uint)ia >= (uint)vertices.Length ||
                    (uint)ib >= (uint)vertices.Length ||
                    (uint)ic >= (uint)vertices.Length)
                    continue;

                if (PointInTriangleXZ(x, z, vertices[ia], vertices[ib], vertices[ic]))
                    return true;
            }
        }

        return false;
    }

    private static bool HasUpwardSurfaceAtHeight(SurfacePacket[] meshes, float height)
    {
        foreach (SurfacePacket mesh in meshes)
        {
            ReadOnlySpan<Vector3> positions = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            for (int i = 0; i < positions.Length; i++)
                if (MathF.Abs(positions[i].Y - height) <= 0.001f &&
                    normals[i].Y > 0.9f)
                    return true;
        }

        return false;
    }

    private static bool HasVertexNear(
        SurfacePacket[] meshes, Vector3 point, float radius)
    {
        float radiusSquared = radius * radius;
        foreach (SurfacePacket mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
            if (Vector3.DistanceSquared(vertex, point) <= radiusSquared)
                return true;

        return false;
    }

    private static bool AllVerticesAtHeight(SurfacePacket[] meshes, float height)
    {
        int count = 0;
        foreach (SurfacePacket mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
        {
            count++;
            if (!float.IsFinite(vertex.Y) || MathF.Abs(vertex.Y - height) > 0.001f)
                return false;
        }

        return count > 0;
    }

    private static bool AllNormalsPointUp(SurfacePacket[] meshes)
    {
        int count = 0;
        foreach (SurfacePacket mesh in meshes)
        foreach (Vector3 normal in mesh.Normals)
        {
            count++;
            if (normal.Y < 0.9f)
                return false;
        }

        return count > 0;
    }

    private static bool TryGetGeometryBounds(
        VoxelMeshData[] meshes,
        out Vector3 minimum,
        out Vector3 maximum)
    {
        minimum = new Vector3(float.PositiveInfinity);
        maximum = new Vector3(float.NegativeInfinity);
        int count = 0;

        foreach (VoxelMeshData mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
        {
            minimum = Vector3.Min(minimum, vertex);
            maximum = Vector3.Max(maximum, vertex);
            count++;
        }

        return count > 0;
    }

    private static bool ValidateMeshPackets(
        VoxelMeshData[] meshes,
        out int invalidIndices,
        out int invalidNormals)
    {
        invalidIndices = 0;
        invalidNormals = 0;

        foreach (VoxelMeshData mesh in meshes)
        {
            if (mesh.VertexCount <= 0 ||
                mesh.VertexCount > VoxelChunkMesher.MaximumVerticesPerMesh ||
                mesh.IndexCount <= 0 ||
                mesh.IndexCount > VoxelChunkMesher.MaximumIndicesPerMesh ||
                mesh.IndexCount % 3 != 0 ||
                mesh.CpuArrayCapacityBytes < mesh.CpuPayloadBytes)
            {
                invalidIndices++;
                continue;
            }

            ReadOnlySpan<ushort> indices = mesh.Indices;
            foreach (ushort index in indices)
            {
                int localIndex = index - mesh.IndexBase;
                if ((uint)localIndex >= (uint)mesh.VertexCount)
                    invalidIndices++;
            }

            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 position = vertices[i];
                Vector3 normal = normals[i];

                if (!float.IsFinite(position.X) ||
                    !float.IsFinite(position.Y) ||
                    !float.IsFinite(position.Z) ||
                    !float.IsFinite(normal.X) ||
                    !float.IsFinite(normal.Y) ||
                    !float.IsFinite(normal.Z) ||
                    MathF.Abs(normal.LengthSquared() - 1f) > 0.02f)
                {
                    invalidNormals++;
                }
            }
        }

        return invalidIndices == 0 && invalidNormals == 0;
    }

    private static (bool Passed, string Detail) TestQemPreservesBoundariesAndHole()
    {
        const int side = 17;
        const int holeMin = 6;
        const int holeMax = 10;

        List<ushort> sourceIndices = new();
        for (int z = 0; z < side - 1; z++)
        for (int x = 0; x < side - 1; x++)
        {
            if (x >= holeMin && x < holeMax &&
                z >= holeMin && z < holeMax)
                continue;

            ushort a = (ushort)(x + z * side);
            ushort b = (ushort)(x + 1 + z * side);
            ushort c = (ushort)(x + (z + 1) * side);
            ushort d = (ushort)(x + 1 + (z + 1) * side);
            sourceIndices.Add(a);
            sourceIndices.Add(c);
            sourceIndices.Add(b);
            sourceIndices.Add(b);
            sourceIndices.Add(c);
            sourceIndices.Add(d);
        }

        int vertexCount = side * side;
        Vector3[] vertices = ArrayPool<Vector3>.Shared.Rent(vertexCount);
        Vector3[] normals = ArrayPool<Vector3>.Shared.Rent(vertexCount);
        byte[] colors = ArrayPool<byte>.Shared.Rent(vertexCount * 4);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(sourceIndices.Count);

        VoxelMeshData? originalMesh = null;
        try
        {
            for (int z = 0; z < side; z++)
            for (int x = 0; x < side; x++)
            {
                int index = x + z * side;
                vertices[index] = new Vector3(x, 8f, z);
                normals[index] = Vector3.UnitY;
                int color = index * 4;
                colors[color] = x < 8 ? (byte)112 : (byte)82;
                colors[color + 1] = x < 8 ? (byte)91 : (byte)112;
                colors[color + 2] = x < 8 ? (byte)68 : (byte)136;
                colors[color + 3] = 255;
            }

            sourceIndices.CopyTo(indices, 0);
            VoxelMeshData original = new(
                vertices, normals, colors, indices,
                vertexCount, sourceIndices.Count);
            originalMesh = original;

            Vector3[] boundaryPoints = BuildGridBoundaryPoints(
                side, holeMin, holeMax);
            int originalTriangles = original.TriangleCount;
            VoxelMeshData[] optimized = VoxelMeshDecimator.Simplify(
                new[] { original },
                maximumErrorMeters: 0.02f,
                out VoxelMeshDecimationStats stats);

            try
            {
                bool reduced = stats.OptimizedTriangles < stats.OriginalTriangles &&
                    stats.OptimizedIndices < stats.OriginalIndices;
                bool holeOpen = !IsCutSurfaceCovered(
                    optimized,
                    holeMin + 0.5f,
                    holeMin + 0.5f);
                bool boundaryPreserved = true;
                foreach (Vector3 point in boundaryPoints)
                {
                    if (HasVertexNear(optimized, point, 0.001f))
                        continue;
                    boundaryPreserved = false;
                    break;
                }

                bool validIndices = true;
                bool validNormals = true;
                foreach (VoxelMeshData mesh in optimized)
                {
                    ReadOnlySpan<ushort> meshIndices = mesh.Indices;
                    ReadOnlySpan<Vector3> meshNormals = mesh.Normals;
                    for (int i = 0; i < meshIndices.Length; i++)
                    {
                        int local = meshIndices[i] - mesh.IndexBase;
                        if ((uint)local >= (uint)mesh.VertexCount)
                        {
                            validIndices = false;
                            break;
                        }
                    }

                    foreach (Vector3 normal in meshNormals)
                        if (!float.IsFinite(normal.X) ||
                            !float.IsFinite(normal.Y) ||
                            !float.IsFinite(normal.Z) ||
                            MathF.Abs(normal.LengthSquared() - 1f) > 0.01f)
                        {
                            validNormals = false;
                            break;
                        }
                }

                bool errorBounded = stats.MaximumErrorMeters <= 0.02001f;
                bool memoryReduced = stats.OptimizedBytes < stats.OriginalBytes;
                bool passed = reduced && holeOpen && boundaryPreserved &&
                    validIndices && validNormals && errorBounded && memoryReduced;

                return (
                    passed,
                    $"vertices={stats.OriginalVertices}->{stats.OptimizedVertices} " +
                    $"triangles={originalTriangles}->{stats.OptimizedTriangles} " +
                    $"bytes={stats.OriginalBytes}->{stats.OptimizedBytes} " +
                    $"collapses={stats.Collapses} error={stats.MaximumErrorMeters:0.0000}m " +
                    $"boundary={stats.PreservedBoundaryVertices} holeOpen={holeOpen} " +
                    $"boundaryPreserved={boundaryPreserved} indices={validIndices} normals={validNormals}");
            }
            finally
            {
                ReturnMeshData(optimized);
            }
        }
        catch
        {
            if (originalMesh != null)
                originalMesh.ReturnCpuArrays();
            else
            {
                ArrayPool<Vector3>.Shared.Return(vertices, clearArray: false);
                ArrayPool<Vector3>.Shared.Return(normals, clearArray: false);
                ArrayPool<byte>.Shared.Return(colors, clearArray: false);
                ArrayPool<ushort>.Shared.Return(indices, clearArray: false);
            }
            throw;
        }
    }

    private static Vector3[] BuildGridBoundaryPoints(
        int side,
        int holeMin,
        int holeMax)
    {
        List<Vector3> points = new();
        for (int coordinate = 0; coordinate < side; coordinate++)
        {
            points.Add(new Vector3(coordinate, 8f, 0f));
            points.Add(new Vector3(coordinate, 8f, side - 1));
            points.Add(new Vector3(0f, 8f, coordinate));
            points.Add(new Vector3(side - 1, 8f, coordinate));
        }

        for (int coordinate = holeMin; coordinate <= holeMax; coordinate++)
        {
            points.Add(new Vector3(holeMin, 8f, coordinate));
            points.Add(new Vector3(holeMax, 8f, coordinate));
            points.Add(new Vector3(coordinate, 8f, holeMin));
            points.Add(new Vector3(coordinate, 8f, holeMax));
        }

        // Both sides of the material transition remain fixed in place.
        for (int z = 0; z < side; z++)
        {
            if (z > holeMin && z < holeMax)
                continue;
            points.Add(new Vector3(7f, 8f, z));
            points.Add(new Vector3(8f, 8f, z));
        }

        return points.ToArray();
    }

    private static (bool Passed, string Detail) TestCutSurface()
    {
        const float cutHeightMeters = 5f;
        const float terrainHeightMeters = 8f;
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 40);

        using TerrainBuildInput input = new(field, 1, 1, 1, step: 1, cellsPerAxis: 32);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);
        try
        {
            bool originalSurfaceRemains = AllVerticesAtHeight(meshes, terrainHeightMeters);
            bool noGeneratedCutGeometry = !HasUpwardSurfaceAtHeight(meshes, cutHeightMeters);
            return (
                originalSurfaceRemains && noGeneratedCutGeometry,
                $"terrainY={terrainHeightMeters:0.0}m cutY={cutHeightMeters:0.0}m " +
                $"originalSurface={originalSurfaceRemains} generatedCutMesh={HasUpwardSurfaceAtHeight(meshes, cutHeightMeters)} " +
                $"vertices={CountVertices(meshes)}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCutSurfaceGeometry()
    {
        const int cutLayer = 25;
        SyntheticDensityField field = new(
            256, 256, 256,
            surfaceHeight: 40,
            sectionTunnel: true);
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildCutSurfaceData(
            field, cutLayer, step: 2);

        try
        {
            bool solidCovered = IsCutSurfaceCovered(meshes, 8.05f, 8.05f);
            bool tunnelOpen = !IsCutSurfaceCovered(meshes, 9.45f, 9.45f);
            bool upward = AllNormalsPointUp(meshes);
            int triangles = CountTriangles(meshes);

            return (
                solidCovered && tunnelOpen && upward && triangles > 0,
                $"packets={meshes.Length} triangles={triangles} " +
                $"solidCovered={solidCovered} tunnelOpen={tunnelOpen} upward={upward}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCutSurfaceInterpolation()
    {
        LinearCutField field = new(128, 64, 128);
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildCutSurfaceData(
            field, layer: 16, step: 2);

        try
        {
            const float expectedX = 5.025f;
            bool interpolated = false;
            foreach (SurfacePacket mesh in meshes)
            foreach (Vector3 vertex in mesh.Vertices)
            {
                if (MathF.Abs(vertex.X - expectedX) <= 0.001f)
                {
                    interpolated = true;
                    break;
                }
            }

            return (
                interpolated && CountTriangles(meshes) > 0,
                $"expectedContourX={expectedX:0.000} interpolated={interpolated} " +
                $"packets={meshes.Length} triangles={CountTriangles(meshes)}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static bool IsCutSurfaceCovered(
        VoxelMeshData[] meshes,
        float x,
        float z)
    {
        foreach (VoxelMeshData mesh in meshes)
        {
            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<ushort> indices = mesh.Indices;
            for (int i = 0; i < indices.Length; i += 3)
            {
                int ia = indices[i] - mesh.IndexBase;
                int ib = indices[i + 1] - mesh.IndexBase;
                int ic = indices[i + 2] - mesh.IndexBase;
                if ((uint)ia >= (uint)vertices.Length ||
                    (uint)ib >= (uint)vertices.Length ||
                    (uint)ic >= (uint)vertices.Length)
                    continue;

                if (PointInTriangleXZ(x, z,
                    vertices[ia], vertices[ib], vertices[ic]))
                    return true;
            }
        }

        return false;
    }

    private static bool PointInTriangleXZ(
        float x,
        float z,
        Vector3 a,
        Vector3 b,
        Vector3 c)
    {
        static float Cross(float ax, float az, float bx, float bz, float px, float pz) =>
            (bx - ax) * (pz - az) - (bz - az) * (px - ax);

        float area = Cross(a.X, a.Z, b.X, b.Z, c.X, c.Z);
        const float epsilon = 0.00001f;
        if (MathF.Abs(area) <= epsilon)
            return false;

        float ab = Cross(a.X, a.Z, b.X, b.Z, x, z);
        float bc = Cross(b.X, b.Z, c.X, c.Z, x, z);
        float ca = Cross(c.X, c.Z, a.X, a.Z, x, z);
        bool negative = ab < -epsilon || bc < -epsilon || ca < -epsilon;
        bool positive = ab > epsilon || bc > epsilon || ca > epsilon;
        return !(negative && positive);
    }

    private static (bool Passed, string Detail) TestEnclosedSolid()
    {
        SyntheticDensityField field = new(256, 256, 256, solidAll: true);
        using TerrainBuildInput input = new(field, 1, 1, 1);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            bool noSurface = !input.HasPotentialSurface && meshes.Length == 0;
            return (noSurface, $"potential={input.HasPotentialSurface} packets={meshes.Length}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestTunnelSurface()
    {
        DelegateDensityField field = new(
            256, 256, 256,
            static (x, y, z) =>
                x >= 45 && x < 49 &&
                y >= 45 && y < 47 &&
                z >= 45 && z < 49
                    ? -1f : 1f);
        using TerrainBuildInput input = new(field, 0, 0, 0);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            bool hasInteriorSurface = CountVertices(meshes) > 0 &&
                HasVertexNear(meshes, new Vector3(9.0f, 9.0f, 9.0f), 0.8f);
            return (
                input.HasPotentialSurface && hasInteriorSurface,
                $"potential={input.HasPotentialSurface} vertices={CountVertices(meshes)} tunnelWall={hasInteriorSurface}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestEmptyField()
    {
        SyntheticDensityField field = new(256, 256, 256, empty: true);
        using TerrainBuildInput input = new(field, 1, 1, 1);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            bool empty = !input.HasPotentialSurface && meshes.Length == 0;
            return (empty, $"potential={input.HasPotentialSurface} packets={meshes.Length}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCaptureCancellation()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using TerrainBuildInput input = new(field, 1, 1, 1);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        try
        {
            input.CaptureAll(cancellation.Token);
            return (false, "capture ignored a pre-cancelled token");
        }
        catch (OperationCanceledException)
        {
            return (true, "capture stopped before sampling");
        }
    }


    private static (bool Passed, string Detail) TestMesherCancellation()
    {
        SyntheticDensityField field = new(96, 96, 96, surfaceHeight: 16);
        using TerrainBuildInput input = new(
            field, 0, 0, 0, cellsPerAxis: 32);
        input.CaptureAll();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        try
        {
            SurfacePacket[] packets = TerrainSurfaceMesher.BuildSurfaceData(
                input, cancellation.Token);
            ReturnSurfacePackets(packets);
            return (false, "active Surface Nets ignored a pre-cancelled token");
        }
        catch (OperationCanceledException)
        {
            return (true, "active Surface Nets stopped before emitting geometry");
        }
    }

    private static (bool Passed, string Detail) TestNormalQuality()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using TerrainBuildInput input = new(field, 1, 1, 1);
        input.CaptureAll();
        SurfacePacket[] meshes = TerrainSurfaceMesher.BuildSurfaceData(input);

        try
        {
            int count = 0;
            foreach (SurfacePacket mesh in meshes)
            foreach (Vector3 normal in mesh.Normals)
            {
                count++;
                if (!float.IsFinite(normal.X) ||
                    !float.IsFinite(normal.Y) ||
                    !float.IsFinite(normal.Z) ||
                    MathF.Abs(normal.LengthSquared() - 1f) > 0.001f)
                {
                    return (false, $"invalid normal={normal}");
                }
            }

            return (count > 0, $"normals={count} all-finite-unit={count > 0}");
        }
        finally
        {
            ReturnSurfacePackets(meshes);
        }
    }

    private static bool HasUpwardSurfaceAtHeight(VoxelMeshData[] meshes, float height)
    {
        foreach (VoxelMeshData mesh in meshes)
        {
            ReadOnlySpan<Vector3> positions = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            for (int i = 0; i < positions.Length; i++)
            {
                if (MathF.Abs(positions[i].Y - height) <= 0.001f &&
                    normals[i].Y > 0.9f)
                    return true;
            }
        }

        return false;
    }

    private static bool HasHorizontalTriangleCoveringXZ(
        VoxelMeshData[] meshes,
        float height,
        float x,
        float z)
    {
        foreach (VoxelMeshData mesh in meshes)
        {
            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<ushort> indices = mesh.Indices;
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int ia = indices[i] - mesh.IndexBase;
                int ib = indices[i + 1] - mesh.IndexBase;
                int ic = indices[i + 2] - mesh.IndexBase;
                if ((uint)ia >= (uint)vertices.Length ||
                    (uint)ib >= (uint)vertices.Length ||
                    (uint)ic >= (uint)vertices.Length)
                    continue;

                Vector3 a = vertices[ia];
                Vector3 b = vertices[ib];
                Vector3 c = vertices[ic];
                if (MathF.Abs(a.Y - height) > 0.001f ||
                    MathF.Abs(b.Y - height) > 0.001f ||
                    MathF.Abs(c.Y - height) > 0.001f)
                    continue;

                float ab = (x - b.X) * (a.Z - b.Z) -
                    (a.X - b.X) * (z - b.Z);
                float bc = (x - c.X) * (b.Z - c.Z) -
                    (b.X - c.X) * (z - c.Z);
                float ca = (x - a.X) * (c.Z - a.Z) -
                    (c.X - a.X) * (z - a.Z);

                bool hasNegative = ab < -0.0001f ||
                    bc < -0.0001f || ca < -0.0001f;
                bool hasPositive = ab > 0.0001f ||
                    bc > 0.0001f || ca > 0.0001f;
                if (!(hasNegative && hasPositive))
                    return true;
            }
        }

        return false;
    }

    private static bool HasVertexNear(VoxelMeshData[] meshes, Vector3 point, float radius)
    {
        float radiusSquared = radius * radius;
        foreach (VoxelMeshData mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
            if (Vector3.DistanceSquared(vertex, point) <= radiusSquared)
                return true;

        return false;
    }

    private static bool AllVerticesAtHeight(VoxelMeshData[] meshes, float height)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
        foreach (Vector3 vertex in mesh.Vertices)
        {
            count++;
            if (!float.IsFinite(vertex.Y) || MathF.Abs(vertex.Y - height) > 0.001f)
                return false;
        }

        return count > 0;
    }

    private static bool AllNormalsPointUp(VoxelMeshData[] meshes)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
        foreach (Vector3 normal in mesh.Normals)
        {
            count++;
            if (normal.Y < 0.9f)
                return false;
        }

        return count > 0;
    }

    private static int CountVertices(VoxelMeshData[] meshes)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
            count += mesh.VertexCount;
        return count;
    }

    private static int CountTriangles(VoxelMeshData[] meshes)
    {
        int count = 0;
        foreach (VoxelMeshData mesh in meshes)
            count += mesh.TriangleCount;
        return count;
    }

    private static VoxelChunkBuildInput Capture(
        IVoxelFieldSource source,
        int chunkX,
        int chunkY,
        int chunkZ) =>
        Capture(source, chunkX, chunkY, chunkZ, VoxelChunkBuildInput.DefaultCellsPerAxis);

    private static VoxelChunkBuildInput Capture(
        IVoxelFieldSource source,
        int chunkX,
        int chunkY,
        int chunkZ,
        int cellsPerAxis)
    {
        VoxelChunkBuildInput input = new(
            source, chunkX, chunkY, chunkZ,
            cellsPerAxis: cellsPerAxis);
        input.CaptureAll(source);
        return input;
    }

    private static int CountVertices(SurfacePacket[] meshes)
    {
        int count = 0;
        foreach (SurfacePacket mesh in meshes)
            count += mesh.VertexCount;
        return count;
    }

    private static int CountTriangles(SurfacePacket[] meshes)
    {
        int count = 0;
        foreach (SurfacePacket mesh in meshes)
            count += mesh.TriangleCount;
        return count;
    }

    private static bool ValidateSurfacePackets(
        SurfacePacket[] meshes,
        out int invalidIndices,
        out int invalidNormals)
    {
        invalidIndices = 0;
        invalidNormals = 0;

        foreach (SurfacePacket mesh in meshes)
        {
            if (mesh.VertexCount > TerrainSurfaceMesher.MaximumVerticesPerMesh ||
                mesh.IndexCount > TerrainSurfaceMesher.MaximumIndicesPerMesh ||
                mesh.IndexCount % 3 != 0 ||
                mesh.TriangleMaterials.Length != mesh.TriangleCount ||
                mesh.TriangleFlags.Length != mesh.TriangleCount)
                return false;

            ReadOnlySpan<Vector3> vertices = mesh.Vertices;
            ReadOnlySpan<Vector3> normals = mesh.Normals;
            ReadOnlySpan<ushort> indices = mesh.Indices;
            ReadOnlySpan<ushort> materials = mesh.TriangleMaterials;

            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 normal = normals[i];
                if (!float.IsFinite(normal.X) ||
                    !float.IsFinite(normal.Y) ||
                    !float.IsFinite(normal.Z) ||
                    MathF.Abs(normal.LengthSquared() - 1f) > 0.01f)
                    invalidNormals++;
            }

            for (int i = 0; i < indices.Length; i++)
            {
                int localIndex = indices[i] - mesh.IndexBase;
                if ((uint)localIndex >= (uint)vertices.Length)
                    invalidIndices++;
            }
        }

        return invalidIndices == 0 && invalidNormals == 0;
    }

    private static void ReturnSurfacePackets(SurfacePacket[] meshes)
    {
        foreach (SurfacePacket mesh in meshes)
            mesh.ReturnCpuArrays();
    }

    private static void ReturnMeshData(VoxelMeshData[] meshes)
    {
        foreach (VoxelMeshData mesh in meshes)
            mesh.ReturnCpuArrays();
    }

    private sealed class DelegateDensityField : IVoxelFieldSource
    {
        private readonly Func<int, int, int, float> _density;
        private readonly ushort _materialId;

        public int Width { get; }
        public int Height { get; }
        public int Depth { get; }

        public DelegateDensityField(
            int width,
            int height,
            int depth,
            Func<int, int, int, float> density,
            ushort materialId = 1)
        {
            Width = width;
            Height = height;
            Depth = depth;
            _density = density;
            _materialId = materialId;
        }

        public float GetDensity(int x, int y, int z)
        {
            if ((uint)x >= (uint)Width ||
                (uint)y >= (uint)Height ||
                (uint)z >= (uint)Depth)
                return -1f;

            return _density(x, y, z);
        }

        public ushort GetMaterialId(int x, int y, int z) =>
            GetDensity(x, y, z) > 0f ? _materialId : (ushort)0;
    }

    private sealed class LinearCutField : IVoxelFieldSource
    {
        public int Width { get; }
        public int Height { get; }
        public int Depth { get; }

        public LinearCutField(int width, int height, int depth)
        {
            Width = width;
            Height = height;
            Depth = depth;
        }

        public float GetDensity(int x, int y, int z)
        {
            if ((uint)x >= (uint)Width ||
                (uint)y >= (uint)Height ||
                (uint)z >= (uint)Depth)
                return -1f;

            return 25.125f - (x + 0.5f);
        }

        public ushort GetMaterialId(int x, int y, int z) =>
            GetDensity(x, y, z) > 0f ? (ushort)1 : (ushort)0;
    }

    private sealed class SyntheticDensityField : IVoxelFieldSource
    {
        private readonly int _surfaceHeight;
        private readonly bool _empty;
        private readonly bool _solidAll;
        private readonly bool _tunnel;
        private readonly bool _sectionTunnel;

        public int Width { get; }
        public int Height { get; }
        public int Depth { get; }

        public SyntheticDensityField(
            int width,
            int height,
            int depth,
            int surfaceHeight = 20,
            bool empty = false,
            bool solidAll = false,
            bool tunnel = false,
            bool sectionTunnel = false)
        {
            Width = width;
            Height = height;
            Depth = depth;
            _surfaceHeight = surfaceHeight;
            _empty = empty;
            _solidAll = solidAll;
            _tunnel = tunnel;
            _sectionTunnel = sectionTunnel;
        }

        public float GetDensity(int x, int y, int z)
        {
            if ((uint)x >= Width || (uint)y >= Height || (uint)z >= Depth || _empty)
                return -1f;

            if (_tunnel &&
                x >= 90 && x < 98 &&
                y >= 90 && y < 94 &&
                z >= 90 && z < 98)
                return -1f;

            if (_solidAll)
                return 1f;

            if (_sectionTunnel &&
                x >= 45 && x < 49 &&
                y >= 21 && y < 29 &&
                z >= 45 && z < 49)
                return -1f;

            return _surfaceHeight - (y + 0.5f);
        }

        public ushort GetMaterialId(int x, int y, int z) =>
            GetDensity(x, y, z) > 0f ? (ushort)1 : (ushort)0;
    }
}
