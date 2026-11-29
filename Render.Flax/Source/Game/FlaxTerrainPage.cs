using System;
using FlaxEngine;

/// <summary>
/// Owns one bounded Flax virtual Mesh page.
/// UpdateMesh is called only when the caller supplies a different geometry hash.
/// One update replaces this page's payload; unrelated pages are not touched.
/// </summary>
public sealed class FlaxTerrainPage : IDisposable
{
    public const int MaximumVertices = 60_000;
    public const int MaximumIndices = 270_000;

    private Model _model;
    private StaticModel _actor;
    private Mesh _mesh;
    private ulong _geometryHash;
    private bool _hasGeometry;
    private bool _disposed;

    public int UploadSubmissions { get; private set; }
    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public long PayloadBytes { get; private set; }
    public ulong GeometryHash => _geometryHash;

    public void Initialize(Actor owner, string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mesh != null)
            throw new InvalidOperationException("Terrain page is already initialized.");
        if (owner == null)
            throw new ArgumentNullException(nameof(owner));

        _model = Content.CreateVirtualAsset<Model>();
        if (_model == null)
            throw new InvalidOperationException("Flax did not create a virtual Model.");

        if (_model.SetupLODs(new[] { 1 }))
            throw new InvalidOperationException("Flax failed to create a Model LOD.");

        _mesh = _model.LODs[0].Meshes[0];
        _actor = owner.GetOrAddChild<StaticModel>();
        _actor.Name = name;
        _actor.Model = _model;
    }

    /// <summary>
    /// Replaces this one bounded mesh page. Returns false and performs no Flax
    /// API call when the geometry hash is unchanged.
    /// Must be called on the Flax game/render thread.
    /// </summary>
    public bool TryUpdate(
        ulong geometryHash,
        Float3[] vertices,
        ushort[] indices,
        Float3[] normals,
        Color32[] colors)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mesh == null)
            throw new InvalidOperationException("Initialize the terrain page before updating it.");

        if (_hasGeometry && geometryHash == _geometryHash)
            return false;

        Validate(vertices, indices, normals, colors);

        // Flax's public C# API replaces this Mesh payload. The page is deliberately
        // bounded so the update cost cannot become a full-world upload.
        _mesh.UpdateMesh(vertices, indices, normals, null, null, colors);

        _geometryHash = geometryHash;
        _hasGeometry = true;
        UploadSubmissions++;
        VertexCount = vertices.Length;
        IndexCount = indices.Length;
        PayloadBytes = (long)vertices.Length * 28L + (long)indices.Length * sizeof(ushort);
        return true;
    }

    private static void Validate(
        Float3[] vertices,
        ushort[] indices,
        Float3[] normals,
        Color32[] colors)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(normals);
        ArgumentNullException.ThrowIfNull(colors);

        if (vertices.Length == 0 || indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException("A terrain page must contain indexed triangles.");
        if (vertices.Length > MaximumVertices || indices.Length > MaximumIndices)
            throw new ArgumentOutOfRangeException(
                nameof(vertices),
                $"Terrain page exceeds limits: vertices={vertices.Length}/{MaximumVertices}, indices={indices.Length}/{MaximumIndices}.");
        if (normals.Length != vertices.Length || colors.Length != vertices.Length)
            throw new ArgumentException("Terrain vertex attributes must have the same length as positions.");

        for (int i = 0; i < indices.Length; i++)
        {
            if (indices[i] >= vertices.Length)
                throw new ArgumentException($"Index {i} references vertex {indices[i]} outside {vertices.Length} vertices.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_actor != null)
            FlaxEngine.Object.Destroy(ref _actor);
        if (_model != null)
            FlaxEngine.Object.Destroy(ref _model);

        _mesh = null;
        VertexCount = 0;
        IndexCount = 0;
        PayloadBytes = 0;
    }
}
