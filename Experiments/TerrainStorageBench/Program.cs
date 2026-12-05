using System.Diagnostics;
using System.Numerics;
using Core.Map;

namespace RimClone.Experiments.TerrainStorage;

internal static class Program
{
    private const int WorldWidth = 3840;
    private const int WorldHeight = 500;
    private const int WorldDepth = 3840;
    private const int RegionSpanSamples = 1920;
    private const int QueryCount = 250_000;

    private readonly record struct Probe(int X, int Y, int Z);
    private readonly record struct Edit(Vector3 CenterMeters, float RadiusMeters, bool Add, ushort MaterialId);

    private static readonly Edit[] Edits =
    [
        new(new Vector3(191.6f, 5.2f, 191.8f), 2.8f, false, 0),
        new(new Vector3(193.1f, 18.0f, 191.8f), 2.0f, true, 2),
        new(new Vector3(245.0f, 4.5f, 320.0f), 3.1f, false, 0),
        new(new Vector3(315.0f, 17.0f, 280.0f), 2.4f, true, 3)
    ];

    private static int Main()
    {
        try
        {
            ValidateAddressing(16);
            ValidateAddressing(32);
            ValidateAddressing(64);
            ValidateDensePromotion(16);
            ValidateDensePromotion(32);
            ValidateDensePromotion(64);
            ValidateCsgParity(16);
            ValidateCsgParity(32);
            ValidateCsgParity(64);
            RunBenchmarks();
            PrintRenderRegionComparison();
            Console.WriteLine("RESULT: PASS | region-brick storage prototype checks completed");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Console.WriteLine("RESULT: FAIL");
            return 1;
        }
    }

    private static RegionBrickStore CreateStore(int brickSize) => new(
        WorldWidth,
        WorldHeight,
        WorldDepth,
        brickSize,
        RegionSpanSamples,
        BaseDensity,
        BaseMaterial);

    private static SparseVoxelField CreateBaseline() => new(
        WorldWidth,
        WorldHeight,
        WorldDepth,
        BaseDensity,
        BaseMaterial);

    private static float BaseDensity(int x, int y, int z) => 120f - (y + 0.5f);
    private static ushort BaseMaterial(int x, int y, int z) => 1;

    private static void ValidateAddressing(int brickSize)
    {
        RegionBrickStore store = CreateStore(brickSize);
        int[,] points =
        {
            { 0, 0, 0 },
            { brickSize - 1, brickSize - 1, brickSize - 1 },
            { brickSize, brickSize, brickSize },
            { brickSize + 1, brickSize + 2, brickSize + 3 },
            { 1919, 120, 1919 },
            { 1920, 121, 1920 },
            { 1921, 122, 1921 },
            { 1920, 123, 1919 },
            { 1919, 124, 1920 },
            { 3839, 499, 3839 }
        };

        for (int i = 0; i < points.GetLength(0); i++)
        {
            int x = points[i, 0];
            int y = points[i, 1];
            int z = points[i, 2];
            float density = 4f + i * 0.25f;
            ushort material = (ushort)(100 + i);
            store.SetDensityOverride(x, y, z, density);
            store.SetMaterialOverride(x, y, z, material);
            Require(MathF.Abs(store.GetDensity(x, y, z) - Quantize(density)) < 0.0001f,
                $"B={brickSize}: density mismatch at ({x},{y},{z}).");
            Require(store.GetMaterialId(x, y, z) == material,
                $"B={brickSize}: material mismatch at ({x},{y},{z}).");
        }

        Require(store.BrickCount >= 5, $"B={brickSize}: expected region/brick boundary allocations.");
        Require(store.AllocatedRegionDirectoryCount >= 4,
            $"B={brickSize}: edits crossing region boundaries did not allocate four region directories.");
        Console.WriteLine(
            $"PASS address B={brickSize} bricks={store.BrickCount} regions={store.AllocatedRegionDirectoryCount} " +
            $"directoryPages={store.AllocatedDirectoryPageCount} estimateKiB={store.EstimatedStorageBytes / 1024d:0.0}");
    }

    private static void ValidateDensePromotion(int brickSize)
    {
        RegionBrickStore store = new(
            brickSize * 2,
            brickSize * 2,
            brickSize * 2,
            brickSize,
            brickSize * 2,
            static (_, _, _) => 0f,
            static (_, _, _) => (ushort)0);

        int targetCount = brickSize * brickSize * brickSize;
        int writeCount = brickSize == 64 ? 95_000 : targetCount * 3 / 5;
        for (int index = 0; index < writeCount; index++)
        {
            int x = index % brickSize;
            int y = index / brickSize % brickSize;
            int z = index / (brickSize * brickSize);
            store.SetDensityOverride(x, y, z, 1f + (index & 7) * 0.1f);
        }

        Require(store.DenseDensityBrickCount == 1,
            $"B={brickSize}: density channel did not promote to dense storage.");
        Require(MathF.Abs(store.GetDensity(0, 0, 0) - 1f) < 0.0001f,
            $"B={brickSize}: dense promotion lost the first density value.");
        Require(store.GetDensity((writeCount - 1) % brickSize,
                    (writeCount - 1) / brickSize % brickSize,
                    (writeCount - 1) / (brickSize * brickSize)) > 0f,
            $"B={brickSize}: dense promotion lost the last density value.");
        Console.WriteLine(
            $"PASS dense-promotion B={brickSize} writes={writeCount} denseBricks={store.DenseDensityBrickCount}");
    }

    private static void ValidateCsgParity(int brickSize)
    {
        SparseVoxelField baseline = CreateBaseline();
        RegionBrickStore candidate = CreateStore(brickSize);
        ApplyEdits(baseline);
        ApplyEdits(candidate);

        Probe[] probes = CreateProbes(40_000, seed: 8000 + brickSize);
        foreach (Probe probe in probes)
        {
            float expectedDensity = baseline.GetDensity(probe.X, probe.Y, probe.Z);
            float actualDensity = candidate.GetDensity(probe.X, probe.Y, probe.Z);
            Require(MathF.Abs(expectedDensity - actualDensity) < 0.0001f,
                $"B={brickSize}: CSG density mismatch at {probe}: {expectedDensity} != {actualDensity}.");

            ushort expectedMaterial = baseline.GetMaterialId(probe.X, probe.Y, probe.Z);
            ushort actualMaterial = candidate.GetMaterialId(probe.X, probe.Y, probe.Z);
            Require(expectedMaterial == actualMaterial,
                $"B={brickSize}: CSG material mismatch at {probe}: {expectedMaterial} != {actualMaterial}.");
        }

        Console.WriteLine(
            $"PASS CSG parity B={brickSize} probes={probes.Length} bricks={candidate.BrickCount} " +
            $"denseDensity={candidate.DenseDensityBrickCount} denseMaterials={candidate.DenseMaterialBrickCount}");
    }

    private static void RunBenchmarks()
    {
        Probe[] probes = CreateProbes(QueryCount, seed: 20261205);
        SparseVoxelField baseline = CreateBaseline();
        Stopwatch baselineEditTimer = Stopwatch.StartNew();
        ApplyEdits(baseline);
        baselineEditTimer.Stop();
        double baselineReadMs = MeasureReads(baseline.GetDensity, probes, out double baselineChecksum);

        Console.WriteLine(
            $"BENCH current-16x16x16 editMs={baselineEditTimer.Elapsed.TotalMilliseconds:0.00} " +
            $"readMs={baselineReadMs:0.00} nsPerQuery={baselineReadMs * 1_000_000d / probes.Length:0.0} " +
            $"estimatedPayloadMiB={baseline.EstimatedStorageBytes / (1024d * 1024d):0.000} " +
            $"bricks={baseline.ChunkCount} checksum={baselineChecksum:0.00}");

        foreach (int brickSize in new[] { 16, 32, 64 })
        {
            RegionBrickStore store = CreateStore(brickSize);
            Stopwatch editTimer = Stopwatch.StartNew();
            ApplyEdits(store);
            editTimer.Stop();
            double readMs = MeasureReads(store.GetDensity, probes, out double checksum);
            Require(Math.Abs(checksum - baselineChecksum) < 0.01,
                $"B={brickSize}: benchmark query checksum differs from baseline.");

            Console.WriteLine(
                $"BENCH region-pool-{brickSize}x{brickSize}x{brickSize} " +
                $"editMs={editTimer.Elapsed.TotalMilliseconds:0.00} " +
                $"readMs={readMs:0.00} nsPerQuery={readMs * 1_000_000d / probes.Length:0.0} " +
                $"estimatedBackingMiB={store.EstimatedStorageBytes / (1024d * 1024d):0.000} " +
                $"bricks={store.BrickCount} regions={store.AllocatedRegionDirectoryCount} " +
                $"directoryPages={store.AllocatedDirectoryPageCount} " +
                $"denseDensity={store.DenseDensityBrickCount} denseMaterials={store.DenseMaterialBrickCount} " +
                $"checksum={checksum:0.00}");
        }
    }

    private static void ApplyEdits(SparseVoxelField field)
    {
        foreach (Edit edit in Edits)
        {
            if (edit.Add)
                field.AddSphere(edit.CenterMeters, edit.RadiusMeters, edit.MaterialId);
            else
                field.CarveSphere(edit.CenterMeters, edit.RadiusMeters);
        }
    }

    private static void ApplyEdits(RegionBrickStore store)
    {
        foreach (Edit edit in Edits)
        {
            if (edit.Add)
                store.AddSphere(edit.CenterMeters, edit.RadiusMeters, edit.MaterialId);
            else
                store.CarveSphere(edit.CenterMeters, edit.RadiusMeters);
        }
    }

    private static Probe[] CreateProbes(int count, int seed)
    {
        Random random = new(seed);
        Probe[] probes = new Probe[count];
        for (int i = 0; i < probes.Length; i++)
        {
            Edit edit = Edits[random.Next(Edits.Length)];
            int centerX = (int)MathF.Round(edit.CenterMeters.X / SparseVoxelField.VoxelSizeMeters);
            int centerY = (int)MathF.Round(edit.CenterMeters.Y / SparseVoxelField.VoxelSizeMeters);
            int centerZ = (int)MathF.Round(edit.CenterMeters.Z / SparseVoxelField.VoxelSizeMeters);
            int x = Math.Clamp(centerX + random.Next(-64, 65), 0, WorldWidth - 1);
            int y = Math.Clamp(centerY + random.Next(-64, 65), 0, WorldHeight - 1);
            int z = Math.Clamp(centerZ + random.Next(-64, 65), 0, WorldDepth - 1);
            probes[i] = new Probe(x, y, z);
        }
        return probes;
    }

    private static double MeasureReads(
        Func<int, int, int, float> sample,
        Probe[] probes,
        out double checksum)
    {
        double sum = 0;
        Stopwatch timer = Stopwatch.StartNew();
        for (int i = 0; i < probes.Length; i++)
        {
            Probe probe = probes[i];
            sum += sample(probe.X, probe.Y, probe.Z);
        }
        timer.Stop();
        checksum = sum;
        return timer.Elapsed.TotalMilliseconds;
    }

    private static void PrintRenderRegionComparison()
    {
        const int worldSamplesXZ = 23_040;
        const int worldSamplesY = 500;
        const int renderChunkCells = 128;
        const int regionMeters = 192;
        int chunks04 = CountChunks(worldSamplesXZ, worldSamplesY, renderChunkCells * 4);
        int chunks02 = CountChunks(worldSamplesXZ, worldSamplesY, renderChunkCells * 2);
        int chunks01 = CountChunks(worldSamplesXZ, worldSamplesY, renderChunkCells);
        int regions = 12 * 12;
        int baseVertices = (regionMeters + 1) * (regionMeters + 1);
        int baseIndices = regionMeters * regionMeters * 6;

        Require(baseVertices <= 60_000 && baseIndices <= 270_000,
            "A 1 m base-surface region mesh exceeds current Raylib packet limits.");
        Console.WriteLine(
            $"LAYOUT legacyChunks step0.4m={chunks04} step0.2m={chunks02} step0.1m={chunks01}; " +
            $"baseSurfaceRegions={regions} verticesPerRegion={baseVertices} " +
            $"indicesPerRegion={baseIndices} withinCurrentMeshLimits=true");
    }

    private static int CountChunks(int worldSamplesXZ, int worldSamplesY, int chunkSpanSamples)
    {
        int countX = DivideRoundUp(worldSamplesXZ, chunkSpanSamples);
        int countZ = countX;
        int countY = DivideRoundUp(worldSamplesY, chunkSpanSamples);
        return checked(countX * countY * countZ);
    }

    private static float Quantize(float density) =>
        MathF.Round(Math.Clamp(density * SparseVoxelField.DensityScale,
            short.MinValue, short.MaxValue)) / SparseVoxelField.DensityScale;

    private static int DivideRoundUp(int value, int divisor) =>
        (value + divisor - 1) / divisor;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
