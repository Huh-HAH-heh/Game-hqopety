using System.Numerics;
using System.Runtime.CompilerServices;

namespace Core.Map.VRage;

public enum VoxelOctreeChannelKind : byte
{
    Content,
    Material,
    Flags
}

/// <summary>
/// One byte channel stored as a sparse 8-way octree.
/// A node stores eight child summaries; a child node exists only when that
/// child region is not representable by one uniform byte value.
/// </summary>
/// <remarks>
/// This is the VRage storage primitive adapted for RimClone:
/// Content and Material use independent instances and independent filters.
/// Writes are single-writer. Concurrent readers must consume immutable snapshots.
/// </remarks>
public sealed class SparseVoxelOctreeChannel
{
    [InlineArray(8)]
    private struct ChildValues
    {
        private byte _element0;
    }

    private struct Node
    {
        public byte ChildMask;
        private ChildValues _values;

        public readonly bool HasChildren => ChildMask != 0;

        public readonly bool HasChild(int index) =>
            (ChildMask & (1 << index)) != 0;

        public void SetChild(int index, bool enabled)
        {
            byte bit = (byte)(1 << index);
            ChildMask = enabled
                ? (byte)(ChildMask | bit)
                : (byte)(ChildMask & ~bit);
        }

        public readonly byte GetValue(int index) => _values[index];

        public void SetValue(int index, byte value) => _values[index] = value;

        public readonly bool AllValuesSame(out byte value)
        {
            value = _values[0];
            for (int i = 1; i < 8; i++)
            {
                if (_values[i] != value)
                    return false;
            }

            return true;
        }

        public static Node Uniform(byte value)
        {
            Node node = default;
            for (int i = 0; i < 8; i++)
                node._values[i] = value;
            return node;
        }
    }

    // Packed like VRage MyCellCoord.PackId64: 4 LOD bits + 20 bits per axis.
    private const int LodShift = 60;
    private const int XShift = 40;
    private const int YShift = 20;
    private const ulong CoordinateMask = (1UL << 20) - 1UL;
    private readonly Dictionary<ulong, Node> _nodes = new();
    private readonly ulong _rootKey;
    private readonly byte _nullMaterial;
    private readonly VoxelOctreeChannelKind _kind;
    private readonly int _rootLod;

    public int Size { get; }
    public VoxelOctreeChannelKind Kind => _kind;
    public byte DefaultValue { get; private set; }
    public int AllocatedNodeCount => _nodes.Count;

    /// <summary>Payload bytes of node data only; excludes Dictionary capacity and runtime overhead.</summary>
    public long NodePayloadBytes => (long)_nodes.Count * 9L;

    public bool IsUniform =>
        _nodes.TryGetValue(_rootKey, out Node root) &&
        root.ChildMask == 0 &&
        root.AllValuesSame(out _);

    public SparseVoxelOctreeChannel(
        int size,
        VoxelOctreeChannelKind kind,
        byte defaultValue,
        byte nullMaterial = byte.MaxValue)
    {
        if (size < 2 || size > 65_536 || !BitOperations.IsPow2((uint)size))
            throw new ArgumentOutOfRangeException(nameof(size), "Octree size must be a power of two and at least 2.");

        Size = size;
        _rootLod = BitOperations.Log2((uint)size) - 1;
        _rootKey = PackKey(0, 0, 0, _rootLod);
        _kind = kind;
        _nullMaterial = nullMaterial;
        DefaultValue = defaultValue;

        _nodes.Add(_rootKey, Node.Uniform(defaultValue));
    }

    /// <summary>
    /// Reads one voxel. lod=0 reads native data; lod=N reads the stored
    /// aggregate for a 2^N-sized region.
    /// </summary>
    public byte Get(int x, int y, int z, int lod = 0)
    {
        ValidateCoordinate(x, y, z);
        if ((uint)lod > (uint)_rootLod)
            throw new ArgumentOutOfRangeException(nameof(lod));

        ulong key = _rootKey;
        Node node = _nodes[key];
        int level = _rootLod;

        while (true)
        {
            int childIndex = ChildIndex(x, y, z, level);
            byte value = node.GetValue(childIndex);

            if (level == lod || level == 0 || !node.HasChild(childIndex))
                return value;

            key = ChildKey(key, childIndex, checked((byte)(level - 1)));
            if (!_nodes.TryGetValue(key, out node))
                return value;

            level--;
        }
    }

    /// <summary>Writes one native voxel and collapses uniform subtrees on the way back up.</summary>
    public bool Set(int x, int y, int z, byte value)
    {
        ValidateCoordinate(x, y, z);
        if (Get(x, y, z) == value)
            return false;

        Write(_rootKey, _rootLod, x, y, z, value);
        return true;
    }

    public void ResetToUniform(byte value)
    {
        _nodes.Clear();
        _nodes.Add(_rootKey, Node.Uniform(value));
        DefaultValue = value;
    }

    /// <summary>Returns the filtered value representing the complete octree volume.</summary>
    public byte GetRootSummary()
    {
        Node root = _nodes[_rootKey];
        return Filter(root, _rootLod);
    }

    /// <summary>
    /// Reads an axis-aligned range. Destination is tightly packed with X as the
    /// fastest axis, then Y, then Z. Coordinates and dimensions are in LOD voxels.
    /// </summary>
    public void ReadRange(
        int startX,
        int startY,
        int startZ,
        int width,
        int height,
        int depth,
        int lod,
        Span<byte> destination)
    {
        if ((uint)lod > (uint)_rootLod)
            throw new ArgumentOutOfRangeException(nameof(lod));
        ValidateRange(startX, startY, startZ, width, height, depth, 1L << lod);
        if ((long)width * height * depth > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(destination));

        int step = 1 << lod;
        int index = 0;
        for (int z = 0; z < depth; z++)
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            destination[index++] = Get(
                startX + x * step,
                startY + y * step,
                startZ + z * step,
                lod);
        }
    }

    /// <summary>
    /// Writes a tightly packed X-major range. The caller owns synchronization;
    /// changes are applied sample-by-sample and uniform subtrees collapse eagerly.
    /// </summary>
    public void WriteRange(
        int startX,
        int startY,
        int startZ,
        int width,
        int height,
        int depth,
        ReadOnlySpan<byte> source)
    {
        ValidateRange(startX, startY, startZ, width, height, depth, 1);
        if ((long)width * height * depth > source.Length)
            throw new ArgumentOutOfRangeException(nameof(source));

        int index = 0;
        for (int z = 0; z < depth; z++)
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            Set(startX + x, startY + y, startZ + z, source[index++]);
    }

    public bool TryGetUniformValue(out byte value)
    {
        if (_nodes.TryGetValue(_rootKey, out Node root) &&
            root.ChildMask == 0 &&
            root.AllValuesSame(out value))
            return true;

        value = default;
        return false;
    }

    private void Write(ulong key, int level, int x, int y, int z, byte value)
    {
        Node node = _nodes[key];
        int childIndex = ChildIndex(x, y, z, level);

        if (level == 0)
        {
            node.SetValue(childIndex, value);
            _nodes[key] = node;
            return;
        }

        ulong childKey = ChildKey(key, childIndex, level - 1);
        if (!node.HasChild(childIndex))
        {
            byte inheritedValue = node.GetValue(childIndex);
            _nodes.Add(childKey, Node.Uniform(inheritedValue));
            node.SetChild(childIndex, true);
        }

        Write(childKey, level - 1, x, y, z, value);

        Node child = _nodes[childKey];
        if (!child.HasChildren && child.AllValuesSame(out byte uniformValue))
        {
            node.SetChild(childIndex, false);
            node.SetValue(childIndex, uniformValue);
            _nodes.Remove(childKey);
        }
        else
        {
            node.SetValue(childIndex, Filter(child, level - 1));
        }

        _nodes[key] = node;
    }

    private byte Filter(in Node child, int childLod)
    {
        return _kind switch
        {
            VoxelOctreeChannelKind.Content => FilterContent(child, childLod),
            VoxelOctreeChannelKind.Material => FilterMaterial(child),
            VoxelOctreeChannelKind.Flags => FilterFlags(child),
            _ => throw new InvalidOperationException("Unknown voxel channel kind.")
        };
    }

    // VRage's signed-distance reduction: average at high levels, then preserve
    // and halve the signed-distance estimate close to the isosurface.
    private static byte FilterContent(in Node child, int lod)
    {
        if (lod > 2)
        {
            int sum = 0;
            for (int i = 0; i < 8; i++)
                sum += child.GetValue(i);

            return (byte)(sum >> 3);
        }

        float signedDistance = ToSignedDistance(child.GetValue(0));
        byte average = AverageContent(child);
        float averageSignedDistance = ToSignedDistance(average);

        if (averageSignedDistance != signedDistance ||
            (signedDistance != 1f && signedDistance != -1f))
        {
            signedDistance *= 0.5f;
        }

        return FromSignedDistance(signedDistance);
    }

    private static byte AverageContent(in Node child)
    {
        float sum = 0f;
        for (int i = 0; i < 8; i++)
            sum += ToSignedDistance(child.GetValue(i));

        float average = sum * 0.125f;
        if (average != 1f && average != -1f)
            average *= 0.5f;

        return FromSignedDistance(average);
    }

    private static float ToSignedDistance(byte value) =>
        (value / 255f) * 2f - 1f;

    private static byte FromSignedDistance(float value) =>
        (byte)Math.Clamp((int)((value * 0.5f + 0.5f) * 255f + 0.5f), 0, 255);

    // VRage's material channel chooses the most frequent non-null material.
    // Ties keep the first value encountered, matching its stable scan order.
    private byte FilterMaterial(in Node child)
    {
        Span<byte> values = stackalloc byte[8];
        Span<byte> counts = stackalloc byte[8];
        int distinct = 0;

        for (int i = 0; i < 8; i++)
        {
            byte value = child.GetValue(i);
            if (value == _nullMaterial)
                continue;

            int found = -1;
            for (int j = 0; j < distinct; j++)
            {
                if (values[j] == value)
                {
                    found = j;
                    break;
                }
            }

            if (found >= 0)
                counts[found]++;
            else
            {
                values[distinct] = value;
                counts[distinct] = 1;
                distinct++;
            }
        }

        if (distinct == 0)
            return _nullMaterial;

        int bestIndex = 0;
        for (int i = 1; i < distinct; i++)
        {
            if (counts[i] > counts[bestIndex])
                bestIndex = i;
        }

        return values[bestIndex];
    }

    private static byte FilterFlags(in Node child)
    {
        byte flags = 0;
        for (int i = 0; i < 8; i++)
            flags |= child.GetValue(i);
        return flags;
    }

    private static int ChildIndex(int x, int y, int z, int level) =>
        ((x >> level) & 1) |
        (((y >> level) & 1) << 1) |
        (((z >> level) & 1) << 2);

    private static ulong ChildKey(ulong parent, int childIndex, int childLod)
    {
        int parentX = (int)((parent >> XShift) & CoordinateMask);
        int parentY = (int)((parent >> YShift) & CoordinateMask);
        int parentZ = (int)(parent & CoordinateMask);
        return PackKey(
            (parentX << 1) | (childIndex & 1),
            (parentY << 1) | ((childIndex >> 1) & 1),
            (parentZ << 1) | ((childIndex >> 2) & 1),
            childLod);
    }

    private static ulong PackKey(int x, int y, int z, int lod) =>
        ((ulong)lod << LodShift) |
        ((ulong)(uint)x << XShift) |
        ((ulong)(uint)y << YShift) |
        (uint)z;

    private void ValidateRange(
        int startX,
        int startY,
        int startZ,
        int width,
        int height,
        int depth,
        long step)
    {
        if (width < 0 || height < 0 || depth < 0 ||
            startX < 0 || startY < 0 || startZ < 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        if (width == 0 || height == 0 || depth == 0)
            return;

        long endX = startX + (width - 1L) * step;
        long endY = startY + (height - 1L) * step;
        long endZ = startZ + (depth - 1L) * step;
        if (endX >= Size || endY >= Size || endZ >= Size)
            throw new ArgumentOutOfRangeException(nameof(width), "Range exceeds octree bounds.");
    }

    private void ValidateCoordinate(int x, int y, int z)
    {
        if ((uint)x >= (uint)Size ||
            (uint)y >= (uint)Size ||
            (uint)z >= (uint)Size)
            throw new ArgumentOutOfRangeException(nameof(x), "Voxel coordinate is outside the octree.");
    }
}

/// <summary>
/// Space-Engineers-style voxel storage facade: independent octrees for
/// occupancy/content, material IDs and additional bit flags.
/// </summary>
public sealed class SparseVoxelOctreeStorage
{
    public const byte NullMaterial = byte.MaxValue;

    public int Size { get; }
    public SparseVoxelOctreeChannel Content { get; }
    public SparseVoxelOctreeChannel Material { get; }
    public SparseVoxelOctreeChannel Flags { get; }

    public SparseVoxelOctreeStorage(int size)
    {
        Size = size;
        Content = new SparseVoxelOctreeChannel(
            size, VoxelOctreeChannelKind.Content, defaultValue: 0);
        Material = new SparseVoxelOctreeChannel(
            size, VoxelOctreeChannelKind.Material, defaultValue: NullMaterial,
            nullMaterial: NullMaterial);
        Flags = new SparseVoxelOctreeChannel(
            size, VoxelOctreeChannelKind.Flags, defaultValue: 0);
    }

    public byte GetContent(int x, int y, int z, int lod = 0) =>
        Content.Get(x, y, z, lod);

    public byte GetMaterial(int x, int y, int z, int lod = 0) =>
        Material.Get(x, y, z, lod);

    public byte GetFlags(int x, int y, int z, int lod = 0) =>
        Flags.Get(x, y, z, lod);

    public void SetContent(int x, int y, int z, byte content) =>
        Content.Set(x, y, z, content);

    public void SetMaterial(int x, int y, int z, byte material) =>
        Material.Set(x, y, z, material);

    public void SetFlags(int x, int y, int z, byte flags) =>
        Flags.Set(x, y, z, flags);
}
