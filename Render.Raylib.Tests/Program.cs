using System;
using System.Numerics;
using System.Threading;
using Core.Map;
using RimClone.Render.Raylib;

internal static class Program
{
    private static int Main()
    {
        int failures = 0;
        Console.WriteLine("=== RimClone signed-density Surface Nets tests ===");
        Console.WriteLine($"Runtime: {Environment.Version} | CPU: {Environment.ProcessorCount}");

        Run("Chunk input captures a flat 67^3 density window", TestDensityCapture, ref failures);
        Run("Adjacent chunks sample the same shared halo plane", TestSharedHalo, ref failures);
        Run("Flat procedural density produces a continuous horizontal surface", TestFlatSurface, ref failures);
        Run("Voxel cut creates a horizontal cap at the requested world height", TestCutSurface, ref failures);
        Run("Cut through a tunnel keeps the underground opening hollow", TestCutThroughTunnel, ref failures);
        Run("Enclosed solid chunk exits without creating a surface", TestEnclosedSolid, ref failures);
        Run("Three-dimensional tunnel walls are meshed inside solid terrain", TestTunnelSurface, ref failures);
        Run("Empty chunks exit before Surface Nets", TestEmptyField, ref failures);
        Run("Density capture observes cancellation", TestCaptureCancellation, ref failures);
        Run("Surface normals are finite and normalized", TestNormalQuality, ref failures);
        Run("High-complexity surfaces stay inside mesh packet limits", TestMeshPacketLimits, ref failures);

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

    private static (bool Passed, string Detail) TestDensityCapture()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1);

        bool correct =
            input.CellsPerAxis == 64 &&
            input.SampleSide == 67 &&
            input.SamplePlane == 4489 &&
            input.TotalSamples == 300763 &&
            input.Densities.Length >= input.TotalSamples &&
            input.HasPotentialSurface &&
            input.IsCaptured;

        return (
            correct,
            $"cells={input.CellsPerAxis}^3 samples={input.SampleSide}^3 total={input.TotalSamples} potential={input.HasPotentialSurface}");
    }

    private static (bool Passed, string Detail) TestSharedHalo()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using VoxelChunkBuildInput left = Capture(field, 1, 1, 1);
        using VoxelChunkBuildInput right = Capture(field, 2, 1, 1);

        int mismatches = 0;
        for (int z = -1; z <= 65; z++)
        for (int y = -1; y <= 65; y++)
        {
            if (MathF.Abs(
                left.GetDensity(64, y, z) -
                right.GetDensity(0, y, z)) > 1e-6f)
            {
                mismatches++;
            }
        }

        return (mismatches == 0, $"shared density samples mismatches={mismatches}");
    }

    private static (bool Passed, string Detail) TestFlatSurface()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1);
        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(input, new TerrainPalette());

        try
        {
            int vertices = CountVertices(meshes);
            int triangles = CountTriangles(meshes);
            bool flat = AllVerticesAtHeight(meshes, 8f);
            bool upward = AllNormalsPointUp(meshes);

            return (
                vertices > 0 && triangles > 0 && flat && upward,
                $"meshes={meshes.Length} vertices={vertices} triangles={triangles} y=8m flat={flat} upward={upward}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCutSurface()
    {
        const int cutLayer = 50;
        const float cutHeightMeters = cutLayer * SparseVoxelField.VoxelSizeMeters;
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);

        using VoxelChunkBuildInput input = new(
            field, 1, 0, 1, cutLayer, cellsPerAxis: 64);
        input.CaptureAll(field);

        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(input, new TerrainPalette());
        try
        {
            bool hasCap = HasUpwardSurfaceAtHeight(meshes, cutHeightMeters);
            return (
                hasCap,
                $"cut={cutHeightMeters:0.0}m horizontalCap={hasCap} vertices={CountVertices(meshes)}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCutThroughTunnel()
    {
        const int cutLayer = 92;
        const float cutHeightMeters = cutLayer * SparseVoxelField.VoxelSizeMeters;
        SyntheticDensityField field = new(
            256, 256, 256, solidAll: true, tunnel: true);

        using VoxelChunkBuildInput input = new(
            field, 1, 1, 1, cutLayer, cellsPerAxis: 64);
        input.CaptureAll(field);

        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(
            input, new TerrainPalette());

        try
        {
            bool hasRockCap = HasUpwardSurfaceAtHeight(
                meshes, cutHeightMeters);
            bool tunnelRemainsOpen = !HasVertexNear(
                meshes, new Vector3(9.4f, cutHeightMeters, 10.0f), 0.2f);
            bool hasTunnelWall = HasVertexNear(
                meshes, new Vector3(9.0f, cutHeightMeters, 10.0f), 0.8f);

            return (
                hasRockCap && tunnelRemainsOpen && hasTunnelWall,
                $"cut={cutHeightMeters:0.0}m cap={hasRockCap} hollow={tunnelRemainsOpen} " +
                $"wall={hasTunnelWall} vertices={CountVertices(meshes)}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestEnclosedSolid()
    {
        SyntheticDensityField field = new(256, 256, 256, solidAll: true);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1);
        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(input, new TerrainPalette());

        try
        {
            bool noSurface = !input.HasPotentialSurface && meshes.Length == 0;
            return (noSurface, $"potential={input.HasPotentialSurface} meshes={meshes.Length}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestTunnelSurface()
    {
        SyntheticDensityField field = new(256, 256, 256, solidAll: true, tunnel: true);
        using VoxelChunkBuildInput firstInput = Capture(field, 1, 1, 1);
        using VoxelChunkBuildInput secondInput = Capture(field, 1, 1, 2);

        VoxelMeshData[] firstMeshes = VoxelChunkMesher.BuildSurfaceData(
            firstInput, new TerrainPalette());
        VoxelMeshData[] secondMeshes = VoxelChunkMesher.BuildSurfaceData(
            secondInput, new TerrainPalette());

        try
        {
            bool firstWall = HasVertexNear(
                firstMeshes, new Vector3(9.0f, 9.0f, 10.0f), 0.8f);
            bool secondWall = HasVertexNear(
                secondMeshes, new Vector3(9.0f, 9.0f, 15.0f), 0.8f);

            int seamMismatches = 0;
            for (int y = -1; y <= 65; y++)
            for (int x = -1; x <= 65; x++)
            {
                if (MathF.Abs(
                    firstInput.GetDensity(x, y, 64) -
                    secondInput.GetDensity(x, y, 0)) > 1e-6f)
                {
                    seamMismatches++;
                }
            }

            bool continuous = firstInput.HasPotentialSurface &&
                secondInput.HasPotentialSurface &&
                firstWall && secondWall &&
                seamMismatches == 0;

            return (
                continuous,
                $"firstVertices={CountVertices(firstMeshes)} secondVertices={CountVertices(secondMeshes)} " +
                $"firstWall={firstWall} secondWall={secondWall} seamMismatches={seamMismatches}");
        }
        finally
        {
            ReturnMeshData(firstMeshes);
            ReturnMeshData(secondMeshes);
        }
    }

    private static (bool Passed, string Detail) TestEmptyField()
    {
        SyntheticDensityField field = new(256, 256, 256, empty: true);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1);
        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(input, new TerrainPalette());

        try
        {
            bool empty = !input.HasPotentialSurface && meshes.Length == 0;
            return (empty, $"potential={input.HasPotentialSurface} meshes={meshes.Length}");
        }
        finally
        {
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestCaptureCancellation()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using VoxelChunkBuildInput input = new(field, 1, 1, 1);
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

    private static (bool Passed, string Detail) TestNormalQuality()
    {
        SyntheticDensityField field = new(256, 256, 256, surfaceHeight: 80);
        using VoxelChunkBuildInput input = Capture(field, 1, 1, 1);
        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(input, new TerrainPalette());

        try
        {
            int count = 0;
            foreach (VoxelMeshData mesh in meshes)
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
            ReturnMeshData(meshes);
        }
    }

    private static (bool Passed, string Detail) TestMeshPacketLimits()
    {
        SyntheticDensityField field = new(
            256, 256, 256, checkerboard: true);
        using VoxelChunkBuildInput input = new(
            field, 1, 1, 1, cellsPerAxis: 64);
        input.CaptureAll(field);

        VoxelMeshData[] meshes = VoxelChunkMesher.BuildSurfaceData(
            input, new TerrainPalette());

        try
        {
            int maximumVertices = 0;
            int maximumIndices = 0;
            int invalidIndices = 0;
            bool withinLimits = meshes.Length > 1;

            foreach (VoxelMeshData mesh in meshes)
            {
                maximumVertices = Math.Max(maximumVertices, mesh.VertexCount);
                maximumIndices = Math.Max(maximumIndices, mesh.IndexCount);

                if (mesh.VertexCount > VoxelChunkMesher.MaximumVerticesPerMesh ||
                    mesh.IndexCount > VoxelChunkMesher.MaximumIndicesPerMesh ||
                    mesh.IndexCount % 3 != 0)
                {
                    withinLimits = false;
                }

                foreach (ushort index in mesh.Indices)
                {
                    int localIndex = index - mesh.IndexBase;
                    if ((uint)localIndex >= (uint)mesh.VertexCount)
                        invalidIndices++;
                }
            }

            bool correct = withinLimits && invalidIndices == 0;
            return (
                correct,
                $"packets={meshes.Length} maxVertices={maximumVertices}/{VoxelChunkMesher.MaximumVerticesPerMesh} " +
                $"maxIndices={maximumIndices}/{VoxelChunkMesher.MaximumIndicesPerMesh} invalidIndices={invalidIndices}");
        }
        finally
        {
            ReturnMeshData(meshes);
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
        int chunkZ,
        int cutLayer = int.MinValue)
    {
        VoxelChunkBuildInput input = new(source, chunkX, chunkY, chunkZ, cutLayer);
        input.CaptureAll(source);
        return input;
    }

    private static void ReturnMeshData(VoxelMeshData[] meshes)
    {
        foreach (VoxelMeshData mesh in meshes)
            mesh.ReturnCpuArrays();
    }

    private sealed class SyntheticDensityField : IVoxelFieldSource
    {
        private readonly int _surfaceHeight;
        private readonly bool _empty;
        private readonly bool _solidAll;
        private readonly bool _tunnel;
        private readonly bool _checkerboard;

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
            bool checkerboard = false)
        {
            Width = width;
            Height = height;
            Depth = depth;
            _surfaceHeight = surfaceHeight;
            _empty = empty;
            _solidAll = solidAll;
            _tunnel = tunnel;
            _checkerboard = checkerboard;
        }

        public float GetDensity(int x, int y, int z)
        {
            if ((uint)x >= Width || (uint)y >= Height || (uint)z >= Depth || _empty)
                return -1f;

            if (_checkerboard)
                return ((x + y + z) & 1) == 0 ? 1f : -1f;

            if (_tunnel &&
                x >= 90 && x < 98 &&
                y >= 90 && y < 94 &&
                z >= 32 && z < 224)
                return -1f;

            if (_solidAll)
                return 1f;

            return _surfaceHeight - (y + 0.5f);
        }

        public ushort GetMaterialId(int x, int y, int z) =>
            GetDensity(x, y, z) > 0f ? (ushort)1 : (ushort)0;
    }
}
