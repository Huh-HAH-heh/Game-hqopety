using System;
using System.Collections.Generic;
using FlaxEngine;

/// <summary>
/// First Flax runtime smoke test. This deliberately uses a small synthetic
/// tunnel mesh; it is not yet connected to SparseVoxelField.
/// Its only purpose is to verify virtual Model creation and normal Flax drawing.
/// </summary>
public sealed class TerrainRuntimeBootstrap : Script
{
    private FlaxTerrainPage _page;

    public override void OnStart()
    {
        _page = new FlaxTerrainPage();
        _page.Initialize(Actor, "Flax Terrain Smoke Test");

        BuildSmokeTestGeometry(
            out Float3[] vertices,
            out ushort[] indices,
            out Float3[] normals,
            out Color32[] colors);

        bool updated = _page.TryUpdate(geometryHash: 1, vertices, indices, normals, colors);
        bool skippedUnchanged = !_page.TryUpdate(geometryHash: 1, vertices, indices, normals, colors);

        Debug.Log(
            $"FLAX_TERRAIN_SMOKE_READY vertices={_page.VertexCount} " +
            $"triangles={_page.IndexCount / 3} bytes={_page.PayloadBytes} " +
            $"meshUpdateSubmissions={_page.UploadSubmissions} " +
            $"firstUpdate={updated} unchangedSkipped={skippedUnchanged} source=synthetic");
    }

    public override void OnDestroy()
    {
        _page?.Dispose();
        _page = null;
    }

    private static void BuildSmokeTestGeometry(
        out Float3[] vertices,
        out ushort[] indices,
        out Float3[] normals,
        out Color32[] colors)
    {
        List<Float3> vertexList = new(2048);
        List<Float3> normalList = new(2048);
        List<Color32> colorList = new(2048);
        List<ushort> indexList = new(3072);

        Color32 surfaceColor = new(102, 110, 120, 255);
        Color32 tunnelColor = new(72, 78, 88, 255);
        Color32 floorColor = new(58, 64, 72, 255);

        // A flat plateau with a long opening. The opening exposes the test tunnel.
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-12, 4, -12), new Float3(-3, 4, -12),
            new Float3(-3, 4, 12), new Float3(-12, 4, 12),
            Float3.Up, surfaceColor, reverseWinding: true);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(3, 4, -12), new Float3(12, 4, -12),
            new Float3(12, 4, 12), new Float3(3, 4, 12),
            Float3.Up, surfaceColor, reverseWinding: true);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-3, 4, -12), new Float3(3, 4, -12),
            new Float3(3, 4, -9), new Float3(-3, 4, -9),
            Float3.Up, surfaceColor, reverseWinding: true);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-3, 4, 9), new Float3(3, 4, 9),
            new Float3(3, 4, 12), new Float3(-3, 4, 12),
            Float3.Up, surfaceColor, reverseWinding: true);

        // Inside-facing semi-cylindrical tunnel shell, open at both ends.
        const int arcSegments = 24;
        const int lengthSegments = 12;
        const float radius = 3.0f;
        const float centerY = 0.9f;
        const float startZ = -9.0f;
        const float endZ = 9.0f;

        for (int z = 0; z < lengthSegments; z++)
        {
            float z0 = startZ + (endZ - startZ) * z / lengthSegments;
            float z1 = startZ + (endZ - startZ) * (z + 1) / lengthSegments;

            for (int arc = 0; arc < arcSegments; arc++)
            {
                float a0 = MathF.PI * arc / arcSegments;
                float a1 = MathF.PI * (arc + 1) / arcSegments;

                Float3 p0 = new(radius * MathF.Cos(a0), centerY + radius * MathF.Sin(a0), z0);
                Float3 p1 = new(radius * MathF.Cos(a1), centerY + radius * MathF.Sin(a1), z0);
                Float3 p2 = new(radius * MathF.Cos(a1), centerY + radius * MathF.Sin(a1), z1);
                Float3 p3 = new(radius * MathF.Cos(a0), centerY + radius * MathF.Sin(a0), z1);

                Float3 normal = new(-MathF.Cos((a0 + a1) * 0.5f),
                    -MathF.Sin((a0 + a1) * 0.5f), 0);
                AddQuad(vertexList, normalList, colorList, indexList,
                    p0, p1, p2, p3, normal, tunnelColor, reverseWinding: true);
            }
        }

        // Walkable tunnel floor.
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-radius, -2.1f, startZ),
            new Float3(-radius, -2.1f, endZ),
            new Float3(radius, -2.1f, endZ),
            new Float3(radius, -2.1f, startZ),
            Float3.Up, floorColor);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
        normals = normalList.ToArray();
        colors = colorList.ToArray();
    }

    private static void AddQuad(
        List<Float3> vertices,
        List<Float3> normals,
        List<Color32> colors,
        List<ushort> indices,
        Float3 a,
        Float3 b,
        Float3 c,
        Float3 d,
        Float3 normal,
        Color32 color,
        bool reverseWinding = false)
    {
        int start = vertices.Count;

        vertices.Add(a);
        vertices.Add(b);
        vertices.Add(c);
        vertices.Add(d);

        normals.Add(normal);
        normals.Add(normal);
        normals.Add(normal);
        normals.Add(normal);

        colors.Add(color);
        colors.Add(color);
        colors.Add(color);
        colors.Add(color);

        ushort index = checked((ushort)start);
        if (reverseWinding)
        {
            indices.Add(index);
            indices.Add((ushort)(index + 2));
            indices.Add((ushort)(index + 1));
            indices.Add(index);
            indices.Add((ushort)(index + 3));
            indices.Add((ushort)(index + 2));
        }
        else
        {
            indices.Add(index);
            indices.Add((ushort)(index + 1));
            indices.Add((ushort)(index + 2));
            indices.Add(index);
            indices.Add((ushort)(index + 2));
            indices.Add((ushort)(index + 3));
        }
    }
}
