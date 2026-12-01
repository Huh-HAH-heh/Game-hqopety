using System;
using System.Buffers;
using System.Collections.Generic;

namespace Core.Map;

/// <summary>
/// VRAGE-style two-channel voxel storage:
/// - independent Content and Material macro octrees;
/// - procedural provider leaves for untouched regions;
/// - editable 16^3 micro-octree leaves;
/// - 8-way nodes with a child mask and one filtered value per child.
/// 
/// A single world/update thread owns writes. Readers that run concurrently must
/// use an immutable snapshot; this mutable storage intentionally has no locks.
/// </summary>
public sealed class VrageVoxelStorage
{
    public const int LeafLod = 4;
    public const int LeafSize = 1 << LeafLod;

    public delegate short ContentProvider(int lod, int x, int y, int z);
    public delegate ushort MaterialProvider(int lod, int x, int y, int z);

    private readonly ChannelTree _content;
    private readonly ChannelTree _material;
    private readonly short _outsideContent;
    private readonly ushort _outsideMaterial;

    public int Width { get; }
    public int Height { get; }
    public int Depth { get; }
    public int RootSize { get; }
    public int RootLod { get; }

    public int ContentMacroNodeCount => _content.NodeCount;
    public int MaterialMacroNodeCount => _material.NodeCount;
    public int ContentProviderLeafCount => _content.ProviderLeafCount;
    public int MaterialProviderLeafCount => _material.ProviderLeafCount;
    public int ContentMicroLeafCount => _content.MicroLeafCount;
    public int MaterialMicroLeafCount => _material.MicroLeafCount;

    public long EstimatedStorageBytes =>
        _content.EstimatedBytes + _material.EstimatedBytes;

    public VrageVoxelStorage(
        int width,
        int height,
        int depth,
        ContentProvider contentProvider,
        MaterialProvider materialProvider,
        short outsideContent = -32,
        ushort outsideMaterial = 0)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (depth <= 0) throw new ArgumentOutOfRangeException(nameof(depth));
        ArgumentNullException.ThrowIfNull(contentProvider);
        ArgumentNullException.ThrowIfNull(materialProvider);

        Width = width;
        Height = height;
        Depth = depth;
        _outsideContent = outsideContent;
        _outsideMaterial = outsideMaterial;

        int size = LeafSize;
        int lod = LeafLod;
        int maxDimension = Math.Max(width, Math.Max(height, depth));
        while (size < maxDimension)
        {
            if (size > (1 << 29))
                throw new ArgumentOutOfRangeException(nameof(width), "World dimensions exceed octree address range.");

            size <<= 1;
            lod++;
        }

        RootSize = size;
        RootLod = lod;

        _content = new ChannelTree(
            VrageVoxelMicroOctree.Channel.Content,
            RootLod,
            RootSize,
            width,
            height,
            depth,
            outsideContent,
            (sampleLod, x, y, z) => unchecked((ushort)contentProvider(sampleLod, x, y, z)));

        _material = new ChannelTree(
            VrageVoxelMicroOctree.Channel.Material,
            RootLod,
            RootSize,
            width,
            height,
            depth,
            outsideMaterial,
            (sampleLod, x, y, z) => materialProvider(sampleLod, x, y, z));
    }

    public short GetContent(int x, int y, int z) =>
        unchecked((short)_content.GetAtLod(0, x, y, z));

    public ushort GetMaterial(int x, int y, int z) =>
        _material.GetAtLod(0, x, y, z);

    public short GetContentAtLod(int lod, int x, int y, int z) =>
        unchecked((short)_content.GetAtLod(lod, x, y, z));

    public ushort GetMaterialAtLod(int lod, int x, int y, int z) =>
        _material.GetAtLod(lod, x, y, z);

    public bool SetContent(int x, int y, int z, short value)
    {
        ValidateWorldCoordinates(x, y, z);
        return _content.SetAtFineVoxel(x, y, z, unchecked((ushort)value));
    }

    public bool SetMaterial(int x, int y, int z, ushort value)
    {
        ValidateWorldCoordinates(x, y, z);
        return _material.SetAtFineVoxel(x, y, z, value);
    }

    public void ReadContentRange(
        int lod,
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        Span<short> destination)
    {
        int count = ValidateRange(lod, minX, minY, minZ, sizeX, sizeY, sizeZ, destination.Length);
        int index = 0;
        for (int z = 0; z < sizeZ; z++)
        for (int y = 0; y < sizeY; y++)
        for (int x = 0; x < sizeX; x++)
            destination[index++] = unchecked((short)_content.GetAtLod(
                lod, minX + x, minY + y, minZ + z));

        _ = count;
    }

    public void ReadMaterialRange(
        int lod,
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        Span<ushort> destination)
    {
        int count = ValidateRange(lod, minX, minY, minZ, sizeX, sizeY, sizeZ, destination.Length);
        int index = 0;
        for (int z = 0; z < sizeZ; z++)
        for (int y = 0; y < sizeY; y++)
        for (int x = 0; x < sizeX; x++)
            destination[index++] = _material.GetAtLod(
                lod, minX + x, minY + y, minZ + z);

        _ = count;
    }

    public void WriteContentRange(
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        ReadOnlySpan<short> source)
    {
        ValidateWriteRange(minX, minY, minZ, sizeX, sizeY, sizeZ, source.Length);

        int index = 0;
        for (int z = 0; z < sizeZ; z++)
        for (int y = 0; y < sizeY; y++)
        for (int x = 0; x < sizeX; x++)
            _content.SetAtFineVoxel(
                minX + x, minY + y, minZ + z,
                unchecked((ushort)source[index++]));
    }

    public void WriteMaterialRange(
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        ReadOnlySpan<ushort> source)
    {
        ValidateWriteRange(minX, minY, minZ, sizeX, sizeY, sizeZ, source.Length);

        int index = 0;
        for (int z = 0; z < sizeZ; z++)
        for (int y = 0; y < sizeY; y++)
        for (int x = 0; x < sizeX; x++)
            _material.SetAtFineVoxel(
                minX + x, minY + y, minZ + z,
                source[index++]);
    }

    private int ValidateRange(
        int lod,
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        int destinationLength)
    {
        if ((uint)lod > RootLod)
            throw new ArgumentOutOfRangeException(nameof(lod));
        if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX));

        int count = checked(checked(sizeX * sizeY) * sizeZ);
        if (destinationLength < count)
            throw new ArgumentException("Destination range buffer is too small.");

        // Range reads may include a halo outside the root. The channel returns
        // its configured outside value for those samples.
        _ = minX;
        _ = minY;
        _ = minZ;
        return count;
    }

    private void ValidateWriteRange(
        int minX,
        int minY,
        int minZ,
        int sizeX,
        int sizeY,
        int sizeZ,
        int sourceLength)
    {
        if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX));

        int count = checked(checked(sizeX * sizeY) * sizeZ);
        if (sourceLength < count)
            throw new ArgumentException("Source range buffer is too small.");

        if (minX < 0 || minY < 0 || minZ < 0 ||
            (long)minX + sizeX > Width ||
            (long)minY + sizeY > Height ||
            (long)minZ + sizeZ > Depth)
        {
            throw new ArgumentOutOfRangeException(nameof(minX));
        }
    }

    private void ValidateWorldCoordinates(int x, int y, int z)
    {
        if ((uint)x >= (uint)Width ||
            (uint)y >= (uint)Height ||
            (uint)z >= (uint)Depth)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }
    }

    private sealed class ChannelTree
    {
        private readonly VrageVoxelMicroOctree.Channel _channel;
        private readonly int _rootLod;
        private readonly int _rootSize;
        private readonly int _width;
        private readonly int _height;
        private readonly int _depth;
        private readonly ushort _outsideValue;
        private readonly Func<int, int, int, int, ushort> _provider;

        private readonly Dictionary<CellKey, Node> _nodes = new(64);
        private readonly Dictionary<CellKey, VrageVoxelMicroOctree> _microLeaves = new(16);
        private readonly HashSet<CellKey> _providerLeaves = new();

        public int NodeCount => _nodes.Count;
        public int MicroLeafCount => _microLeaves.Count;
        public int ProviderLeafCount => _providerLeaves.Count;

        public long EstimatedBytes
        {
            get
            {
                long bytes = (long)_nodes.Count * 48L +
                    (long)_providerLeaves.Count * 32L;
                foreach (VrageVoxelMicroOctree leaf in _microLeaves.Values)
                    bytes += leaf.EstimatedBytes;
                return bytes;
            }
        }

        public ChannelTree(
            VrageVoxelMicroOctree.Channel channel,
            int rootLod,
            int rootSize,
            int width,
            int height,
            int depth,
            ushort outsideValue,
            Func<int, int, int, int, ushort> provider)
        {
            _channel = channel;
            _rootLod = rootLod;
            _rootSize = rootSize;
            _width = width;
            _height = height;
            _depth = depth;
            _outsideValue = outsideValue;
            _provider = provider;
            _providerLeaves.Add(new CellKey(rootLod, 0, 0, 0));
        }

        public ushort GetAtLod(int lod, int x, int y, int z)
        {
            if ((uint)lod > _rootLod)
                throw new ArgumentOutOfRangeException(nameof(lod));

            int lodSize = _rootSize >> lod;
            if (x < 0 || y < 0 || z < 0 ||
                x >= lodSize || y >= lodSize || z >= lodSize)
            {
                return _outsideValue;
            }

            long fineX = (long)x << lod;
            long fineY = (long)y << lod;
            long fineZ = (long)z << lod;
            if (fineX >= _width || fineY >= _height || fineZ >= _depth)
                return _outsideValue;

            CellKey cell = new(_rootLod, 0, 0, 0);
            while (true)
            {
                if (_providerLeaves.Contains(cell))
                    return ReadProvider(lod, x, y, z);

                if (_microLeaves.TryGetValue(
                        cell, out VrageVoxelMicroOctree? micro) &&
                    micro != null)
                {
                    if (lod > VrageVoxelStorage.LeafLod)
                        throw new InvalidOperationException(
                            "Macro traversal reached a micro leaf above its LOD.");

                    if (lod == VrageVoxelStorage.LeafLod)
                        return micro.GetFilteredValue();

                    int localScale = 1 << (VrageVoxelStorage.LeafLod - lod);
                    int originX = cell.X * localScale;
                    int originY = cell.Y * localScale;
                    int originZ = cell.Z * localScale;
                    return micro.GetValueAtLod(
                        lod,
                        x - originX,
                        y - originY,
                        z - originZ);
                }

                if (!_nodes.TryGetValue(cell, out Node node))
                    throw new InvalidOperationException(
                        "Octree traversal reached a cell with no node or leaf.");

                if (cell.Lod == lod)
                    return Filter(node, cell.Lod);

                int childLod = cell.Lod - 1;
                int bitShift = childLod - lod;
                if (bitShift < 0)
                    throw new InvalidOperationException("Octree LOD traversal underflow.");

                int childX = (x >> bitShift) & 1;
                int childY = (y >> bitShift) & 1;
                int childZ = (z >> bitShift) & 1;
                int childIndex = childX | (childY << 1) | (childZ << 2);
                byte childBit = (byte)(1 << childIndex);

                if (bitShift == 0 || (node.ChildMask & childBit) == 0)
                    return node.GetValue(childIndex);

                cell = new CellKey(
                    childLod,
                    (cell.X << 1) | childX,
                    (cell.Y << 1) | childY,
                    (cell.Z << 1) | childZ);
            }
        }

        public bool SetAtFineVoxel(int x, int y, int z, ushort value)
        {
            if (GetAtLod(0, x, y, z) == value)
                return false;

            SetCell(
                new CellKey(_rootLod, 0, 0, 0),
                x, y, z,
                value,
                _outsideValue,
                out _);

            return true;
        }

        private bool SetCell(
            CellKey cell,
            int x,
            int y,
            int z,
            ushort value,
            ushort inheritedValue,
            out ushort uniformValue)
        {
            if (cell.Lod == VrageVoxelStorage.LeafLod)
            {
                return SetMicroLeaf(
                    cell, x, y, z, value, inheritedValue, out uniformValue);
            }

            if (_providerLeaves.Remove(cell))
                SplitProviderLeaf(cell);

            Node node = _nodes.TryGetValue(cell, out Node existing)
                ? existing
                : Node.Uniform(inheritedValue);

            int childLod = cell.Lod - 1;
            int childX = (x >> childLod) & 1;
            int childY = (y >> childLod) & 1;
            int childZ = (z >> childLod) & 1;
            int childIndex = childX | (childY << 1) | (childZ << 2);
            byte childBit = (byte)(1 << childIndex);
            CellKey childCell = new(
                childLod,
                (cell.X << 1) | childX,
                (cell.Y << 1) | childY,
                (cell.Z << 1) | childZ);

            ushort previousValue = node.GetValue(childIndex);
            if ((node.ChildMask & childBit) == 0 && previousValue == value)
            {
                if (node.TryGetUniformValue(out uniformValue))
                {
                    if (cell.Lod == _rootLod)
                        _nodes[cell] = node;
                    else
                        _nodes.Remove(cell);
                    return true;
                }

                _nodes[cell] = node;
                uniformValue = Filter(node, cell.Lod);
                return false;
            }

            bool childIsUniform = SetCell(
                childCell,
                x, y, z,
                value,
                previousValue,
                out ushort childUniformValue);

            if (childIsUniform)
            {
                node.ChildMask &= (byte)~childBit;
                node.SetValue(childIndex, childUniformValue);
            }
            else
            {
                node.ChildMask |= childBit;
                node.SetValue(childIndex, GetChildSummary(childCell));
            }

            if (node.ChildMask == 0 && node.TryGetUniformValue(out uniformValue))
            {
                if (cell.Lod == _rootLod)
                    _nodes[cell] = node;
                else
                    _nodes.Remove(cell);
                return true;
            }

            _nodes[cell] = node;
            uniformValue = Filter(node, cell.Lod);
            return false;
        }

        private bool SetMicroLeaf(
            CellKey cell,
            int x,
            int y,
            int z,
            ushort value,
            ushort inheritedValue,
            out ushort uniformValue)
        {
            VrageVoxelMicroOctree micro;
            if (_providerLeaves.Remove(cell))
            {
                micro = MaterializeProviderLeaf(cell);
            }
            else if (_microLeaves.TryGetValue(
                         cell, out VrageVoxelMicroOctree? existingMicro) &&
                     existingMicro != null)
            {
                micro = existingMicro;
            }
            else
            {
                micro = new VrageVoxelMicroOctree(_channel, inheritedValue);
            }

            int localX = x - (cell.X << VrageVoxelStorage.LeafLod);
            int localY = y - (cell.Y << VrageVoxelStorage.LeafLod);
            int localZ = z - (cell.Z << VrageVoxelStorage.LeafLod);

            if (_channel == VrageVoxelMicroOctree.Channel.Content)
                micro.SetContent(localX, localY, localZ, unchecked((short)value));
            else
                micro.SetMaterial(localX, localY, localZ, value);

            if (micro.TryGetUniformValue(out uniformValue))
            {
                // The world itself can be exactly one 16^3 leaf. Keep its
                // one-node micro tree as the root representation; there is
                // no parent node in which to store a folded constant.
                if (cell.Lod == _rootLod)
                {
                    _microLeaves[cell] = micro;
                    return false;
                }

                _microLeaves.Remove(cell);
                return true;
            }

            _microLeaves[cell] = micro;
            uniformValue = micro.GetFilteredValue();
            return false;
        }

        private VrageVoxelMicroOctree MaterializeProviderLeaf(CellKey cell)
        {
            ushort[] buffer = ArrayPool<ushort>.Shared.Rent(VrageVoxelMicroOctree.ValueCount);
            try
            {
                int originX = cell.X << VrageVoxelStorage.LeafLod;
                int originY = cell.Y << VrageVoxelStorage.LeafLod;
                int originZ = cell.Z << VrageVoxelStorage.LeafLod;

                for (int z = 0; z < VrageVoxelMicroOctree.Side; z++)
                for (int y = 0; y < VrageVoxelMicroOctree.Side; y++)
                for (int x = 0; x < VrageVoxelMicroOctree.Side; x++)
                {
                    int index = x + y * VrageVoxelMicroOctree.Side +
                        z * VrageVoxelMicroOctree.Side * VrageVoxelMicroOctree.Side;
                    buffer[index] = ReadProvider(
                        0, originX + x, originY + y, originZ + z);
                }

                VrageVoxelMicroOctree micro = new(
                    _channel,
                    buffer[0]);
                micro.Fill(buffer.AsSpan(0, VrageVoxelMicroOctree.ValueCount));
                return micro;
            }
            finally
            {
                ArrayPool<ushort>.Shared.Return(buffer, clearArray: false);
            }
        }

        private ushort ReadProvider(int lod, int x, int y, int z)
        {
            if (x < 0 || y < 0 || z < 0)
                return _outsideValue;

            long sampleX = (long)x << lod;
            long sampleY = (long)y << lod;
            long sampleZ = (long)z << lod;
            if (sampleX >= _width || sampleY >= _height || sampleZ >= _depth)
                return _outsideValue;

            return _provider(lod, x, y, z);
        }

        private void SplitProviderLeaf(CellKey cell)
        {
            if (cell.Lod <= VrageVoxelStorage.LeafLod)
                throw new InvalidOperationException("A micro leaf cannot be split as a macro provider.");

            Node node = Node.Uniform(_outsideValue);
            int childLod = cell.Lod - 1;

            for (int i = 0; i < 8; i++)
            {
                int childX = i & 1;
                int childY = (i >> 1) & 1;
                int childZ = (i >> 2) & 1;
                CellKey child = new(
                    childLod,
                    (cell.X << 1) | childX,
                    (cell.Y << 1) | childY,
                    (cell.Z << 1) | childZ);

                _providerLeaves.Add(child);
                node.ChildMask |= (byte)(1 << i);
                node.SetValue(i, ReadProvider(childLod, child.X, child.Y, child.Z));
            }

            _nodes[cell] = node;
        }

        private ushort GetChildSummary(CellKey child)
        {
            if (_providerLeaves.Contains(child))
                return ReadProvider(child.Lod, child.X, child.Y, child.Z);

            if (_microLeaves.TryGetValue(child, out VrageVoxelMicroOctree? micro) &&
                micro != null)
            {
                return micro.GetFilteredValue();
            }

            if (_nodes.TryGetValue(child, out Node node))
                return Filter(node, child.Lod);

            throw new InvalidOperationException(
                "Octree child summary requested for a missing child.");
        }

        private ushort Filter(Node node, int lod)
        {
            if (_channel == VrageVoxelMicroOctree.Channel.Content)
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

            ushort bestMaterial = 0;
            int bestCount = 0;
            for (int i = 0; i < 8; i++)
            {
                ushort candidate = node.GetValue(i);
                if (candidate == 0)
                    continue;

                int count = 0;
                for (int j = 0; j < 8; j++)
                    if (node.GetValue(j) == candidate)
                        count++;

                if (count > bestCount)
                {
                    bestCount = count;
                    bestMaterial = candidate;
                }
            }

            return bestMaterial;
        }

        private readonly record struct CellKey(int Lod, int X, int Y, int Z);

        private struct Node
        {
            public byte ChildMask;
            private ulong _valuesLow;
            private ulong _valuesHigh;

            public ushort GetValue(int index)
            {
                int shift = (index & 3) << 4;
                ulong packed = index < 4 ? _valuesLow : _valuesHigh;
                return (ushort)(packed >> shift);
            }

            public void SetValue(int index, ushort value)
            {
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
}
