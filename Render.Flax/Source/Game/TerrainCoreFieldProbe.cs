using System;
using System.Buffers;
using System.Collections.Generic;
using Core.Map;
using FlaxEngine;
using NVector3 = System.Numerics.Vector3;

/// <summary>
/// Temporary bounded Surface Nets bridge used to prove that Flax receives geometry
/// generated from the real RimClone SparseVoxelField. The production CPU mesher
/// will replace this probe after its Raylib-independent extraction.
/// </summary>
internal static class TerrainCoreFieldProbe
{
    private const int CellsX = 64;
    private const int CellsY = 40;
    private const int CellsZ = 64;
    private const int OriginX = 8;
    private const int OriginY = 0;
    private const int OriginZ = 8;
    private const float VoxelSize = SparseVoxelField.VoxelSizeMeters;

    private static readonly int[] CornerX = { 0, 1, 1, 0, 0, 1, 1, 0 };
    private static readonly int[] CornerY = { 0, 0, 1, 1, 0, 0, 1, 1 };
    private static readonly int[] CornerZ = { 0, 0, 0, 0, 1, 1, 1, 1 };
    private static readonly byte[] EdgeA = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3 };
    private static readonly byte[] EdgeB = { 1, 2, 3, 0, 5, 6, 7, 4, 4, 5, 6, 7 };

    public static SparseVoxelField CreateField()
    {
        SparseVoxelField field = new(
            width: 80,
            height: 48,
            depth: 80,
            baseDensity: static (x, y, z) =>
            {
                float height =
                    31.0f +
                    MathF.Sin(x * 0.105f) * 2.0f +
                    MathF.Cos(z * 0.087f) * 1.5f +
                    MathF.Sin((x + z) * 0.045f) * 0.8f;

                return (height - (y + 0.5f)) * VoxelSize;
            },
            baseMaterial: static (_, _, _) => (ushort)1);

        // Open-ended 0.8 m radius tunnel crossing the render page.
        field.CarveCapsule(
            new NVector3(4.0f, 2.0f, 0.35f),
            new NVector3(4.0f, 2.0f, 7.65f),
            0.8f);

        return field;
    }

    public static void BuildPage(
        SparseVoxelField field,
        out Float3[] vertices,
        out ushort[] indices,
        out Float3[] normals,
        out Color32[] colors)
    {
        ArgumentNullException.ThrowIfNull(field);

        int sampleX = CellsX + 3;
        int sampleY = CellsY + 3;
        int sampleZ = CellsZ + 3;
        int samplePlane = sampleX * sampleY;
        int sampleCount = samplePlane * sampleZ;
        int cellCount = CellsX * CellsY * CellsZ;

        float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
        int[] cellVertices = ArrayPool<int>.Shared.Rent(cellCount);

        try
        {
            Array.Fill(cellVertices, -1, 0, cellCount);

            // One-sample halo on all sides; only this bounded page is captured.
            for (int z = -1; z <= CellsZ + 1; z++)
            for (int y = -1; y <= CellsY + 1; y++)
            for (int x = -1; x <= CellsX + 1; x++)
            {
                int worldX = OriginX + x;
                int worldY = OriginY + y;
                int worldZ = OriginZ + z;
                samples[SampleIndex(x, y, z, sampleX, samplePlane)] =
                    field.GetDensity(worldX, worldY, worldZ);
            }

            List<NVector3> positions = new(8192);
            List<NVector3> vertexNormals = new(8192);
            List<int> triangleIndices = new(32768);

            Span<float> cornerDensity = stackalloc float[8];
            Span<NVector3> intersections = stackalloc NVector3[12];

            // One Surface Nets vertex for each mixed cell.
            for (int z = 0; z < CellsZ; z++)
            for (int y = 0; y < CellsY; y++)
            for (int x = 0; x < CellsX; x++)
            {
                float minimum = float.PositiveInfinity;
                float maximum = float.NegativeInfinity;

                for (int corner = 0; corner < 8; corner++)
                {
                    float density = samples[SampleIndex(
                        x + CornerX[corner],
                        y + CornerY[corner],
                        z + CornerZ[corner],
                        sampleX,
                        samplePlane)];

                    cornerDensity[corner] = density;
                    minimum = MathF.Min(minimum, density);
                    maximum = MathF.Max(maximum, density);
                }

                if (minimum > 0f || maximum <= 0f)
                    continue;

                int intersectionCount = 0;
                NVector3 sum = NVector3.Zero;

                for (int edge = 0; edge < 12; edge++)
                {
                    int a = EdgeA[edge];
                    int b = EdgeB[edge];
                    float da = cornerDensity[a];
                    float db = cornerDensity[b];

                    if ((da > 0f) == (db > 0f))
                        continue;

                    float t = Math.Clamp(da / (da - db), 0f, 1f);
                    NVector3 pa = new(
                        x + CornerX[a],
                        y + CornerY[a],
                        z + CornerZ[a]);
                    NVector3 pb = new(
                        x + CornerX[b],
                        y + CornerY[b],
                        z + CornerZ[b]);

                    NVector3 point = NVector3.Lerp(pa, pb, t);
                    intersections[intersectionCount++] = point;
                    sum += point;
                }

                if (intersectionCount == 0)
                    continue;

                NVector3 local = sum / intersectionCount;
                NVector3 world = new(
                    (OriginX + local.X + 0.5f) * VoxelSize,
                    (OriginY + local.Y + 0.5f) * VoxelSize,
                    (OriginZ + local.Z + 0.5f) * VoxelSize);

                NVector3 gradient = new(
                    Sample(samples, local.X + 1f, local.Y, local.Z, sampleX, samplePlane) -
                    Sample(samples, local.X - 1f, local.Y, local.Z, sampleX, samplePlane),
                    Sample(samples, local.X, local.Y + 1f, local.Z, sampleX, samplePlane) -
                    Sample(samples, local.X, local.Y - 1f, local.Z, sampleX, samplePlane),
                    Sample(samples, local.X, local.Y, local.Z + 1f, sampleX, samplePlane) -
                    Sample(samples, local.X, local.Y, local.Z - 1f, sampleX, samplePlane));

                NVector3 normal = gradient.LengthSquared() > 1e-10f
                    ? NVector3.Normalize(-gradient)
                    : NVector3.UnitY;

                int vertexIndex = positions.Count;
                if (vertexIndex >= FlaxTerrainPage.MaximumVertices)
                    throw new InvalidOperationException("Core field page exceeded the Flax vertex limit.");

                positions.Add(world);
                vertexNormals.Add(normal);
                cellVertices[CellIndex(x, y, z)] = vertexIndex;
            }

            // Connect four neighbouring cell vertices around each sign-changing
            // lattice edge. Every crossing edge is emitted exactly once.
            for (int z = 1; z < CellsZ; z++)
            for (int y = 1; y < CellsY; y++)
            for (int x = 0; x < CellsX; x++)
            {
                float a = samples[SampleIndex(x, y, z, sampleX, samplePlane)];
                float b = samples[SampleIndex(x + 1, y, z, sampleX, samplePlane)];
                if ((a > 0f) != (b > 0f))
                {
                    EmitQuad(triangleIndices, positions, vertexNormals,
                        CellVertex(cellVertices, x, y - 1, z - 1),
                        CellVertex(cellVertices, x, y, z - 1),
                        CellVertex(cellVertices, x, y, z),
                        CellVertex(cellVertices, x, y - 1, z));
                }
            }

            for (int z = 1; z < CellsZ; z++)
            for (int y = 0; y < CellsY; y++)
            for (int x = 1; x < CellsX; x++)
            {
                float a = samples[SampleIndex(x, y, z, sampleX, samplePlane)];
                float b = samples[SampleIndex(x, y + 1, z, sampleX, samplePlane)];
                if ((a > 0f) != (b > 0f))
                {
                    EmitQuad(triangleIndices, positions, vertexNormals,
                        CellVertex(cellVertices, x - 1, y, z - 1),
                        CellVertex(cellVertices, x, y, z - 1),
                        CellVertex(cellVertices, x, y, z),
                        CellVertex(cellVertices, x - 1, y, z));
                }
            }

            for (int z = 0; z < CellsZ; z++)
            for (int y = 1; y < CellsY; y++)
            for (int x = 1; x < CellsX; x++)
            {
                float a = samples[SampleIndex(x, y, z, sampleX, samplePlane)];
                float b = samples[SampleIndex(x, y, z + 1, sampleX, samplePlane)];
                if ((a > 0f) != (b > 0f))
                {
                    EmitQuad(triangleIndices, positions, vertexNormals,
                        CellVertex(cellVertices, x - 1, y - 1, z),
                        CellVertex(cellVertices, x, y - 1, z),
                        CellVertex(cellVertices, x, y, z),
                        CellVertex(cellVertices, x - 1, y, z));
                }
            }

            if (positions.Count == 0 || triangleIndices.Count == 0)
                throw new InvalidOperationException("Core field mesher produced no surface.");
            if (triangleIndices.Count > FlaxTerrainPage.MaximumIndices)
                throw new InvalidOperationException("Core field page exceeded the Flax index limit.");

            vertices = new Float3[positions.Count];
            normals = new Float3[positions.Count];
            colors = new Color32[positions.Count];
            indices = new ushort[triangleIndices.Count];

            Color32 terrainColor = new(102, 110, 120, 255);
            for (int i = 0; i < positions.Count; i++)
            {
                NVector3 p = positions[i];
                NVector3 n = vertexNormals[i];
                vertices[i] = new Float3(p.X, p.Y, p.Z);
                normals[i] = new Float3(n.X, n.Y, n.Z);
                colors[i] = terrainColor;
            }

            for (int i = 0; i < triangleIndices.Count; i++)
            {
                int index = triangleIndices[i];
                if ((uint)index >= (uint)vertices.Length || index > ushort.MaxValue)
                    throw new InvalidOperationException("Core field page contains an invalid 16-bit index.");
                indices[i] = (ushort)index;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(samples, clearArray: false);
            ArrayPool<int>.Shared.Return(cellVertices, clearArray: false);
        }
    }

    private static void EmitQuad(
        List<int> indices,
        List<NVector3> positions,
        List<NVector3> normals,
        int a,
        int b,
        int c,
        int d)
    {
        if (a < 0 || b < 0 || c < 0 || d < 0)
            return;

        if (indices.Count > FlaxTerrainPage.MaximumIndices - 6)
            throw new InvalidOperationException(
                $"Core field page exceeded the {FlaxTerrainPage.MaximumIndices} index budget.");

        NVector3 face = NVector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
        NVector3 normal = normals[a] + normals[b] + normals[c] + normals[d];

        if (NVector3.Dot(face, normal) < 0f)
        {
            (b, d) = (d, b);
        }

        indices.Add(a);
        indices.Add(b);
        indices.Add(c);
        indices.Add(a);
        indices.Add(c);
        indices.Add(d);
    }

    private static int CellVertex(int[] map, int x, int y, int z) =>
        map[CellIndex(x, y, z)];

    private static int CellIndex(int x, int y, int z) =>
        (x * CellsY + y) * CellsZ + z;

    private static int SampleIndex(int x, int y, int z, int sideX, int plane) =>
        (x + 1) + (y + 1) * sideX + (z + 1) * plane;

    private static float Sample(
        float[] samples,
        float x,
        float y,
        float z,
        int sideX,
        int plane)
    {
        int sx = Math.Clamp((int)MathF.Round(x), -1, CellsX + 1);
        int sy = Math.Clamp((int)MathF.Round(y), -1, CellsY + 1);
        int sz = Math.Clamp((int)MathF.Round(z), -1, CellsZ + 1);
        return samples[SampleIndex(sx, sy, sz, sideX, plane)];
    }
}
