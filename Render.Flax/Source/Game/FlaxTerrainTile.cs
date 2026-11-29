using System;
using System.Collections.Generic;
using System.Numerics;
using Core.Map;
using FlaxEngine;
using RimClone.Render.Terrain;

internal sealed class FlaxTerrainTile : IDisposable
{
    private readonly List<FlaxTerrainPage> _pages = new(4);
    private readonly TerrainMeshPalette _palette = new();
    private bool _disposed;

    public int PageCount => _pages.Count;
    public long UploadedBytes { get; private set; }
    public int UploadSubmissions { get; private set; }

    public void Rebuild(
        SparseVoxelField field,
        Actor owner,
        int chunkX,
        int chunkY,
        int chunkZ,
        int cellsPerAxis = 64)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(owner);

        using VoxelChunkBuildInput input = new(
            field,
            chunkX,
            chunkY,
            chunkZ,
            step: 1,
            cellsPerAxis: cellsPerAxis);

        input.CaptureAll();
        VoxelMeshData[] packets = VoxelChunkMesher.BuildSurfaceData(input, _palette);

        try
        {
            EnsurePageCount(packets.Length, owner);

            for (int i = 0; i < packets.Length; i++)
            {
                VoxelMeshData packet = packets[i];
                FlaxTerrainPage page = _pages[i];

                ulong hash = TerrainMeshHash.Compute(packet);
                if (page.GeometryHash == hash)
                    continue;

                ConvertPacket(
                    packet,
                    out Float3[] vertices,
                    out ushort[] indices,
                    out Float3[] normals,
                    out Color32[] colors);

                if (page.TryUpdate(hash, vertices, indices, normals, colors))
                {
                    UploadSubmissions++;
                    UploadedBytes += page.PayloadBytes;
                }
            }
        }
        finally
        {
            foreach (VoxelMeshData packet in packets)
                packet.ReturnCpuArrays();
        }
    }

    private void EnsurePageCount(int count, Actor owner)
    {
        while (_pages.Count < count)
        {
            int index = _pages.Count;
            FlaxTerrainPage page = new();
            page.Initialize(owner, $"Terrain Tile Page {index}");
            _pages.Add(page);
        }

        while (_pages.Count > count)
        {
            int last = _pages.Count - 1;
            _pages[last].Dispose();
            _pages.RemoveAt(last);
        }
    }

    private static void ConvertPacket(
        VoxelMeshData source,
        out Float3[] vertices,
        out ushort[] indices,
        out Float3[] normals,
        out Color32[] colors)
    {
        ReadOnlySpan<Vector3> sourceVertices = source.Vertices;
        ReadOnlySpan<Vector3> sourceNormals = source.Normals;
        ReadOnlySpan<byte> sourceColors = source.Colors;
        ReadOnlySpan<ushort> sourceIndices = source.Indices;

        vertices = new Float3[source.VertexCount];
        normals = new Float3[source.VertexCount];
        colors = new Color32[source.VertexCount];
        indices = new ushort[source.IndexCount];

        for (int i = 0; i < sourceVertices.Length; i++)
        {
            Vector3 p = sourceVertices[i];
            Vector3 n = sourceNormals[i];

            vertices[i] = new Float3(p.X, p.Y, p.Z);
            normals[i] = new Float3(n.X, n.Y, n.Z);

            int colorOffset = i * 4;
            colors[i] = new Color32(
                sourceColors[colorOffset],
                sourceColors[colorOffset + 1],
                sourceColors[colorOffset + 2],
                sourceColors[colorOffset + 3]);
        }

        // Flax's Mesh.UpdateMesh expects clockwise triangle winding.
        // The CPU mesher emits the Raylib/OpenGL order, so reverse each triangle
        // while preserving the same vertices and their field-derived normals.
        for (int i = 0; i < sourceIndices.Length; i += 3)
        {
            int a = sourceIndices[i] - source.IndexBase;
            int b = sourceIndices[i + 1] - source.IndexBase;
            int c = sourceIndices[i + 2] - source.IndexBase;

            if ((uint)a >= (uint)vertices.Length ||
                (uint)b >= (uint)vertices.Length ||
                (uint)c >= (uint)vertices.Length)
                throw new InvalidOperationException("CPU mesh index references outside its packet.");

            indices[i] = checked((ushort)a);
            indices[i + 1] = checked((ushort)c);
            indices[i + 2] = checked((ushort)b);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        foreach (FlaxTerrainPage page in _pages)
            page.Dispose();
        _pages.Clear();
    }
}

internal static class TerrainMeshHash
{
    private const ulong Offset = 14695981039346656037UL;
    private const ulong Prime = 1099511628211UL;

    public static ulong Compute(VoxelMeshData packet)
    {
        ulong hash = Offset;
        hash = Append(hash, (uint)packet.VertexCount);
        hash = Append(hash, (uint)packet.IndexCount);

        foreach (Vector3 value in packet.Vertices)
        {
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.X));
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.Y));
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.Z));
        }

        foreach (Vector3 value in packet.Normals)
        {
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.X));
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.Y));
            hash = Append(hash, BitConverter.SingleToUInt32Bits(value.Z));
        }

        foreach (byte value in packet.Colors)
            hash = Append(hash, value);

        foreach (ushort value in packet.Indices)
            hash = Append(hash, (uint)(value - packet.IndexBase));

        return hash == 0 ? 1UL : hash;
    }

    private static ulong Append(ulong hash, uint value)
    {
        hash = (hash ^ (byte)value) * Prime;
        hash = (hash ^ (byte)(value >> 8)) * Prime;
        hash = (hash ^ (byte)(value >> 16)) * Prime;
        hash = (hash ^ (byte)(value >> 24)) * Prime;
        return hash;
    }

    private static ulong Append(ulong hash, byte value) =>
        (hash ^ value) * Prime;
}
