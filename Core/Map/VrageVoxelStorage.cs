using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;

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


    /// <summary>
    /// Saves only the materialized octree state. Provider leaves are saved as
    /// leaf markers; their actual voxel data remains owned by the procedural
    /// provider supplied to ReadFrom.
    /// </summary>
    public void WriteTo(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.Write((byte)1);
        writer.Write(Width);
        writer.Write(Height);
        writer.Write(Depth);
        writer.Write(_outsideContent);
        writer.Write(_outsideMaterial);
        writer.Write(RootSize);
        writer.Write(RootLod);

        _content.WriteTo(writer);
        _material.WriteTo(writer);
    }

    public static VrageVoxelStorage ReadFrom(
        BinaryReader reader,
        ContentProvider contentProvider,
        MaterialProvider materialProvider)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(contentProvider);
        ArgumentNullException.ThrowIfNull(materialProvider);

        byte version = reader.ReadByte();
        if (version != 1)
            throw new InvalidDataException("Unsupported VRAGE voxel storage version.");

        int width = reader.ReadInt32();
        int height = reader.ReadInt32();
        int depth = reader.ReadInt32();
        short outsideContent = reader.ReadInt16();
        ushort outsideMaterial = reader.ReadUInt16();
        int expectedRootSize = reader.ReadInt32();
        int expectedRootLod = reader.ReadInt32();

        VrageVoxelStorage storage = new(
            width,
            height,
            depth,
            contentProvider,
            materialProvider,
            outsideContent,
            outsideMaterial);

        if (storage.RootSize != expectedRootSize ||
            storage.RootLod != expectedRootLod)
        {
            throw new InvalidDataException(
                "Serialized VRAGE voxel storage root does not match its dimensions.");
        }

        storage._content.ReadFrom(reader);
        storage._material.ReadFrom(reader);
        return storage;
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

    public bool ResetContentLeafToProvider(int leafX, int leafY, int leafZ) =>
        _content.ResetLeafToProvider(leafX, leafY, leafZ);

    public bool ResetMaterialLeafToProvider(int leafX, int leafY, int leafZ) =>
        _material.ResetLeafToProvider(leafX, leafY, leafZ);

    public void ResetAllToProvider()
    {
        _content.ResetAllToProvider();
        _material.ResetAllToProvider();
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


        public void WriteTo(BinaryWriter writer)
        {
            List<CellKey> nodeKeys = new(_nodes.Keys);
            nodeKeys.Sort(CompareCells);
            writer.Write(nodeKeys.Count);
            foreach (CellKey key in nodeKeys)
            {
                Node node = _nodes[key];
                WriteCell(writer, key);
                writer.Write(node.ChildMask);
                for (int i = 0; i < 8; i++)
                    writer.Write(node.GetValue(i));
            }

            List<CellKey> providerKeys = new(_providerLeaves);
            providerKeys.Sort(CompareCells);
            writer.Write(providerKeys.Count);
            foreach (CellKey key in providerKeys)
                WriteCell(writer, key);

            List<CellKey> microKeys = new(_microLeaves.Keys);
            microKeys.Sort(CompareCells);
            writer.Write(microKeys.Count);
            foreach (CellKey key in microKeys)
            {
                WriteCell(writer, key);
                _microLeaves[key].WriteTo(writer);
            }
        }

        public void ReadFrom(BinaryReader reader)
        {
            _nodes.Clear();
            _providerLeaves.Clear();
            _microLeaves.Clear();

            int maxNodes = GetMaximumMacroNodeCount();
            int nodeCount = ReadCount(reader, maxNodes, "macro node");
            for (int i = 0; i < nodeCount; i++)
            {
                CellKey key = ReadCell(reader);
                ValidateCell(key, minimumLod: VrageVoxelStorage.LeafLod + 1);
                Node node = new() { ChildMask = reader.ReadByte() };
                for (int child = 0; child < 8; child++)
                    node.SetValue(child, reader.ReadUInt16());

                if (!_nodes.TryAdd(key, node))
                    throw new InvalidDataException("Duplicate VRAGE macro node.");
            }

            int leafCapacity = GetMaximumLeafCount();
            int providerCount = ReadCount(reader, leafCapacity, "provider leaf");
            for (int i = 0; i < providerCount; i++)
            {
                CellKey key = ReadCell(reader);
                ValidateCell(key, minimumLod: VrageVoxelStorage.LeafLod);
                if (!_providerLeaves.Add(key))
                    throw new InvalidDataException("Duplicate VRAGE provider leaf.");
            }

            int microCount = ReadCount(reader, leafCapacity, "micro leaf");
            for (int i = 0; i < microCount; i++)
            {
                CellKey key = ReadCell(reader);
                ValidateCell(key, minimumLod: VrageVoxelStorage.LeafLod);
                if (key.Lod != VrageVoxelStorage.LeafLod)
                    throw new InvalidDataException("VRAGE micro leaves must be exactly 16^3.");

                VrageVoxelMicroOctree micro = VrageVoxelMicroOctree.ReadFrom(reader);
                if (micro.DataChannel != _channel ||
                    !_microLeaves.TryAdd(key, micro))
                {
                    throw new InvalidDataException(
                        "Invalid or duplicate VRAGE micro-octree leaf.");
                }
            }

            ValidateTree();
        }

        private void ValidateTree()
        {
            HashSet<CellKey> representedCells = new(
                _nodes.Count + _providerLeaves.Count + _microLeaves.Count);

            foreach (CellKey key in _nodes.Keys)
                if (!representedCells.Add(key))
                    throw new InvalidDataException("Duplicate VRAGE octree cell representation.");

            foreach (CellKey key in _providerLeaves)
                if (!representedCells.Add(key))
                    throw new InvalidDataException("Duplicate VRAGE octree cell representation.");

            foreach (CellKey key in _microLeaves.Keys)
                if (!representedCells.Add(key))
                    throw new InvalidDataException("Duplicate VRAGE octree cell representation.");

            CellKey root = new(_rootLod, 0, 0, 0);
            int rootRepresentations =
                (_nodes.ContainsKey(root) ? 1 : 0) +
                (_providerLeaves.Contains(root) ? 1 : 0) +
                (_microLeaves.ContainsKey(root) ? 1 : 0);

            if (rootRepresentations != 1)
                throw new InvalidDataException("VRAGE octree must have exactly one root representation.");

            if (_rootLod == VrageVoxelStorage.LeafLod &&
                (_nodes.Count != 0 ||
                 (_providerLeaves.Count + _microLeaves.Count != 1)))
            {
                throw new InvalidDataException("Invalid single-leaf VRAGE storage.");
            }

            foreach (KeyValuePair<CellKey, Node> pair in _nodes)
            {
                CellKey key = pair.Key;
                Node node = pair.Value;

                if (key.Lod < _rootLod &&
                    node.ChildMask == 0 &&
                    node.TryGetUniformValue(out _))
                {
                    throw new InvalidDataException(
                        "Uniform non-root VRAGE macro nodes must be collapsed.");
                }

                for (int childIndex = 0; childIndex < 8; childIndex++)
                {
                    byte bit = (byte)(1 << childIndex);
                    if ((node.ChildMask & bit) == 0)
                        continue;

                    CellKey child = GetChildCell(key, childIndex);
                    ushort childSummary = GetExplicitChildSummary(child);
                    if (node.GetValue(childIndex) != childSummary)
                    {
                        throw new InvalidDataException(
                            "VRAGE macro child summary does not match its child.");
                    }
                }
            }

            foreach (CellKey key in _providerLeaves)
                ValidateParentLink(key);

            foreach (KeyValuePair<CellKey, VrageVoxelMicroOctree> pair in _microLeaves)
            {
                ValidateParentLink(pair.Key);
                if (pair.Key.Lod < _rootLod &&
                    pair.Value.TryGetUniformValue(out _))
                {
                    throw new InvalidDataException(
                        "Uniform non-root VRAGE micro leaves must be folded into their parent.");
                }
            }

            foreach (CellKey key in _nodes.Keys)
                ValidateParentLink(key);

            if (_rootLod > VrageVoxelStorage.LeafLod &&
                !_nodes.ContainsKey(root) &&
                !_providerLeaves.Contains(root))
            {
                throw new InvalidDataException("VRAGE macro root is missing.");
            }
        }

        private void ValidateParentLink(CellKey child)
        {
            if (child == new CellKey(_rootLod, 0, 0, 0))
                return;

            CellKey parent = new(
                child.Lod + 1,
                child.X >> 1,
                child.Y >> 1,
                child.Z >> 1);
            if (!_nodes.TryGetValue(parent, out Node node))
                throw new InvalidDataException("VRAGE octree child has no parent node.");

            int childIndex =
                (child.X & 1) |
                ((child.Y & 1) << 1) |
                ((child.Z & 1) << 2);
            if ((node.ChildMask & (1 << childIndex)) == 0)
                throw new InvalidDataException("VRAGE octree parent does not mark its child as present.");
        }

        private ushort GetExplicitChildSummary(CellKey child)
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

            throw new InvalidDataException("VRAGE macro node references a missing child.");
        }

        private int GetMaximumMacroNodeCount()
        {
            long count = 0;
            long levelCount = 1;
            for (int lod = _rootLod; lod > VrageVoxelStorage.LeafLod; lod--)
            {
                count += levelCount;
                levelCount *= 8;
                if (count > int.MaxValue)
                    return int.MaxValue;
            }

            return (int)count;
        }

        private int GetMaximumLeafCount()
        {
            long count = 1;
            for (int lod = _rootLod; lod > VrageVoxelStorage.LeafLod; lod--)
            {
                count *= 8;
                if (count > int.MaxValue)
                    return int.MaxValue;
            }

            return (int)count;
        }

        private void ValidateCell(CellKey key, int minimumLod)
        {
            if (key.Lod < minimumLod || key.Lod > _rootLod)
                throw new InvalidDataException("VRAGE octree cell has an invalid LOD.");

            int coordinateLimit = 1 << (_rootLod - key.Lod);
            if ((uint)key.X >= (uint)coordinateLimit ||
                (uint)key.Y >= (uint)coordinateLimit ||
                (uint)key.Z >= (uint)coordinateLimit)
            {
                throw new InvalidDataException("VRAGE octree cell is outside the root bounds.");
            }
        }

        private static int ReadCount(BinaryReader reader, int maximum, string kind)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum)
                throw new InvalidDataException($"Invalid VRAGE {kind} count.");
            return count;
        }

        private static void WriteCell(BinaryWriter writer, CellKey key)
        {
            writer.Write(key.Lod);
            writer.Write(key.X);
            writer.Write(key.Y);
            writer.Write(key.Z);
        }

        private static CellKey ReadCell(BinaryReader reader) =>
            new(
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32());

        private static CellKey GetChildCell(CellKey parent, int childIndex) =>
            new(
                parent.Lod - 1,
                (parent.X << 1) | (childIndex & 1),
                (parent.Y << 1) | ((childIndex >> 1) & 1),
                (parent.Z << 1) | ((childIndex >> 2) & 1));

        private static int CompareCells(CellKey a, CellKey b)
        {
            int result = a.Lod.CompareTo(b.Lod);
            if (result != 0) return result;
            result = a.Z.CompareTo(b.Z);
            if (result != 0) return result;
            result = a.Y.CompareTo(b.Y);
            return result != 0 ? result : a.X.CompareTo(b.X);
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

        public bool ResetLeafToProvider(int leafX, int leafY, int leafZ)
        {
            int leafCount = _rootSize >> VrageVoxelStorage.LeafLod;
            if ((uint)leafX >= (uint)leafCount ||
                (uint)leafY >= (uint)leafCount ||
                (uint)leafZ >= (uint)leafCount ||
                (long)leafX * VrageVoxelStorage.LeafSize >= _width ||
                (long)leafY * VrageVoxelStorage.LeafSize >= _height ||
                (long)leafZ * VrageVoxelStorage.LeafSize >= _depth)
            {
                throw new ArgumentOutOfRangeException(nameof(leafX));
            }

            CellKey root = new(_rootLod, 0, 0, 0);
            CellKey leaf = new(
                VrageVoxelStorage.LeafLod, leafX, leafY, leafZ);

            if (IsCoveredByProviderLeaf(root, leaf))
                return false;

            ResetCellToProvider(root, leaf, _outsideValue, out _);
            return true;
        }

        public void ResetAllToProvider()
        {
            _nodes.Clear();
            _microLeaves.Clear();
            _providerLeaves.Clear();
            _providerLeaves.Add(new CellKey(_rootLod, 0, 0, 0));
        }

        private bool IsCoveredByProviderLeaf(CellKey root, CellKey targetLeaf)
        {
            CellKey cell = root;
            while (true)
            {
                if (_providerLeaves.Contains(cell))
                    return true;

                if (cell.Lod == VrageVoxelStorage.LeafLod)
                    return false;

                int childLod = cell.Lod - 1;
                int shift = childLod - VrageVoxelStorage.LeafLod;
                int childX = (targetLeaf.X >> shift) & 1;
                int childY = (targetLeaf.Y >> shift) & 1;
                int childZ = (targetLeaf.Z >> shift) & 1;

                cell = new CellKey(
                    childLod,
                    (cell.X << 1) | childX,
                    (cell.Y << 1) | childY,
                    (cell.Z << 1) | childZ);
            }
        }

        private void ResetCellToProvider(
            CellKey cell,
            CellKey targetLeaf,
            ushort inheritedValue,
            out ushort summary)
        {
            if (cell.Lod == VrageVoxelStorage.LeafLod)
            {
                _microLeaves.Remove(cell);
                _providerLeaves.Add(cell);
                summary = ReadProvider(cell.Lod, cell.X, cell.Y, cell.Z);
                return;
            }

            if (_providerLeaves.Remove(cell))
                SplitProviderLeaf(cell);

            Node node = _nodes.TryGetValue(cell, out Node existing)
                ? existing
                : Node.Uniform(inheritedValue);

            int childLod = cell.Lod - 1;
            int shift = childLod - VrageVoxelStorage.LeafLod;
            int childX = (targetLeaf.X >> shift) & 1;
            int childY = (targetLeaf.Y >> shift) & 1;
            int childZ = (targetLeaf.Z >> shift) & 1;
            int childIndex = childX | (childY << 1) | (childZ << 2);

            CellKey child = new(
                childLod,
                (cell.X << 1) | childX,
                (cell.Y << 1) | childY,
                (cell.Z << 1) | childZ);

            ushort previousValue = node.GetValue(childIndex);
            ResetCellToProvider(child, targetLeaf, previousValue, out ushort childSummary);

            node.ChildMask |= (byte)(1 << childIndex);
            node.SetValue(childIndex, childSummary);

            if (node.ChildMask == byte.MaxValue &&
                AreAllChildrenProviderLeaves(cell))
            {
                RemoveProviderChildren(cell);
                _nodes.Remove(cell);
                _providerLeaves.Add(cell);
                summary = ReadProvider(cell.Lod, cell.X, cell.Y, cell.Z);
                return;
            }

            _nodes[cell] = node;
            summary = Filter(node, cell.Lod);
        }

        private bool AreAllChildrenProviderLeaves(CellKey parent)
        {
            for (int childIndex = 0; childIndex < 8; childIndex++)
            {
                CellKey child = GetChildCell(parent, childIndex);
                if (!_providerLeaves.Contains(child) ||
                    _nodes.ContainsKey(child) ||
                    _microLeaves.ContainsKey(child))
                {
                    return false;
                }
            }

            return true;
        }

        private void RemoveProviderChildren(CellKey parent)
        {
            for (int childIndex = 0; childIndex < 8; childIndex++)
                _providerLeaves.Remove(GetChildCell(parent, childIndex));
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
