using System.Numerics;
using Core.Map;

namespace RimClone.Experiments.TerrainStorage;

/// <summary>
/// Isolated prototype: region-local paged addressing + flat brick-record pool.
/// It is deliberately not wired into WorldMap or the active renderer.
/// </summary>
internal sealed class RegionBrickStore
{
    private const int DirectoryTileSize = 8;
    private const float DensityScale = SparseVoxelField.DensityScale;

    private struct RegionDirectory
    {
        public int[]? PageTableIds;
    }

    private struct BrickRecord
    {
        public int DensityCount;
        public int MaterialCount;
        public ushort[]? DensityIndex16;
        public int[]? DensityIndex32;
        public short[]? DensityValues;
        public short[]? DenseDensity;
        public ulong[]? DenseDensityMask;
        public ushort[]? MaterialIndex16;
        public int[]? MaterialIndex32;
        public ushort[]? MaterialValues;
        public ushort[]? DenseMaterials;
        public ulong[]? DenseMaterialMask;
    }

    private readonly int _width;
    private readonly int _height;
    private readonly int _depth;
    private readonly int _brickSize;
    private readonly int _brickVolume;
    private readonly int _regionSpanSamples;
    private readonly int _regionCountX;
    private readonly int _regionCountZ;
    private readonly int _bricksPerRegionX;
    private readonly int _bricksPerRegionY;
    private readonly int _bricksPerRegionZ;
    private readonly int _pageGridX;
    private readonly int _pageGridY;
    private readonly int _pageGridZ;
    private readonly Func<int, int, int, float> _baseDensity;
    private readonly Func<int, int, int, ushort> _baseMaterial;

    private RegionDirectory[] _regions;
    private readonly List<int[]> _pageTables = new();
    private BrickRecord[] _bricks = new BrickRecord[16];
    private int _brickCount;

    public int BrickSize => _brickSize;
    public int BrickCount => _brickCount;
    public int RegionCountX => _regionCountX;
    public int RegionCountZ => _regionCountZ;
    public int AllocatedDirectoryPageCount => _pageTables.Count;
    public int AllocatedRegionDirectoryCount =>
        _regions.Count(static region => region.PageTableIds != null);
    public int DenseDensityBrickCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _brickCount; i++)
                if (_bricks[i].DenseDensity != null) count++;
            return count;
        }
    }
    public int DenseMaterialBrickCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _brickCount; i++)
                if (_bricks[i].DenseMaterials != null) count++;
            return count;
        }
    }

    // Includes backing-array capacities and page-directory arrays; excludes CLR object
    // headers, List spare capacity and the delegate/owner objects. The baseline exposes
    // a similarly payload-oriented estimate, so this is a comparative estimate only.
    public long EstimatedStorageBytes
    {
        get
        {
            long bytes = (long)_regions.Length * IntPtr.Size;
            foreach (RegionDirectory region in _regions)
                if (region.PageTableIds != null)
                    bytes += (long)region.PageTableIds.Length * sizeof(int);

            bytes += (long)_pageTables.Count * DirectoryTileSize * DirectoryTileSize *
                DirectoryTileSize * sizeof(int);
            bytes += (long)_bricks.Length * BrickHeaderEstimateBytes;
            for (int i = 0; i < _brickCount; i++)
            {
                ref BrickRecord brick = ref _bricks[i];
                bytes += (long)(brick.DensityIndex16?.Length ?? 0) * sizeof(ushort);
                bytes += (long)(brick.DensityIndex32?.Length ?? 0) * sizeof(int);
                bytes += (long)(brick.DensityValues?.Length ?? 0) * sizeof(short);
                bytes += (long)(brick.DenseDensity?.Length ?? 0) * sizeof(short);
                bytes += (long)(brick.DenseDensityMask?.Length ?? 0) * sizeof(ulong);
                bytes += (long)(brick.MaterialIndex16?.Length ?? 0) * sizeof(ushort);
                bytes += (long)(brick.MaterialIndex32?.Length ?? 0) * sizeof(int);
                bytes += (long)(brick.MaterialValues?.Length ?? 0) * sizeof(ushort);
                bytes += (long)(brick.DenseMaterials?.Length ?? 0) * sizeof(ushort);
                bytes += (long)(brick.DenseMaterialMask?.Length ?? 0) * sizeof(ulong);
            }

            return bytes;
        }
    }

    private static int BrickHeaderEstimateBytes => IntPtr.Size * 10 + sizeof(int) * 2;

    public RegionBrickStore(
        int width,
        int height,
        int depth,
        int brickSize,
        int regionSpanSamples,
        Func<int, int, int, float> baseDensity,
        Func<int, int, int, ushort> baseMaterial)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (depth <= 0) throw new ArgumentOutOfRangeException(nameof(depth));
        if (brickSize is not (16 or 32 or 64))
            throw new ArgumentOutOfRangeException(nameof(brickSize));
        if (regionSpanSamples <= 0 || regionSpanSamples % brickSize != 0)
            throw new ArgumentOutOfRangeException(nameof(regionSpanSamples));

        _width = width;
        _height = height;
        _depth = depth;
        _brickSize = brickSize;
        _brickVolume = checked(brickSize * brickSize * brickSize);
        _regionSpanSamples = regionSpanSamples;
        _regionCountX = DivideRoundUp(width, regionSpanSamples);
        _regionCountZ = DivideRoundUp(depth, regionSpanSamples);
        _bricksPerRegionX = DivideRoundUp(regionSpanSamples, brickSize);
        _bricksPerRegionY = DivideRoundUp(height, brickSize);
        _bricksPerRegionZ = DivideRoundUp(regionSpanSamples, brickSize);
        _pageGridX = DivideRoundUp(_bricksPerRegionX, DirectoryTileSize);
        _pageGridY = DivideRoundUp(_bricksPerRegionY, DirectoryTileSize);
        _pageGridZ = DivideRoundUp(_bricksPerRegionZ, DirectoryTileSize);
        _baseDensity = baseDensity ?? throw new ArgumentNullException(nameof(baseDensity));
        _baseMaterial = baseMaterial ?? throw new ArgumentNullException(nameof(baseMaterial));
        _regions = new RegionDirectory[checked(_regionCountX * _regionCountZ)];
    }

    public float GetDensity(int x, int y, int z)
    {
        if (!IsInsideSample(x, y, z))
            return -1f;

        if (TryGetBrick(x, y, z, out int brickId, out int localIndex))
        {
            ref BrickRecord brick = ref _bricks[brickId];
            if (TryGetDensity(ref brick, localIndex, out short density))
                return density / DensityScale;
        }

        return _baseDensity(x, y, z);
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        if (!IsInsideSample(x, y, z))
            return 0;

        if (TryGetBrick(x, y, z, out int brickId, out int localIndex))
        {
            ref BrickRecord brick = ref _bricks[brickId];
            float density = TryGetDensity(ref brick, localIndex, out short overrideDensity)
                ? overrideDensity / DensityScale
                : _baseDensity(x, y, z);
            if (density <= 0f)
                return 0;
            if (TryGetMaterial(ref brick, localIndex, out ushort material))
                return material;
        }
        else if (_baseDensity(x, y, z) <= 0f)
        {
            return 0;
        }

        return _baseMaterial(x, y, z);
    }

    public void SetDensityOverride(int x, int y, int z, float density)
    {
        if (!IsInsideSample(x, y, z))
            return;

        short quantized = Quantize(density);
        if (quantized == Quantize(GetDensity(x, y, z)))
            return;

        int brickId = GetOrCreateBrick(x, y, z, out int localIndex);
        ref BrickRecord brick = ref _bricks[brickId];
        SetDensity(ref brick, localIndex, quantized);
    }

    public void SetMaterialOverride(int x, int y, int z, ushort materialId)
    {
        if (!IsInsideSample(x, y, z))
            return;

        int brickId = GetOrCreateBrick(x, y, z, out int localIndex);
        ref BrickRecord brick = ref _bricks[brickId];
        if (TryGetMaterial(ref brick, localIndex, out ushort current) && current == materialId)
            return;
        SetMaterial(ref brick, localIndex, materialId);
    }

    public void CarveSphere(Vector3 centerMeters, float radiusMeters) =>
        ApplySphere(centerMeters, radiusMeters, add: false, materialId: 0);

    public void AddSphere(Vector3 centerMeters, float radiusMeters, ushort materialId) =>
        ApplySphere(centerMeters, radiusMeters, add: true, materialId);

    private void ApplySphere(Vector3 centerMeters, float radiusMeters, bool add, ushort materialId)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0f || radiusMeters > 8f)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));
        if (add && materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId));

        Vector3 center = centerMeters / SparseVoxelField.VoxelSizeMeters;
        float radius = radiusMeters / SparseVoxelField.VoxelSizeMeters;
        int minX = Math.Max(0, (int)MathF.Floor(center.X - radius - 1f));
        int minY = Math.Max(0, (int)MathF.Floor(center.Y - radius - 1f));
        int minZ = Math.Max(0, (int)MathF.Floor(center.Z - radius - 1f));
        int maxX = Math.Min(_width, (int)MathF.Ceiling(center.X + radius + 1f));
        int maxY = Math.Min(_height, (int)MathF.Ceiling(center.Y + radius + 1f));
        int maxZ = Math.Min(_depth, (int)MathF.Ceiling(center.Z + radius + 1f));
        float radiusSquared = radius * radius;

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            float dx = x + 0.5f - center.X;
            float dy = y + 0.5f - center.Y;
            float dz = z + 0.5f - center.Z;
            float distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            float shapeDensity = radius - distance;
            float oldDensity = GetDensity(x, y, z);
            float nextDensity = add
                ? MathF.Max(oldDensity, shapeDensity)
                : MathF.Min(oldDensity, -shapeDensity);
            SetDensityOverride(x, y, z, nextDensity);
        }

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            float dx = x + 0.5f - center.X;
            float dy = y + 0.5f - center.Y;
            float dz = z + 0.5f - center.Z;
            if (dx * dx + dy * dy + dz * dz > radiusSquared)
                continue;

            float density = GetDensity(x, y, z);
            if (add && density > 0f)
                SetMaterialOverride(x, y, z, materialId);
            else if (!add && density <= 0f)
                SetMaterialOverride(x, y, z, 0);
        }
    }

    private bool TryGetBrick(int x, int y, int z, out int brickId, out int localIndex)
    {
        GetAddress(x, y, z, out int regionIndex, out int brickX, out int brickY,
            out int brickZ, out int localX, out int localY, out int localZ);

        RegionDirectory region = _regions[regionIndex];
        if (region.PageTableIds == null)
        {
            brickId = -1;
            localIndex = 0;
            return false;
        }

        int pageIndex = GetDirectoryPageIndex(brickX, brickY, brickZ);
        int pageId = region.PageTableIds[pageIndex] - 1;
        if (pageId < 0)
        {
            brickId = -1;
            localIndex = 0;
            return false;
        }

        int slot = GetDirectorySlot(brickX, brickY, brickZ);
        brickId = _pageTables[pageId][slot] - 1;
        localIndex = localX + localY * _brickSize + localZ * _brickSize * _brickSize;
        return brickId >= 0;
    }

    private int GetOrCreateBrick(int x, int y, int z, out int localIndex)
    {
        GetAddress(x, y, z, out int regionIndex, out int brickX, out int brickY,
            out int brickZ, out int localX, out int localY, out int localZ);

        ref RegionDirectory region = ref _regions[regionIndex];
        region.PageTableIds ??= new int[checked(_pageGridX * _pageGridY * _pageGridZ)];

        int pageIndex = GetDirectoryPageIndex(brickX, brickY, brickZ);
        int pageId = region.PageTableIds[pageIndex] - 1;
        if (pageId < 0)
        {
            pageId = _pageTables.Count;
            _pageTables.Add(new int[DirectoryTileSize * DirectoryTileSize * DirectoryTileSize]);
            region.PageTableIds[pageIndex] = pageId + 1;
        }

        int slot = GetDirectorySlot(brickX, brickY, brickZ);
        int brickId = _pageTables[pageId][slot] - 1;
        if (brickId < 0)
        {
            if (_brickCount == _bricks.Length)
                Array.Resize(ref _bricks, checked(_bricks.Length * 2));

            brickId = _brickCount++;
            _pageTables[pageId][slot] = brickId + 1;
        }

        localIndex = localX + localY * _brickSize + localZ * _brickSize * _brickSize;
        return brickId;
    }

    private void GetAddress(
        int x, int y, int z,
        out int regionIndex,
        out int brickX, out int brickY, out int brickZ,
        out int localX, out int localY, out int localZ)
    {
        int regionX = x / _regionSpanSamples;
        int regionZ = z / _regionSpanSamples;
        int regionLocalX = x - regionX * _regionSpanSamples;
        int regionLocalZ = z - regionZ * _regionSpanSamples;
        regionIndex = regionX + regionZ * _regionCountX;

        brickX = regionLocalX / _brickSize;
        brickY = y / _brickSize;
        brickZ = regionLocalZ / _brickSize;
        localX = regionLocalX - brickX * _brickSize;
        localY = y - brickY * _brickSize;
        localZ = regionLocalZ - brickZ * _brickSize;
    }

    private int GetDirectoryPageIndex(int brickX, int brickY, int brickZ)
    {
        int pageX = brickX / DirectoryTileSize;
        int pageY = brickY / DirectoryTileSize;
        int pageZ = brickZ / DirectoryTileSize;
        return pageX + pageZ * _pageGridX + pageY * _pageGridX * _pageGridZ;
    }

    private static int GetDirectorySlot(int brickX, int brickY, int brickZ) =>
        brickX % DirectoryTileSize +
        (brickY % DirectoryTileSize) * DirectoryTileSize +
        (brickZ % DirectoryTileSize) * DirectoryTileSize * DirectoryTileSize;

    private bool IsInsideSample(int x, int y, int z) =>
        x >= 0 && y >= 0 && z >= 0 && x < _width && y < _height && z < _depth;

    private bool TryGetDensity(ref BrickRecord brick, int index, out short value)
    {
        if (brick.DenseDensity != null)
        {
            ulong bit = 1UL << (index & 63);
            if ((brick.DenseDensityMask![index >> 6] & bit) != 0)
            {
                value = brick.DenseDensity[index];
                return true;
            }

            value = 0;
            return false;
        }

        int found = FindDensity(ref brick, index);
        if (found >= 0)
        {
            value = brick.DensityValues![found];
            return true;
        }

        value = 0;
        return false;
    }

    private bool TryGetMaterial(ref BrickRecord brick, int index, out ushort value)
    {
        if (brick.DenseMaterials != null)
        {
            ulong bit = 1UL << (index & 63);
            if ((brick.DenseMaterialMask![index >> 6] & bit) != 0)
            {
                value = brick.DenseMaterials[index];
                return true;
            }

            value = 0;
            return false;
        }

        int found = FindMaterial(ref brick, index);
        if (found >= 0)
        {
            value = brick.MaterialValues![found];
            return true;
        }

        value = 0;
        return false;
    }

    private int FindDensity(ref BrickRecord brick, int index)
    {
        int low = 0;
        int high = brick.DensityCount - 1;
        while (low <= high)
        {
            int middle = (low + high) >> 1;
            int current = GetDensityIndex(ref brick, middle);
            if (current == index) return middle;
            if (current < index) low = middle + 1;
            else high = middle - 1;
        }
        return ~low;
    }

    private int FindMaterial(ref BrickRecord brick, int index)
    {
        int low = 0;
        int high = brick.MaterialCount - 1;
        while (low <= high)
        {
            int middle = (low + high) >> 1;
            int current = GetMaterialIndex(ref brick, middle);
            if (current == index) return middle;
            if (current < index) low = middle + 1;
            else high = middle - 1;
        }
        return ~low;
    }

    private int GetDensityIndex(ref BrickRecord brick, int offset) =>
        _brickSize <= 32 ? brick.DensityIndex16![offset] : brick.DensityIndex32![offset];

    private int GetMaterialIndex(ref BrickRecord brick, int offset) =>
        _brickSize <= 32 ? brick.MaterialIndex16![offset] : brick.MaterialIndex32![offset];

    private void SetDensity(ref BrickRecord brick, int index, short value)
    {
        if (brick.DenseDensity != null)
        {
            int word = index >> 6;
            ulong bit = 1UL << (index & 63);
            if ((brick.DenseDensityMask![word] & bit) == 0)
            {
                brick.DenseDensityMask[word] |= bit;
                brick.DensityCount++;
            }
            brick.DenseDensity[index] = value;
            return;
        }

        int found = FindDensity(ref brick, index);
        if (found >= 0)
        {
            brick.DensityValues![found] = value;
            return;
        }

        int insertion = ~found;
        int nextCount = brick.DensityCount + 1;
        if ((long)nextCount * DensitySparseEntryBytes >= DenseBytesForChannel)
        {
            short[] dense = new short[_brickVolume];
            ulong[] mask = new ulong[DivideRoundUp(_brickVolume, 64)];
            for (int i = 0; i < brick.DensityCount; i++)
            {
                int oldIndex = GetDensityIndex(ref brick, i);
                dense[oldIndex] = brick.DensityValues![i];
                mask[oldIndex >> 6] |= 1UL << (oldIndex & 63);
            }
            dense[index] = value;
            mask[index >> 6] |= 1UL << (index & 63);
            brick.DenseDensity = dense;
            brick.DenseDensityMask = mask;
            brick.DensityIndex16 = null;
            brick.DensityIndex32 = null;
            brick.DensityValues = null;
            brick.DensityCount = nextCount;
            return;
        }

        EnsureDensitySparseCapacity(ref brick, nextCount);
        if (_brickSize <= 32)
        {
            Array.Copy(brick.DensityIndex16!, insertion, brick.DensityIndex16!, insertion + 1,
                brick.DensityCount - insertion);
            brick.DensityIndex16![insertion] = checked((ushort)index);
        }
        else
        {
            Array.Copy(brick.DensityIndex32!, insertion, brick.DensityIndex32!, insertion + 1,
                brick.DensityCount - insertion);
            brick.DensityIndex32![insertion] = index;
        }
        Array.Copy(brick.DensityValues!, insertion, brick.DensityValues!, insertion + 1,
            brick.DensityCount - insertion);
        brick.DensityValues![insertion] = value;
        brick.DensityCount = nextCount;
    }

    private void SetMaterial(ref BrickRecord brick, int index, ushort value)
    {
        if (brick.DenseMaterials != null)
        {
            int word = index >> 6;
            ulong bit = 1UL << (index & 63);
            if ((brick.DenseMaterialMask![word] & bit) == 0)
            {
                brick.DenseMaterialMask[word] |= bit;
                brick.MaterialCount++;
            }
            brick.DenseMaterials[index] = value;
            return;
        }

        int found = FindMaterial(ref brick, index);
        if (found >= 0)
        {
            brick.MaterialValues![found] = value;
            return;
        }

        int insertion = ~found;
        int nextCount = brick.MaterialCount + 1;
        if ((long)nextCount * MaterialSparseEntryBytes >= DenseBytesForChannel)
        {
            ushort[] dense = new ushort[_brickVolume];
            ulong[] mask = new ulong[DivideRoundUp(_brickVolume, 64)];
            for (int i = 0; i < brick.MaterialCount; i++)
            {
                int oldIndex = GetMaterialIndex(ref brick, i);
                dense[oldIndex] = brick.MaterialValues![i];
                mask[oldIndex >> 6] |= 1UL << (oldIndex & 63);
            }
            dense[index] = value;
            mask[index >> 6] |= 1UL << (index & 63);
            brick.DenseMaterials = dense;
            brick.DenseMaterialMask = mask;
            brick.MaterialIndex16 = null;
            brick.MaterialIndex32 = null;
            brick.MaterialValues = null;
            brick.MaterialCount = nextCount;
            return;
        }

        EnsureMaterialSparseCapacity(ref brick, nextCount);
        if (_brickSize <= 32)
        {
            Array.Copy(brick.MaterialIndex16!, insertion, brick.MaterialIndex16!, insertion + 1,
                brick.MaterialCount - insertion);
            brick.MaterialIndex16![insertion] = checked((ushort)index);
        }
        else
        {
            Array.Copy(brick.MaterialIndex32!, insertion, brick.MaterialIndex32!, insertion + 1,
                brick.MaterialCount - insertion);
            brick.MaterialIndex32![insertion] = index;
        }
        Array.Copy(brick.MaterialValues!, insertion, brick.MaterialValues!, insertion + 1,
            brick.MaterialCount - insertion);
        brick.MaterialValues![insertion] = value;
        brick.MaterialCount = nextCount;
    }

    private void EnsureDensitySparseCapacity(ref BrickRecord brick, int required)
    {
        int current = brick.DensityValues?.Length ?? 0;
        if (current >= required) return;
        int capacity = Math.Min(_brickVolume, Math.Max(4, current * 2));
        while (capacity < required)
            capacity = Math.Min(_brickVolume, capacity * 2);

        if (_brickSize <= 32)
            Array.Resize(ref brick.DensityIndex16, capacity);
        else
            Array.Resize(ref brick.DensityIndex32, capacity);
        Array.Resize(ref brick.DensityValues, capacity);
    }

    private void EnsureMaterialSparseCapacity(ref BrickRecord brick, int required)
    {
        int current = brick.MaterialValues?.Length ?? 0;
        if (current >= required) return;
        int capacity = Math.Min(_brickVolume, Math.Max(4, current * 2));
        while (capacity < required)
            capacity = Math.Min(_brickVolume, capacity * 2);

        if (_brickSize <= 32)
            Array.Resize(ref brick.MaterialIndex16, capacity);
        else
            Array.Resize(ref brick.MaterialIndex32, capacity);
        Array.Resize(ref brick.MaterialValues, capacity);
    }

    private int DensitySparseEntryBytes => (_brickSize <= 32 ? sizeof(ushort) : sizeof(int)) + sizeof(short);
    private int MaterialSparseEntryBytes => (_brickSize <= 32 ? sizeof(ushort) : sizeof(int)) + sizeof(ushort);
    private long DenseBytesForChannel => (long)_brickVolume * sizeof(short) +
        (long)DivideRoundUp(_brickVolume, 64) * sizeof(ulong);

    private static short Quantize(float density)
    {
        float scaled = Math.Clamp(density * DensityScale, short.MinValue, short.MaxValue);
        return checked((short)MathF.Round(scaled));
    }

    private static int DivideRoundUp(int value, int divisor) =>
        (value + divisor - 1) / divisor;
}
