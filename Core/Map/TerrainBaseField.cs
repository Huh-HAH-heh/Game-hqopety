using System;
using System.Threading;

namespace Core.Map;

/// <summary>
/// Authoritative 1 m base terrain. The surface is stored as height/material anchors;
/// the 3D density field is evaluated from those anchors. Pages are immutable after
/// publication, so worker snapshots can share them without locks or whole-map copies.
/// </summary>
public sealed class TerrainBaseField
{
    public const int PageSize = 32;

    private sealed class Page
    {
        public readonly ushort[] Heights;
        public readonly ushort[] Materials;

        public Page()
        {
            Heights = new ushort[PageSize * PageSize];
            Materials = new ushort[PageSize * PageSize];
        }

        public Page(Page source)
        {
            Heights = (ushort[])source.Heights.Clone();
            Materials = (ushort[])source.Materials.Clone();
        }
    }

    public sealed class Snapshot
    {
        private readonly TerrainBaseField _owner;
        private readonly Page[] _pages;

        public int Width => _owner.Width;
        public int Height => _owner.Height;
        public int Depth => _owner.Depth;
        public long Version { get; }

        private Snapshot(TerrainBaseField owner, Page[] pages, long version)
        {
            _owner = owner;
            _pages = pages;
            Version = version;
        }

        public ushort GetHeight(int x, int z) => _owner.GetHeight(_pages, x, z);
        public ushort GetMaterialId(int x, int z) => _owner.GetMaterialId(_pages, x, z);
        public ushort GetHeightByIndex(int index) => _owner.GetHeightByIndex(_pages, index);
        public ushort GetMaterialByIndex(int index) => _owner.GetMaterialByIndex(_pages, index);
        public void CopyTo(Span<ushort> heights, Span<ushort> materials) =>
            _owner.CopyTo(_pages, heights, materials);
        public (int Min, int Max) GetSurfaceRange(int minX, int maxX, int minZ, int maxZ) =>
            _owner.GetSurfaceRange(_pages, minX, maxX, minZ, maxZ);
        public float GetDensity(int x, int y, int z) =>
            _owner.GetDensity(_pages, x, y, z);
        public void SampleDensityColumn(int x, int z, int startY, int step, Span<float> destination) =>
            _owner.SampleDensityColumn(_pages, x, z, startY, step, destination);
        public ushort GetVoxelMaterial(int x, int y, int z) =>
            _owner.GetVoxelMaterial(_pages, x, y, z);
    }

    private readonly int _pagesX;
    private Page[] _pages;
    private Snapshot? _cachedSnapshot;
    private long _version;

    public int Width { get; }
    public int Height { get; }
    public int Depth { get; }
    public int SampleCount => checked(Width * Depth);
    public long Version => Interlocked.Read(ref _version);

    public TerrainBaseField(int width, int depth, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (depth <= 0) throw new ArgumentOutOfRangeException(nameof(depth));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        Width = width;
        Depth = depth;
        Height = height;
        _pagesX = (width + PageSize - 1) / PageSize;
        int pagesZ = (depth + PageSize - 1) / PageSize;
        _pages = new Page[checked(_pagesX * pagesZ)];
        for (int i = 0; i < _pages.Length; i++)
            _pages[i] = new Page();
    }

    public Snapshot CaptureSnapshot()
    {
        Page[] pages = Volatile.Read(ref _pages);
        Snapshot? cached = Volatile.Read(ref _cachedSnapshot);
        if (cached != null && ReferenceEquals(cached._pages, pages))
            return cached;

        Snapshot snapshot = new(this, pages, Version);
        Volatile.Write(ref _cachedSnapshot, snapshot);
        return snapshot;
    }

    public ushort GetHeight(int x, int z) => GetHeight(Volatile.Read(ref _pages), x, z);
    public ushort GetMaterialId(int x, int z) => GetMaterialId(Volatile.Read(ref _pages), x, z);
    public ushort GetHeightByIndex(int index) => GetHeightByIndex(Volatile.Read(ref _pages), index);
    public ushort GetMaterialByIndex(int index) => GetMaterialByIndex(Volatile.Read(ref _pages), index);
    public void CopyTo(Span<ushort> heights, Span<ushort> materials) =>
        CopyTo(Volatile.Read(ref _pages), heights, materials);
    public (int Min, int Max) GetSurfaceRange(int minX, int maxX, int minZ, int maxZ) =>
        GetSurfaceRange(Volatile.Read(ref _pages), minX, maxX, minZ, maxZ);
    public float GetDensity(int x, int y, int z) =>
        GetDensity(Volatile.Read(ref _pages), x, y, z);
    public void SampleDensityColumn(int x, int z, int startY, int step, Span<float> destination) =>
        SampleDensityColumn(Volatile.Read(ref _pages), x, z, startY, step, destination);
    public ushort GetVoxelMaterial(int x, int y, int z) =>
        GetVoxelMaterial(Volatile.Read(ref _pages), x, y, z);

    public void SetColumn(int x, int z, ushort height, ushort materialId)
    {
        if ((uint)x >= (uint)Width || (uint)z >= (uint)Depth)
            throw new ArgumentOutOfRangeException(nameof(x));

        Page[] current = Volatile.Read(ref _pages);
        Page[] next = (Page[])current.Clone();
        int pageIndex = x / PageSize + (z / PageSize) * _pagesX;
        Page page = new(current[pageIndex]);
        int local = x % PageSize + (z % PageSize) * PageSize;
        page.Heights[local] = height;
        page.Materials[local] = height > 0 ? materialId : (ushort)0;
        next[pageIndex] = page;
        Publish(next);
    }

    public void SetRegion(
        int x, int z, int width, int depth, ushort height, ushort materialId)
    {
        if (x < 0 || z < 0 || width <= 0 || depth <= 0 ||
            (long)x + width > Width || (long)z + depth > Depth)
            throw new ArgumentOutOfRangeException(nameof(width));

        Page[] current = Volatile.Read(ref _pages);
        Page[] next = (Page[])current.Clone();
        int firstPageX = x / PageSize;
        int lastPageX = (x + width - 1) / PageSize;
        int firstPageZ = z / PageSize;
        int lastPageZ = (z + depth - 1) / PageSize;

        for (int pageZ = firstPageZ; pageZ <= lastPageZ; pageZ++)
        for (int pageX = firstPageX; pageX <= lastPageX; pageX++)
        {
            int pageIndex = pageX + pageZ * _pagesX;
            Page page = new(current[pageIndex]);
            int minX = Math.Max(x, pageX * PageSize);
            int maxX = Math.Min(x + width, (pageX + 1) * PageSize);
            int minZ = Math.Max(z, pageZ * PageSize);
            int maxZ = Math.Min(z + depth, (pageZ + 1) * PageSize);
            for (int worldZ = minZ; worldZ < maxZ; worldZ++)
            for (int worldX = minX; worldX < maxX; worldX++)
            {
                int local = worldX % PageSize + (worldZ % PageSize) * PageSize;
                page.Heights[local] = height;
                page.Materials[local] = height > 0 ? materialId : (ushort)0;
            }
            next[pageIndex] = page;
        }

        Publish(next);
    }

    public void ReplaceFromPatches(
        ReadOnlySpan<ushort> patchHeights,
        int patchSize,
        ushort materialId,
        int maximumHeight)
    {
        if (patchSize <= 0 || Width % patchSize != 0 || Depth % patchSize != 0)
            throw new ArgumentOutOfRangeException(nameof(patchSize));

        int patchesX = Width / patchSize;
        int patchesZ = Depth / patchSize;
        if (patchHeights.Length != checked(patchesX * patchesZ))
            throw new ArgumentException("Patch height grid does not match the base field.", nameof(patchHeights));

        int pagesZ = (Depth + PageSize - 1) / PageSize;
        Page[] pages = new Page[checked(_pagesX * pagesZ)];
        for (int pageZ = 0; pageZ < pagesZ; pageZ++)
        for (int pageX = 0; pageX < _pagesX; pageX++)
        {
            Page page = new();
            int minX = pageX * PageSize;
            int maxX = Math.Min(Width, minX + PageSize);
            int minZ = pageZ * PageSize;
            int maxZ = Math.Min(Depth, minZ + PageSize);
            for (int z = minZ; z < maxZ; z++)
            for (int x = minX; x < maxX; x++)
            {
                int patchIndex = x / patchSize + (z / patchSize) * patchesX;
                ushort height = checked((ushort)Math.Min((int)patchHeights[patchIndex], maximumHeight));
                int local = x % PageSize + (z % PageSize) * PageSize;
                page.Heights[local] = height;
                page.Materials[local] = height > 0 && materialId != 0 ? materialId : (ushort)0;
            }
            pages[pageX + pageZ * _pagesX] = page;
        }

        Publish(pages);
    }

    private void Publish(Page[] pages)
    {
        Volatile.Write(ref _pages, pages);
        Interlocked.Increment(ref _version);
        Volatile.Write(ref _cachedSnapshot, null);
    }

    private bool IsInsideColumn(int x, int z) =>
        (uint)x < (uint)Width && (uint)z < (uint)Depth;

    private int GetPageIndex(int x, int z) =>
        x / PageSize + (z / PageSize) * _pagesX;

    private ushort GetHeight(Page[] pages, int x, int z) =>
        IsInsideColumn(x, z)
            ? pages[GetPageIndex(x, z)].Heights[x % PageSize + (z % PageSize) * PageSize]
            : (ushort)0;

    private ushort GetMaterialId(Page[] pages, int x, int z) =>
        IsInsideColumn(x, z)
            ? pages[GetPageIndex(x, z)].Materials[x % PageSize + (z % PageSize) * PageSize]
            : (ushort)0;

    private ushort GetHeightByIndex(Page[] pages, int index)
    {
        if ((uint)index >= (uint)SampleCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        return GetHeight(pages, index % Width, index / Width);
    }

    private ushort GetMaterialByIndex(Page[] pages, int index)
    {
        if ((uint)index >= (uint)SampleCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        return GetMaterialId(pages, index % Width, index / Width);
    }

    private void CopyTo(Page[] pages, Span<ushort> heights, Span<ushort> materials)
    {
        if (heights.Length < SampleCount || materials.Length < SampleCount)
            throw new ArgumentException("Base terrain destination buffers are too small.");

        for (int z = 0; z < Depth; z++)
        for (int x = 0; x < Width; x++)
        {
            int index = x + z * Width;
            heights[index] = GetHeight(pages, x, z);
            materials[index] = GetMaterialId(pages, x, z);
        }
    }

    private (int Min, int Max) GetSurfaceRange(
        Page[] pages, int minX, int maxX, int minZ, int maxZ)
    {
        if (minX >= Width || minZ >= Depth ||
            maxX <= 0 || maxZ <= 0 || maxX <= minX || maxZ <= minZ)
            return (-1, -1);

        int firstX = Math.Clamp(minX - 1, 0, Width - 1);
        int firstZ = Math.Clamp(minZ - 1, 0, Depth - 1);
        int lastX = Math.Clamp(Math.Min(maxX, Width), 0, Width - 1);
        int lastZ = Math.Clamp(Math.Min(maxZ, Depth), 0, Depth - 1);

        int minimum = int.MaxValue;
        int maximum = -1;
        for (int z = firstZ; z <= lastZ; z++)
        for (int x = firstX; x <= lastX; x++)
        {
            int value = GetHeight(pages, x, z);
            if (value <= 0)
                continue;
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
        }

        return maximum < 0 ? (-1, -1) : (minimum, maximum);
    }

    private float GetDensity(Page[] pages, int x, int y, int z)
    {
        if (!IsInsideColumn(x, z) || y < 0 || y >= Height)
            return -1f;

        float surfaceHeight = SampleSurfaceHeight(pages, x, z, out float slopeX, out float slopeZ);
        float gradientLength = MathF.Sqrt(1f + slopeX * slopeX + slopeZ * slopeZ);
        return ComposeDensity(x, y, z, surfaceHeight, gradientLength);
    }

    private void SampleDensityColumn(
        Page[] pages, int x, int z, int startY, int step, Span<float> destination)
    {
        if (!IsInsideColumn(x, z))
        {
            destination.Fill(-1f);
            return;
        }

        float surfaceHeight = SampleSurfaceHeight(pages, x, z, out float slopeX, out float slopeZ);
        float gradientLength = MathF.Sqrt(1f + slopeX * slopeX + slopeZ * slopeZ);
        for (int i = 0; i < destination.Length; i++)
        {
            int y = startY + i * step;
            destination[i] = y < 0 || y >= Height
                ? -1f
                : ComposeDensity(x, y, z, surfaceHeight, gradientLength);
        }
    }

    private ushort GetVoxelMaterial(Page[] pages, int x, int y, int z)
    {
        if (!IsInsideColumn(x, z) || y < 0 || y >= Height)
            return 0;
        ushort material = GetMaterialId(pages, x, z);
        return material == 0 ? (ushort)1 : material;
    }

    private float SampleSurfaceHeight(
        Page[] pages, int voxelX, int voxelZ, out float slopeX, out float slopeZ)
    {
        float gridX = (voxelX + 0.5f) * SparseVoxelField.VoxelSizeMeters - 0.5f;
        float gridZ = (voxelZ + 0.5f) * SparseVoxelField.VoxelSizeMeters - 0.5f;

        int rawX0 = (int)MathF.Floor(gridX);
        int rawZ0 = (int)MathF.Floor(gridZ);
        float tx = gridX - rawX0;
        float tz = gridZ - rawZ0;

        int x0 = Math.Clamp(rawX0, 0, Width - 1);
        int x1 = Math.Clamp(rawX0 + 1, 0, Width - 1);
        int z0 = Math.Clamp(rawZ0, 0, Depth - 1);
        int z1 = Math.Clamp(rawZ0 + 1, 0, Depth - 1);

        float h00 = GetHeight(pages, x0, z0);
        float h10 = GetHeight(pages, x1, z0);
        float h01 = GetHeight(pages, x0, z1);
        float h11 = GetHeight(pages, x1, z1);

        float row0 = h00 + (h10 - h00) * tx;
        float row1 = h01 + (h11 - h01) * tx;
        float height = row0 + (row1 - row0) * tz;

        float derivativeX = (h10 - h00) * (1f - tz) + (h11 - h01) * tz;
        float derivativeZ = (h01 - h00) * (1f - tx) + (h11 - h10) * tx;
        slopeX = derivativeX * SparseVoxelField.VoxelSizeMeters;
        slopeZ = derivativeZ * SparseVoxelField.VoxelSizeMeters;
        return height;
    }

    private static float ComposeDensity(
        int x, int y, int z, float surfaceHeight, float gradientLength)
    {
        float baseDistance = (surfaceHeight - (y + 0.5f)) / gradientLength;
        float sourceScale = 10f / SparseVoxelField.SamplesPerMeter;
        float surfaceBand = 2.4f * SparseVoxelField.SamplesPerMeter;
        float surfaceAmplitude = 0.4f * SparseVoxelField.SamplesPerMeter;
        float caveScale = 2.4f * SparseVoxelField.SamplesPerMeter;

        if (baseDistance >= -surfaceBand && baseDistance <= surfaceBand)
        {
            float displacement = SampleNoise(
                x * 0.014f * sourceScale,
                y * 0.020f * sourceScale,
                z * 0.014f * sourceScale);
            return baseDistance + displacement * surfaceAmplitude;
        }

        if (baseDistance > surfaceBand &&
            baseDistance < SparseVoxelField.ProceduralCaveDepthVoxels)
        {
            float tunnelA = SampleNoise(
                x * 0.022f * sourceScale,
                y * 0.037f * sourceScale,
                z * 0.022f * sourceScale);
            float tunnelB = SampleNoise(
                x * 0.022f * sourceScale + 19.1f,
                y * 0.037f * sourceScale - 31.7f,
                z * 0.022f * sourceScale + 7.3f);
            float tunnelField = MathF.Abs(tunnelA) + MathF.Abs(tunnelB) * 0.72f;
            return MathF.Min(baseDistance, (tunnelField - 0.24f) * caveScale);
        }

        return baseDistance;
    }

    private static float SampleNoise(float x, float y, float z)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float tx = SmoothNoise(x - x0);
        float ty = SmoothNoise(y - y0);
        float tz = SmoothNoise(z - z0);

        float x00 = LerpNoise(NoiseHash3D(x0, y0, z0), NoiseHash3D(x0 + 1, y0, z0), tx);
        float x10 = LerpNoise(NoiseHash3D(x0, y0 + 1, z0), NoiseHash3D(x0 + 1, y0 + 1, z0), tx);
        float x01 = LerpNoise(NoiseHash3D(x0, y0, z0 + 1), NoiseHash3D(x0 + 1, y0, z0 + 1), tx);
        float x11 = LerpNoise(NoiseHash3D(x0, y0 + 1, z0 + 1), NoiseHash3D(x0 + 1, y0 + 1, z0 + 1), tx);
        return LerpNoise(LerpNoise(x00, x10, ty), LerpNoise(x01, x11, ty), tz);
    }

    private static float SmoothNoise(float value) =>
        value * value * (3f - 2f * value);

    private static float LerpNoise(float a, float b, float t) =>
        a + (b - a) * t;

    private static float NoiseHash3D(int x, int y, int z)
    {
        unchecked
        {
            uint hash = (uint)x * 0x8DA6B343u ^
                (uint)y * 0xD8163841u ^
                (uint)z * 0xCB1AB31Fu;
            hash ^= hash >> 16;
            hash *= 0x7FEB352Du;
            hash ^= hash >> 15;
            hash *= 0x846CA68Bu;
            hash ^= hash >> 16;
            return (hash & 0x00FFFFFFu) * (2f / 16777215f) - 1f;
        }
    }
}
