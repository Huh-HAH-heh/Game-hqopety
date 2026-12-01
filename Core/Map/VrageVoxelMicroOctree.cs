using System;
using System.Collections.Generic;
using System.IO;

namespace Core.Map;

/// <summary>
/// VRAGE-style sparse micro-octree for one 16x16x16 data channel.
/// Each node stores eight child summaries and an 8-bit child mask.
/// Uniform subtrees are folded into their parent's value and removed.
/// Content and material are stored in separate instances because they use
/// different reduction rules.
/// </summary>
public sealed class VrageVoxelMicroOctree
{
    public const int Side = 16;
    public const int ValueCount = Side * Side * Side;
    public const int RootLevel = 3;

    public enum Channel : byte
    {
        Content,
        Material
    }

    private const int RootKey = RootLevel << 12;
    private const ushort NullMaterial = 0;

    private readonly Dictionary<int, Node> _nodes = new(64);
    private readonly Channel _channel;
    private readonly ushort _defaultValue;

    public Channel DataChannel => _channel;
    public int NodeCount => _nodes.Count;
    public long EstimatedBytes => (long)_nodes.Count * 48L;

    public VrageVoxelMicroOctree(Channel channel, ushort defaultValue)
    {
        if (channel is not Channel.Content and not Channel.Material)
            throw new ArgumentOutOfRangeException(nameof(channel));

        _channel = channel;
        _defaultValue = defaultValue;
        _nodes.Add(RootKey, Node.Uniform(defaultValue));
    }

    public ushort GetValue(int x, int y, int z)
    {
        ValidateCoordinates(x, y, z);

        Node node = _nodes[RootKey];
        int nodeX = 0;
        int nodeY = 0;
        int nodeZ = 0;

        for (int level = RootLevel; level >= 0; level--)
        {
            GetChildCoordinates(
                x, y, z, level,
                out int childX, out int childY, out int childZ,
                out int childIndex);

            byte childBit = (byte)(1 << childIndex);
            if (level == 0 || (node.ChildMask & childBit) == 0)
                return node.GetValue(childIndex);

            nodeX = (nodeX << 1) | childX;
            nodeY = (nodeY << 1) | childY;
            nodeZ = (nodeZ << 1) | childZ;

            if (!_nodes.TryGetValue(
                    PackNode(level - 1, nodeX, nodeY, nodeZ),
                    out node))
            {
                throw new InvalidOperationException(
                    "Micro-octree child mask references a missing node.");
            }
        }

        throw new InvalidOperationException("Unreachable micro-octree traversal state.");
    }

    public short GetContent(int x, int y, int z)
    {
        EnsureChannel(Channel.Content);
        return unchecked((short)GetValue(x, y, z));
    }

    public ushort GetMaterial(int x, int y, int z)
    {
        EnsureChannel(Channel.Material);
        return GetValue(x, y, z);
    }

    public bool SetContent(int x, int y, int z, short value)
    {
        EnsureChannel(Channel.Content);
        return SetValue(x, y, z, unchecked((ushort)value));
    }

    public bool SetMaterial(int x, int y, int z, ushort value)
    {
        EnsureChannel(Channel.Material);
        return SetValue(x, y, z, value);
    }

    /// <summary>
    /// Reads a sample from a coarser representation. LOD 0 is the native
    /// 0.1 m data; each LOD step doubles the represented spatial interval.
    /// Coordinates are expressed in the selected LOD grid.
    /// </summary>
    public ushort GetValueAtLod(int lod, int x, int y, int z)
    {
        if ((uint)lod > RootLevel)
            throw new ArgumentOutOfRangeException(nameof(lod));

        int lodSide = Side >> lod;
        if ((uint)x >= (uint)lodSide ||
            (uint)y >= (uint)lodSide ||
            (uint)z >= (uint)lodSide)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        Node node = _nodes[RootKey];
        int nodeX = 0;
        int nodeY = 0;
        int nodeZ = 0;

        for (int level = RootLevel; level >= lod; level--)
        {
            int bitShift = level - lod;
            int childX = (x >> bitShift) & 1;
            int childY = (y >> bitShift) & 1;
            int childZ = (z >> bitShift) & 1;
            int childIndex = childX | (childY << 1) | (childZ << 2);
            byte childBit = (byte)(1 << childIndex);

            if (level == lod || (node.ChildMask & childBit) == 0)
                return node.GetValue(childIndex);

            nodeX = (nodeX << 1) | childX;
            nodeY = (nodeY << 1) | childY;
            nodeZ = (nodeZ << 1) | childZ;

            if (!_nodes.TryGetValue(
                    PackNode(level - 1, nodeX, nodeY, nodeZ),
                    out node))
            {
                throw new InvalidOperationException(
                    "Micro-octree child mask references a missing node.");
            }
        }

        throw new InvalidOperationException("Unreachable micro-octree LOD traversal state.");
    }

    public ushort GetFilteredValue()
    {
        Node root = _nodes[RootKey];
        return Filter(root, RootLevel + 1);
    }

    public bool TryGetUniformValue(out ushort value)
    {
        Node root = _nodes[RootKey];
        return root.ChildMask == 0 && root.TryGetUniformValue(out value);
    }

    public void Fill(ReadOnlySpan<ushort> values)
    {
        if (values.Length != ValueCount)
            throw new ArgumentException(
                $"Expected exactly {ValueCount} values.",
                nameof(values));

        _nodes.Clear();
        _nodes.Add(RootKey, Node.Uniform(_defaultValue));

        for (int z = 0; z < Side; z++)
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
            SetValue(x, y, z, values[x + y * Side + z * Side * Side]);
    }

    public void CopyValues(Span<ushort> destination)
    {
        if (destination.Length < ValueCount)
            throw new ArgumentException(
                $"Destination must contain at least {ValueCount} values.",
                nameof(destination));

        for (int z = 0; z < Side; z++)
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
            destination[x + y * Side + z * Side * Side] = GetValue(x, y, z);
    }

    public VrageVoxelMicroOctree Clone()
    {
        VrageVoxelMicroOctree clone = new(_channel, _defaultValue);
        clone._nodes.Clear();
        foreach (KeyValuePair<int, Node> pair in _nodes)
            clone._nodes.Add(pair.Key, pair.Value);
        return clone;
    }


    /// <summary>
    /// Writes a deterministic compact representation. The node dictionary is
    /// sorted by key so identical trees produce identical byte streams.
    /// </summary>
    public void WriteTo(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.Write((byte)1);
        writer.Write((byte)_channel);
        writer.Write(_defaultValue);
        writer.Write(_nodes.Count);

        int[] keys = new int[_nodes.Count];
        _nodes.Keys.CopyTo(keys, 0);
        Array.Sort(keys);

        foreach (int key in keys)
        {
            Node node = _nodes[key];
            writer.Write(key);
            writer.Write(node.ChildMask);
            writer.Write(node._valuesLow);
            writer.Write(node._valuesHigh);
        }
    }

    public static VrageVoxelMicroOctree ReadFrom(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        byte version = reader.ReadByte();
        if (version != 1)
            throw new InvalidDataException("Unsupported VRAGE micro-octree version.");

        Channel channel = (Channel)reader.ReadByte();
        if (channel is not Channel.Content and not Channel.Material)
            throw new InvalidDataException("Invalid VRAGE micro-octree data channel.");

        ushort defaultValue = reader.ReadUInt16();
        int nodeCount = reader.ReadInt32();
        if (nodeCount is < 1 or > 585)
            throw new InvalidDataException("Invalid VRAGE micro-octree node count.");

        VrageVoxelMicroOctree tree = new(channel, defaultValue);
        tree._nodes.Clear();

        for (int i = 0; i < nodeCount; i++)
        {
            int key = reader.ReadInt32();
            byte childMask = reader.ReadByte();
            ulong valuesLow = reader.ReadUInt64();
            ulong valuesHigh = reader.ReadUInt64();

            DecodeNodeKey(key, out int level, out int x, out int y, out int z);
            int coordinateLimit = 1 << (RootLevel - level);
            if (x >= coordinateLimit || y >= coordinateLimit || z >= coordinateLimit ||
                (level == 0 && childMask != 0))
            {
                throw new InvalidDataException("Invalid VRAGE micro-octree node coordinate.");
            }

            Node node = new()
            {
                ChildMask = childMask,
                _valuesLow = valuesLow,
                _valuesHigh = valuesHigh
            };

            if (!tree._nodes.TryAdd(key, node))
                throw new InvalidDataException("Duplicate VRAGE micro-octree node.");
        }

        tree.ValidateStructure();
        return tree;
    }

    private void ValidateStructure()
    {
        if (!_nodes.TryGetValue(RootKey, out _))
            throw new InvalidDataException("VRAGE micro-octree root node is missing.");

        foreach (KeyValuePair<int, Node> pair in _nodes)
        {
            DecodeNodeKey(pair.Key, out int level, out int x, out int y, out int z);
            Node node = pair.Value;

            if (level == RootLevel)
            {
                if (pair.Key != RootKey)
                    throw new InvalidDataException("VRAGE micro-octree has an invalid root.");
            }
            else
            {
                int parentLevel = level + 1;
                int parentX = x >> 1;
                int parentY = y >> 1;
                int parentZ = z >> 1;
                int childIndex = (x & 1) | ((y & 1) << 1) | ((z & 1) << 2);
                byte childBit = (byte)(1 << childIndex);

                if (!_nodes.TryGetValue(
                        PackNode(parentLevel, parentX, parentY, parentZ),
                        out Node parent) ||
                    (parent.ChildMask & childBit) == 0)
                {
                    throw new InvalidDataException(
                        "VRAGE micro-octree contains an unreachable child node.");
                }

                if (node.ChildMask == 0 && node.TryGetUniformValue(out _))
                {
                    throw new InvalidDataException(
                        "VRAGE micro-octree contains a subtree that should be collapsed.");
                }
            }

            for (int childIndex = 0; childIndex < 8; childIndex++)
            {
                byte childBit = (byte)(1 << childIndex);
                bool hasChild = (node.ChildMask & childBit) != 0;
                if (!hasChild)
                    continue;

                if (level == 0)
                    throw new InvalidDataException(
                        "A leaf-level micro-octree node cannot have children.");

                int childX = (x << 1) | (childIndex & 1);
                int childY = (y << 1) | ((childIndex >> 1) & 1);
                int childZ = (z << 1) | ((childIndex >> 2) & 1);
                if (!_nodes.TryGetValue(
                        PackNode(level - 1, childX, childY, childZ),
                        out Node child))
                {
                    throw new InvalidDataException(
                        "VRAGE micro-octree child mask references a missing node.");
                }

                if (node.GetValue(childIndex) != Filter(child, level))
                {
                    throw new InvalidDataException(
                        "VRAGE micro-octree child summary does not match its subtree.");
                }
            }
        }
    }

    private static void DecodeNodeKey(
        int key,
        out int level,
        out int x,
        out int y,
        out int z)
    {
        if (key < 0 || (key & ~0x3FFF) != 0)
            throw new InvalidDataException("Invalid VRAGE micro-octree node key.");

        level = (key >> 12) & 0x3;
        x = (key >> 8) & 0xF;
        y = (key >> 4) & 0xF;
        z = key & 0xF;
    }

    private bool SetValue(int x, int y, int z, ushort value)
    {
        ValidateCoordinates(x, y, z);
        if (GetValue(x, y, z) == value)
            return false;

        SetNode(
            RootLevel, 0, 0, 0,
            x, y, z,
            value,
            out _);

        return true;
    }

    private bool SetNode(
        int level,
        int nodeX,
        int nodeY,
        int nodeZ,
        int x,
        int y,
        int z,
        ushort value,
        out ushort uniformValue)
    {
        int key = PackNode(level, nodeX, nodeY, nodeZ);
        Node node = _nodes.TryGetValue(key, out Node existing)
            ? existing
            : Node.Uniform(_defaultValue);

        GetChildCoordinates(
            x, y, z, level,
            out int childX, out int childY, out int childZ,
            out int childIndex);

        byte childBit = (byte)(1 << childIndex);

        if (level == 0)
        {
            node.SetValue(childIndex, value);
            if (node.TryGetUniformValue(out uniformValue))
            {
                if (level == RootLevel)
                    _nodes[key] = node;
                else
                    _nodes.Remove(key);
                return true;
            }

            _nodes[key] = node;
            uniformValue = default;
            return false;
        }

        int childNodeX = (nodeX << 1) | childX;
        int childNodeY = (nodeY << 1) | childY;
        int childNodeZ = (nodeZ << 1) | childZ;
        int childKey = PackNode(
            level - 1,
            childNodeX,
            childNodeY,
            childNodeZ);

        if ((node.ChildMask & childBit) == 0)
        {
            ushort oldValue = node.GetValue(childIndex);
            if (oldValue == value)
            {
                if (node.ChildMask == 0 &&
                    node.TryGetUniformValue(out uniformValue))
                {
                    if (level == RootLevel)
                        _nodes[key] = node;
                    else
                        _nodes.Remove(key);
                    return true;
                }

                _nodes[key] = node;
                uniformValue = default;
                return false;
            }

            _nodes[childKey] = Node.Uniform(oldValue);
        }

        bool childIsUniform = SetNode(
            level - 1,
            childNodeX,
            childNodeY,
            childNodeZ,
            x, y, z,
            value,
            out ushort childUniformValue);

        if (childIsUniform)
        {
            node.ChildMask &= (byte)~childBit;
            node.SetValue(childIndex, childUniformValue);
            _nodes.Remove(childKey);
        }
        else
        {
            node.ChildMask |= childBit;
            if (!_nodes.TryGetValue(childKey, out Node childNode))
            {
                throw new InvalidOperationException(
                    "Micro-octree update lost a child node.");
            }

            node.SetValue(childIndex, Filter(childNode, level));
        }

        if (node.ChildMask == 0 &&
            node.TryGetUniformValue(out uniformValue))
        {
            if (level == RootLevel)
                _nodes[key] = node;
            else
                _nodes.Remove(key);
            return true;
        }

        _nodes[key] = node;
        uniformValue = default;
        return false;
    }

    private ushort Filter(Node node, int lod)
    {
        if (_channel == Channel.Content)
            return FilterContent(node, lod);

        return FilterMaterial(node);
    }

    /// <summary>
    /// Mirrors VRAGE's content reduction: at coarse macro levels average the
    /// eight signed samples; at lower levels preserve the first signed-distance
    /// sample and halve it when the child region is not uniform at saturation.
    /// The project's signed 16-bit precision is retained instead of reducing
    /// the values to VRAGE's byte representation.
    /// </summary>
    private static ushort FilterContent(Node node, int lod)
    {
        if (lod > 2)
        {
            int total = 0;
            for (int i = 0; i < 8; i++)
                total += unchecked((short)node.GetValue(i));

            return unchecked((ushort)(short)(total / 8));
        }

        short first = unchecked((short)node.GetValue(0));
        int sum = 0;
        for (int i = 0; i < 8; i++)
            sum += unchecked((short)node.GetValue(i));

        int average = sum / 8;
        if (average != short.MaxValue && average != short.MinValue)
            average /= 2;

        if (average != first ||
            (first != short.MaxValue && first != short.MinValue))
        {
            first = (short)(first / 2);
        }

        return unchecked((ushort)first);
    }

    /// <summary>Mirrors VRAGE's material histogram filter, ignoring material 0.</summary>
    private static ushort FilterMaterial(Node node)
    {
        ushort bestMaterial = NullMaterial;
        int bestCount = 0;

        for (int i = 0; i < 8; i++)
        {
            ushort candidate = node.GetValue(i);
            if (candidate == NullMaterial)
                continue;

            int count = 0;
            for (int j = 0; j < 8; j++)
            {
                if (node.GetValue(j) == candidate)
                    count++;
            }

            if (count > bestCount)
            {
                bestCount = count;
                bestMaterial = candidate;
            }
        }

        return bestMaterial;
    }

    private static void GetChildCoordinates(
        int x,
        int y,
        int z,
        int level,
        out int childX,
        out int childY,
        out int childZ,
        out int childIndex)
    {
        childX = (x >> level) & 1;
        childY = (y >> level) & 1;
        childZ = (z >> level) & 1;
        childIndex = childX | (childY << 1) | (childZ << 2);
    }

    private static int PackNode(int level, int x, int y, int z) =>
        (level << 12) | (x << 8) | (y << 4) | z;

    private void EnsureChannel(Channel expected)
    {
        if (_channel != expected)
            throw new InvalidOperationException(
                $"This micro-octree stores {_channel}, not {expected}.");
    }

    private static void ValidateCoordinates(int x, int y, int z)
    {
        if ((uint)x >= Side || (uint)y >= Side || (uint)z >= Side)
            throw new ArgumentOutOfRangeException(nameof(x));
    }

    private struct Node
    {
        public byte ChildMask;
        private ulong _valuesLow;
        private ulong _valuesHigh;

        public ushort GetValue(int index)
        {
            if ((uint)index >= 8)
                throw new ArgumentOutOfRangeException(nameof(index));

            int shift = (index & 3) << 4;
            ulong packed = index < 4 ? _valuesLow : _valuesHigh;
            return (ushort)(packed >> shift);
        }

        public void SetValue(int index, ushort value)
        {
            if ((uint)index >= 8)
                throw new ArgumentOutOfRangeException(nameof(index));

            int shift = (index & 3) << 4;
            ulong mask = 0xFFFFUL << shift;
            ulong packed = index < 4 ? _valuesLow : _valuesHigh;
            packed = (packed & ~mask) | ((ulong)value << shift);

            if (index < 4)
                _valuesLow = packed;
            else
                _valuesHigh = packed;
        }

        public bool TryGetUniformValue(out ushort value)
        {
            value = GetValue(0);
            for (int i = 1; i < 8; i++)
            {
                if (GetValue(i) != value)
                    return false;
            }

            return ChildMask == 0;
        }

        public static Node Uniform(ushort value)
        {
            Node node = default;
            for (int i = 0; i < 8; i++)
                node.SetValue(i, value);
            return node;
        }
    }
}
