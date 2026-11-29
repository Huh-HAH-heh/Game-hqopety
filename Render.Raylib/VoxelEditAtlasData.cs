using System;
using System.Buffers;
using System.Buffers.Binary;
using Core.Map;

namespace RimClone.Render.Raylib;

/// <summary>
/// CPU snapshot of sparse voxel edit bricks packed for the F10 raymarch atlas.
/// The payload texture stores signed density and material IDs; a separate byte
/// stores the explicit presence bits so zero-valued overrides remain distinct
/// from an absent override.
/// </summary>
internal sealed class VoxelEditAtlasData
{
    public const int MaximumChunks = 3072;
    public const int AtlasColumns = 64;
    public const int TexelsPerChunkAxis = 64;
    public const int LookupWidthLimit = 256;

    internal readonly byte[] DataPixels;
    internal readonly byte[] PresencePixels;
    internal readonly byte[] LookupKeyPixels;
    internal readonly byte[] LookupSlotPixels;

    public int ChunkCount { get; }
    public int AtlasWidth { get; }
    public int AtlasHeight { get; }
    public int LookupCapacity { get; }
    public int LookupWidth { get; }
    public int LookupHeight { get; }
    public int MaximumLookupProbes { get; }
    public long SourceVersion { get; }

    private readonly int _chunkCountX;
    private readonly int _chunkCountY;
    private readonly int _chunkCountZ;
    private readonly int _voxelWidth;
    private readonly int _voxelHeight;
    private readonly int _voxelDepth;

    private VoxelEditAtlasData(
        byte[] dataPixels,
        byte[] presencePixels,
        byte[] lookupKeyPixels,
        byte[] lookupSlotPixels,
        int chunkCount,
        int atlasHeight,
        int lookupCapacity,
        int lookupWidth,
        int lookupHeight,
        int maximumLookupProbes,
        long sourceVersion,
        int chunkCountX,
        int chunkCountY,
        int chunkCountZ,
        int voxelWidth,
        int voxelHeight,
        int voxelDepth)
    {
        DataPixels = dataPixels;
        PresencePixels = presencePixels;
        LookupKeyPixels = lookupKeyPixels;
        LookupSlotPixels = lookupSlotPixels;
        ChunkCount = chunkCount;
        AtlasWidth = AtlasColumns * TexelsPerChunkAxis;
        AtlasHeight = atlasHeight;
        LookupCapacity = lookupCapacity;
        LookupWidth = lookupWidth;
        LookupHeight = lookupHeight;
        MaximumLookupProbes = maximumLookupProbes;
        SourceVersion = sourceVersion;
        _chunkCountX = chunkCountX;
        _chunkCountY = chunkCountY;
        _chunkCountZ = chunkCountZ;
        _voxelWidth = voxelWidth;
        _voxelHeight = voxelHeight;
        _voxelDepth = voxelDepth;
    }

    public static VoxelEditAtlasData Build(SparseVoxelField field)
    {
        ArgumentNullException.ThrowIfNull(field);

        long sourceVersion = field.Version;
        int storageCount = field.EditedChunkStorageCount;
        SparseVoxelField.ChunkCoordinate[] coordinates =
            ArrayPool<SparseVoxelField.ChunkCoordinate>.Shared.Rent(
                Math.Max(1, storageCount));

        short[] densityValues =
            ArrayPool<short>.Shared.Rent(SparseVoxelField.ChunkVoxelCount);
        ulong[] densityMask =
            ArrayPool<ulong>.Shared.Rent(SparseVoxelField.ChunkMaskWordCount);
        ushort[] materialValues =
            ArrayPool<ushort>.Shared.Rent(SparseVoxelField.ChunkVoxelCount);
        ulong[] materialMask =
            ArrayPool<ulong>.Shared.Rent(SparseVoxelField.ChunkMaskWordCount);

        try
        {
            int chunkCount = field.CopyEditedChunkCoordinates(
                coordinates.AsSpan(0, Math.Max(1, storageCount)));

            if (chunkCount > MaximumChunks)
            {
                throw new InvalidOperationException(
                    $"F10 edit atlas supports at most {MaximumChunks} non-empty edit chunks; " +
                    $"the field currently contains {chunkCount}.");
            }

            if (field.Version != sourceVersion)
                throw new InvalidOperationException("Voxel edits changed while the edit atlas snapshot was being enumerated.");

            int chunkCountX = DivideRoundUp(field.Width, SparseVoxelField.ChunkSize);
            int chunkCountY = DivideRoundUp(field.Height, SparseVoxelField.ChunkSize);
            int chunkCountZ = DivideRoundUp(field.Depth, SparseVoxelField.ChunkSize);

            if (chunkCount == 0)
            {
                return new VoxelEditAtlasData(
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    0, 0, 1, 1, 1, 1,
                    sourceVersion,
                    chunkCountX, chunkCountY, chunkCountZ,
                    field.Width, field.Height, field.Depth);
            }

            int atlasRows = (chunkCount + AtlasColumns - 1) / AtlasColumns;
            int atlasWidth = AtlasColumns * TexelsPerChunkAxis;
            int atlasHeight = atlasRows * TexelsPerChunkAxis;
            int texelCount = checked(atlasWidth * atlasHeight);

            byte[] dataPixels = new byte[checked(texelCount * 4)];
            byte[] presencePixels = new byte[texelCount];

            int lookupCapacity = NextPowerOfTwo(Math.Max(2, chunkCount * 2));
            int lookupWidth = Math.Min(LookupWidthLimit, lookupCapacity);
            int lookupHeight = lookupCapacity / lookupWidth;
            byte[] lookupKeys = new byte[checked(lookupCapacity * 4)];
            byte[] lookupSlots = new byte[checked(lookupCapacity * 2)];

            int maximumProbe = 1;

            for (int slot = 0; slot < chunkCount; slot++)
            {
                SparseVoxelField.ChunkCoordinate coordinate = coordinates[slot];
                uint key = PackChunkKey(
                    coordinate,
                    chunkCountX,
                    chunkCountY,
                    chunkCountZ);

                int hash = (int)(Hash(key) & (uint)(lookupCapacity - 1));
                int probe = 0;
                while (ReadUInt32(lookupKeys, hash) != 0)
                {
                    hash = (hash + 1) & (lookupCapacity - 1);
                    probe++;
                    if (probe >= lookupCapacity)
                        throw new InvalidOperationException("Edit atlas hash table is full.");
                }

                WriteUInt32(lookupKeys, hash, key);
                WriteUInt16(lookupSlots, hash, checked((ushort)slot));
                maximumProbe = Math.Max(maximumProbe, probe + 1);

                bool copied = field.TryCopyEditedChunkData(
                    coordinate,
                    densityValues.AsSpan(0, SparseVoxelField.ChunkVoxelCount),
                    densityMask.AsSpan(0, SparseVoxelField.ChunkMaskWordCount),
                    materialValues.AsSpan(0, SparseVoxelField.ChunkVoxelCount),
                    materialMask.AsSpan(0, SparseVoxelField.ChunkMaskWordCount),
                    out int densityCount,
                    out int materialCount);

                if (!copied || (densityCount == 0 && materialCount == 0))
                    throw new InvalidOperationException("An edit brick changed while its atlas data was being copied.");

                int tileX = slot % AtlasColumns;
                int tileY = slot / AtlasColumns;
                int tileBaseX = tileX * TexelsPerChunkAxis;
                int tileBaseY = tileY * TexelsPerChunkAxis;

                for (int index = 0; index < SparseVoxelField.ChunkVoxelCount; index++)
                {
                    int localX = index & 63;
                    int localY = index >> 6;
                    int atlasIndex =
                        (tileBaseY + localY) * atlasWidth +
                        tileBaseX + localX;
                    int dataOffset = atlasIndex * 4;

                    ushort densityBits = unchecked((ushort)densityValues[index]);
                    ushort materialId = materialValues[index];
                    dataPixels[dataOffset] = (byte)densityBits;
                    dataPixels[dataOffset + 1] = (byte)(densityBits >> 8);
                    dataPixels[dataOffset + 2] = (byte)materialId;
                    dataPixels[dataOffset + 3] = (byte)(materialId >> 8);

                    ulong bit = 1UL << (index & 63);
                    byte flags = 0;
                    if ((densityMask[index >> 6] & bit) != 0)
                        flags |= 1;
                    if ((materialMask[index >> 6] & bit) != 0)
                        flags |= 2;
                    presencePixels[atlasIndex] = flags;
                }
            }

            if (field.Version != sourceVersion)
                throw new InvalidOperationException("Voxel edits changed while the edit atlas snapshot was being packed.");

            maximumProbe = MeasureMaximumProbeRun(lookupKeys, lookupCapacity);
            return new VoxelEditAtlasData(
                dataPixels,
                presencePixels,
                lookupKeys,
                lookupSlots,
                chunkCount,
                atlasHeight,
                lookupCapacity,
                lookupWidth,
                lookupHeight,
                maximumProbe,
                sourceVersion,
                chunkCountX,
                chunkCountY,
                chunkCountZ,
                field.Width,
                field.Height,
                field.Depth);
        }
        finally
        {
            ArrayPool<SparseVoxelField.ChunkCoordinate>.Shared.Return(coordinates, clearArray: false);
            ArrayPool<short>.Shared.Return(densityValues, clearArray: false);
            ArrayPool<ulong>.Shared.Return(densityMask, clearArray: false);
            ArrayPool<ushort>.Shared.Return(materialValues, clearArray: false);
            ArrayPool<ulong>.Shared.Return(materialMask, clearArray: false);
        }
    }

    public bool TryGetSlot(
        SparseVoxelField.ChunkCoordinate coordinate,
        out ushort slot)
    {
        if ((uint)coordinate.X >= (uint)_chunkCountX ||
            (uint)coordinate.Y >= (uint)_chunkCountY ||
            (uint)coordinate.Z >= (uint)_chunkCountZ ||
            ChunkCount == 0)
        {
            slot = 0;
            return false;
        }

        uint key = PackChunkKey(
            coordinate,
            _chunkCountX,
            _chunkCountY,
            _chunkCountZ);
        int index = (int)(Hash(key) & (uint)(LookupCapacity - 1));

        for (int probe = 0; probe < MaximumLookupProbes; probe++)
        {
            uint storedKey = ReadUInt32(LookupKeyPixels, index);
            if (storedKey == 0)
                break;

            if (storedKey == key)
            {
                slot = ReadUInt16(LookupSlotPixels, index);
                return slot < ChunkCount;
            }

            index = (index + 1) & (LookupCapacity - 1);
        }

        slot = 0;
        return false;
    }

    public bool TryGetDensity(int x, int y, int z, out short density)
    {
        if (!TryGetAtlasTexel(x, y, z, out int texel))
        {
            density = 0;
            return false;
        }

        if ((PresencePixels[texel] & 1) == 0)
        {
            density = 0;
            return false;
        }

        int offset = texel * 4;
        ushort bits = (ushort)(DataPixels[offset] | (DataPixels[offset + 1] << 8));
        density = unchecked((short)bits);
        return true;
    }

    public bool TryGetMaterial(int x, int y, int z, out ushort materialId)
    {
        if (!TryGetAtlasTexel(x, y, z, out int texel))
        {
            materialId = 0;
            return false;
        }

        if ((PresencePixels[texel] & 2) == 0)
        {
            materialId = 0;
            return false;
        }

        int offset = texel * 4;
        materialId = (ushort)(DataPixels[offset + 2] | (DataPixels[offset + 3] << 8));
        return true;
    }

    private bool TryGetAtlasTexel(int x, int y, int z, out int texel)
    {
        if ((uint)x >= (uint)_voxelWidth ||
            (uint)y >= (uint)_voxelHeight ||
            (uint)z >= (uint)_voxelDepth)
        {
            texel = 0;
            return false;
        }

        SparseVoxelField.ChunkCoordinate coordinate = new(
            x / SparseVoxelField.ChunkSize,
            y / SparseVoxelField.ChunkSize,
            z / SparseVoxelField.ChunkSize);
        if (!TryGetSlot(coordinate, out ushort slot))
        {
            texel = 0;
            return false;
        }

        int localIndex =
            (x & 15) +
            ((y & 15) << 4) +
            ((z & 15) << 8);
        int tileX = slot % AtlasColumns;
        int tileY = slot / AtlasColumns;
        int pixelX = tileX * TexelsPerChunkAxis + (localIndex & 63);
        int pixelY = tileY * TexelsPerChunkAxis + (localIndex >> 6);
        texel = pixelY * AtlasWidth + pixelX;
        return true;
    }

    private static int MeasureMaximumProbeRun(byte[] keys, int capacity)
    {
        int maximumRun = 0;
        int run = 0;
        for (int i = 0; i < capacity * 2; i++)
        {
            if (ReadUInt32(keys, i & (capacity - 1)) != 0)
            {
                run++;
                maximumRun = Math.Max(maximumRun, run);
            }
            else
            {
                run = 0;
            }
        }

        return Math.Min(capacity, maximumRun + 1);
    }

    private static uint PackChunkKey(
        SparseVoxelField.ChunkCoordinate coordinate,
        int chunksX,
        int chunksY,
        int chunksZ)
    {
        if ((uint)coordinate.X >= (uint)chunksX ||
            (uint)coordinate.Y >= (uint)chunksY ||
            (uint)coordinate.Z >= (uint)chunksZ)
        {
            throw new ArgumentOutOfRangeException(nameof(coordinate));
        }

        ulong key =
            1UL +
            (uint)coordinate.X +
            (ulong)(uint)coordinate.Z * (uint)chunksX +
            (ulong)(uint)coordinate.Y * (uint)chunksX * (uint)chunksZ;
        if (key > uint.MaxValue)
            throw new InvalidOperationException("Voxel edit chunk coordinates exceed the 32-bit lookup key.");
        return (uint)key;
    }

    private static uint Hash(uint value)
    {
        value ^= value >> 16;
        value *= 0x7FEB352Du;
        value ^= value >> 15;
        value *= 0x846CA68Bu;
        value ^= value >> 16;
        return value;
    }

    private static int NextPowerOfTwo(int value)
    {
        if (value <= 1)
            return 1;
        return 1 << (32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(value - 1)));
    }

    private static int DivideRoundUp(int value, int divisor) =>
        (value + divisor - 1) / divisor;

    private static uint ReadUInt32(byte[] source, int index) =>
        BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(index * 4, 4));

    private static ushort ReadUInt16(byte[] source, int index) =>
        BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(index * 2, 2));

    private static void WriteUInt32(byte[] destination, int index, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(destination.AsSpan(index * 4, 4), value);

    private static void WriteUInt16(byte[] destination, int index, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(destination.AsSpan(index * 2, 2), value);
}
