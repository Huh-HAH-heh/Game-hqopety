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
    private Model _model;
    private StaticModel _modelActor;

    public override void OnStart()
    {
        _model = Content.CreateVirtualAsset<Model>();
        if (_model == null)
            throw new InvalidOperationException("Flax did not create a virtual terrain Model.");

        if (_model.SetupLODs(new[] { 1 }))
            throw new InvalidOperationException("Flax failed to create the terrain Model LOD.");

        BuildSmokeTestGeometry(
            out Float3[] vertices,
            out int[] triangles,
            out Float3[] normals,
            out Color32[] colors);

        Mesh mesh = _model.LODs[0].Meshes[0];
        mesh.UpdateMesh(vertices, triangles, normals, null, null, colors);

        _modelActor = Actor.GetOrAddChild<StaticModel>();
        _modelActor.Name = "Flax Terrain Smoke Test";
        _modelActor.Model = _model;

        Debug.Log(
            $"FLAX_TERRAIN_SMOKE_READY vertices={vertices.Length} " +
            $"triangles={triangles.Length / 3} meshUpdates=1 source=synthetic");
    }

    public override void OnDestroy()
    {
        if (_modelActor != null)
            FlaxEngine.Object.Destroy(ref _modelActor);

        if (_model != null)
            FlaxEngine.Object.Destroy(ref _model);
    }

    private static void BuildSmokeTestGeometry(
        out Float3[] vertices,
        out int[] triangles,
        out Float3[] normals,
        out Color32[] colors)
    {
        List<Float3> vertexList = new(2048);
        List<Float3> normalList = new(2048);
        List<Color32> colorList = new(2048);
        List<int> indexList = new(3072);

        Color32 surfaceColor = new(102, 110, 120, 255);
        Color32 tunnelColor = new(72, 78, 88, 255);
        Color32 floorColor = new(58, 64, 72, 255);

        // A flat plateau with a long opening. The opening exposes the test tunnel.
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-12, 4, -12), new Float3(-3, 4, -12),
            new Float3(-3, 4, 12), new Float3(-12, 4, 12),
            Float3.Up, surfaceColor);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(3, 4, -12), new Float3(12, 4, -12),
            new Float3(12, 4, 12), new Float3(3, 4, 12),
            Float3.Up, surfaceColor);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-3, 4, -12), new Float3(3, 4, -12),
            new Float3(3, 4, -9), new Float3(-3, 4, -9),
            Float3.Up, surfaceColor);
        AddQuad(vertexList, normalList, colorList, indexList,
            new Float3(-3, 4, 9), new Float3(3, 4, 9),
            new Float3(3, 4, 12), new Float3(-3, 4, 12),
            Float3.Up, surfaceColor);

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
                    p0, p1, p2, p3, normal, tunnelColor);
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
        triangles = indexList.ToArray();
        normals = normalList.ToArray();
        colors = colorList.ToArray();
    }

    private static void AddQuad(
        List<Float3> vertices,
        List<Float3> normals,
        List<Color32> colors,
        List<int> indices,
        Float3 a,
        Float3 b,
        Float3 c,
        Float3 d,
        Float3 normal,
        Color32 color)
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

        indices.Add(start);
        indices.Add(start + 1);
        indices.Add(start + 2);
        indices.Add(start);
        indices.Add(start + 2);
        indices.Add(start + 3);
    }
}
