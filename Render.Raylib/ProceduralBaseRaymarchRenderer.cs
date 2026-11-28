using System;
using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using Core.Map;
using Raylib_cs;
using static Raylib_cs.Raylib;

namespace RimClone.Render.Raylib;

/// <summary>
/// Full-world procedural base-field prototype. It renders one screen-space pass
/// and deliberately does not render SparseVoxelField edit overrides yet.
/// </summary>
internal sealed unsafe class ProceduralBaseRaymarchRenderer : IDisposable
{
    private const string FragmentShader = """
        #version 330

        uniform sampler2D uBaseSurface;
        uniform vec2 uResolution;
        uniform vec3 uWorldSize;
        uniform vec3 uCameraPosition;
        uniform vec3 uCameraTarget;
        uniform vec3 uCameraUp;
        uniform float uFovY;
        uniform vec3 uBaseColor;
        uniform vec3 uBackgroundColor;
        uniform vec3 uCutColor;
        uniform vec3 uSunDirection;
        uniform float uAmbientLight;
        uniform float uSunIntensity;
        uniform int uCutEnabled;
        uniform float uCutHeight;

        out vec4 finalColor;

        float DecodeU16(vec4 packed)
        {
            float lo = floor(packed.r * 255.0 + 0.5);
            float hi = floor(packed.g * 255.0 + 0.5);
            return lo + hi * 256.0;
        }

        float FetchHeight(ivec2 coordinate)
        {
            ivec2 size = textureSize(uBaseSurface, 0);
            ivec2 p = clamp(coordinate, ivec2(0), size - ivec2(1));
            return DecodeU16(texelFetch(uBaseSurface, p, 0));
        }

        float NoiseHash3D(ivec3 p)
        {
            uint hash = uint(p.x) * 0x8DA6B343u ^
                        uint(p.y) * 0xD8163841u ^
                        uint(p.z) * 0xCB1AB31Fu;
            hash ^= hash >> 16;
            hash *= 0x7FEB352Du;
            hash ^= hash >> 15;
            hash *= 0x846CA68Bu;
            hash ^= hash >> 16;
            return float(hash & 0x00FFFFFFu) * (2.0 / 16777215.0) - 1.0;
        }

        float Noise3D(vec3 p)
        {
            ivec3 cell = ivec3(floor(p));
            vec3 t = fract(p);
            t = t * t * (3.0 - 2.0 * t);

            float n000 = NoiseHash3D(cell);
            float n100 = NoiseHash3D(cell + ivec3(1, 0, 0));
            float n010 = NoiseHash3D(cell + ivec3(0, 1, 0));
            float n110 = NoiseHash3D(cell + ivec3(1, 1, 0));
            float n001 = NoiseHash3D(cell + ivec3(0, 0, 1));
            float n101 = NoiseHash3D(cell + ivec3(1, 0, 1));
            float n011 = NoiseHash3D(cell + ivec3(0, 1, 1));
            float n111 = NoiseHash3D(cell + ivec3(1, 1, 1));

            float z0 = mix(
                mix(n000, n100, t.x),
                mix(n010, n110, t.x),
                t.y);
            float z1 = mix(
                mix(n001, n101, t.x),
                mix(n011, n111, t.x),
                t.y);
            return mix(z0, z1, t.z);
        }

        void SampleBaseSurface(
            vec2 worldXZ,
            out float surfaceHeight,
            out vec2 slope)
        {
            vec2 grid = worldXZ - vec2(0.5);
            ivec2 raw = ivec2(floor(grid));
            vec2 blend = fract(grid);

            float h00 = FetchHeight(raw);
            float h10 = FetchHeight(raw + ivec2(1, 0));
            float h01 = FetchHeight(raw + ivec2(0, 1));
            float h11 = FetchHeight(raw + ivec2(1, 1));

            float h0 = mix(h00, h10, blend.x);
            float h1 = mix(h01, h11, blend.x);
            surfaceHeight = mix(h0, h1, blend.y);

            float derivativeX = mix(h10 - h00, h11 - h01, blend.y);
            float derivativeZ = mix(h01 - h00, h11 - h10, blend.x);
            slope = vec2(derivativeX, derivativeZ) * 0.1;
        }

        float BaseVoxelDensity(
            ivec3 voxel,
            float surfaceHeight,
            vec2 slope,
            out float baseDistance)
        {
            ivec3 sampleSize = ivec3(round(uWorldSize * 10.0));
            if (any(lessThan(voxel, ivec3(0))) ||
                any(greaterThanEqual(voxel, sampleSize)))
            {
                baseDistance = -1.0;
                return -1.0;
            }

            float gradientLength = sqrt(1.0 + dot(slope, slope));
            baseDistance =
                (surfaceHeight - (float(voxel.y) + 0.5)) / gradientLength;

            if (baseDistance >= -24.0 && baseDistance <= 24.0)
            {
                float surfaceNoise = Noise3D(vec3(
                    float(voxel.x) * 0.014,
                    float(voxel.y) * 0.020,
                    float(voxel.z) * 0.014));
                return baseDistance + surfaceNoise * 4.0;
            }

            if (baseDistance > 24.0 && baseDistance < 128.0)
            {
                float tunnelA = Noise3D(vec3(
                    float(voxel.x) * 0.022,
                    float(voxel.y) * 0.037,
                    float(voxel.z) * 0.022));
                float tunnelB = Noise3D(vec3(
                    float(voxel.x) * 0.022 + 19.1,
                    float(voxel.y) * 0.037 - 31.7,
                    float(voxel.z) * 0.022 + 7.3));
                float tunnelField = abs(tunnelA) + abs(tunnelB) * 0.72;
                return min(baseDistance, (tunnelField - 0.24) * 24.0);
            }

            return baseDistance;
        }

        float SampleBaseTrilinearDensity(
            vec3 voxel,
            out float baseDistance,
            out vec3 densityGradient)
        {
            ivec3 cell = ivec3(floor(voxel));
            vec3 blend = fract(voxel);
            baseDistance = -1.0;
            densityGradient = vec3(0.0);

            // The eight density corners use only four unique XZ columns.
            // Reconstruct their height/slope once and reuse them for both Y
            // samples, halving repeated height-texture fetches.
            float h00;
            float h10;
            float h01;
            float h11;
            vec2 slope00;
            vec2 slope10;
            vec2 slope01;
            vec2 slope11;

            SampleBaseSurface(
                (vec2(cell.xz) + vec2(0.5)) * 0.1,
                h00, slope00);
            SampleBaseSurface(
                (vec2(cell.x + 1, cell.z) + vec2(0.5)) * 0.1,
                h10, slope10);
            SampleBaseSurface(
                (vec2(cell.x, cell.z + 1) + vec2(0.5)) * 0.1,
                h01, slope01);
            SampleBaseSurface(
                (vec2(cell.x + 1, cell.z + 1) + vec2(0.5)) * 0.1,
                h11, slope11);

            float b000;
            float b100;
            float b010;
            float b110;
            float b001;
            float b101;
            float b011;
            float b111;
            float d000 = BaseVoxelDensity(cell, h00, slope00, b000);
            float d100 = BaseVoxelDensity(cell + ivec3(1, 0, 0), h10, slope10, b100);
            float d010 = BaseVoxelDensity(cell + ivec3(0, 1, 0), h00, slope00, b010);
            float d110 = BaseVoxelDensity(cell + ivec3(1, 1, 0), h10, slope10, b110);
            float d001 = BaseVoxelDensity(cell + ivec3(0, 0, 1), h01, slope01, b001);
            float d101 = BaseVoxelDensity(cell + ivec3(1, 0, 1), h11, slope11, b101);
            float d011 = BaseVoxelDensity(cell + ivec3(0, 1, 1), h01, slope01, b011);
            float d111 = BaseVoxelDensity(cell + ivec3(1, 1, 1), h11, slope11, b111);

            float x00 = mix(d000, d100, blend.x);
            float x10 = mix(d010, d110, blend.x);
            float x01 = mix(d001, d101, blend.x);
            float x11 = mix(d011, d111, blend.x);

            float b00 = mix(b000, b100, blend.x);
            float b10 = mix(b010, b110, blend.x);
            float b01 = mix(b001, b101, blend.x);
            float b11 = mix(b011, b111, blend.x);
            baseDistance = mix(
                mix(b00, b10, blend.y),
                mix(b01, b11, blend.y),
                blend.z);

            float dx0 = mix(d100 - d000, d110 - d010, blend.y);
            float dx1 = mix(d101 - d001, d111 - d011, blend.y);
            float dy0 = mix(d010 - d000, d110 - d100, blend.x);
            float dy1 = mix(d011 - d001, d111 - d101, blend.x);
            float dz0 = mix(x00, x10, blend.y);
            float dz1 = mix(x01, x11, blend.y);
            densityGradient = vec3(
                mix(dx0, dx1, blend.z),
                mix(dy0, dy1, blend.z),
                dz1 - dz0);

            return mix(
                mix(x00, x10, blend.y),
                mix(x01, x11, blend.y),
                blend.z);
        }

        float TerrainDensity(
            vec3 worldPosition,
            out float baseDistance,
            out vec3 densityGradient)
        {
            baseDistance = -1.0;
            densityGradient = vec3(0.0);

            if (uCutEnabled != 0 && worldPosition.y > uCutHeight)
                return -1.0;

            vec3 voxel = worldPosition * 10.0 - vec3(0.5);
            vec3 sampleSize = uWorldSize * 10.0;
            if (any(lessThan(voxel, vec3(-1.0))) ||
                any(greaterThanEqual(voxel, sampleSize)))
                return -1.0;

            // The interpolated base distance is returned from the same
            // eight corners; no extra height-texture lookup is needed here.
            return SampleBaseTrilinearDensity(
                voxel, baseDistance, densityGradient);
        }

        bool IntersectWorld(
            vec3 origin,
            vec3 direction,
            out float nearDistance,
            out float farDistance)
        {
            vec3 safeDirection = direction;
            safeDirection.x = abs(safeDirection.x) < 0.000001
                ? (safeDirection.x < 0.0 ? -0.000001 : 0.000001)
                : safeDirection.x;
            safeDirection.y = abs(safeDirection.y) < 0.000001
                ? (safeDirection.y < 0.0 ? -0.000001 : 0.000001)
                : safeDirection.y;
            safeDirection.z = abs(safeDirection.z) < 0.000001
                ? (safeDirection.z < 0.0 ? -0.000001 : 0.000001)
                : safeDirection.z;

            vec3 inverseDirection = 1.0 / safeDirection;
            vec3 a = (vec3(0.0) - origin) * inverseDirection;
            vec3 b = (uWorldSize - origin) * inverseDirection;
            vec3 lower = min(a, b);
            vec3 upper = max(a, b);

            nearDistance = max(max(lower.x, lower.y), lower.z);
            farDistance = min(min(upper.x, upper.y), upper.z);
            return farDistance >= max(nearDistance, 0.0);
        }

        vec3 TerrainNormal(vec3 p)
        {
            float baseDistance;
            vec3 gradient;
            TerrainDensity(p, baseDistance, gradient);

            float lengthSquared = dot(gradient, gradient);
            return lengthSquared > 0.0000001
                ? -gradient * inversesqrt(lengthSquared)
                : vec3(0.0, 1.0, 0.0);
        }

        void main()
        {
            vec3 forward = normalize(uCameraTarget - uCameraPosition);
            vec3 right = normalize(cross(forward, uCameraUp));
            vec3 cameraUp = normalize(cross(right, forward));

            vec2 screen = gl_FragCoord.xy / max(uResolution, vec2(1.0));
            vec2 ndc = screen * 2.0 - 1.0;
            float aspect = uResolution.x / max(uResolution.y, 1.0);
            float tangent = tan(radians(uFovY) * 0.5);
            vec3 rayDirection = normalize(
                forward +
                right * ndc.x * aspect * tangent +
                cameraUp * ndc.y * tangent);

            float nearDistance;
            float farDistance;
            if (!IntersectWorld(
                    uCameraPosition,
                    rayDirection,
                    nearDistance,
                    farDistance))
            {
                finalColor = vec4(uBackgroundColor, 1.0);
                return;
            }

            float t = max(nearDistance, 0.0);
            float previousT = t;
            float previousBaseDistance;
            vec3 previousGradient;
            float previousDensity = TerrainDensity(
                uCameraPosition + rayDirection * t,
                previousBaseDistance,
                previousGradient);

            bool found = abs(previousDensity) < 0.015;
            float hitT = t;

            for (int iteration = 0; iteration < 768 && !found; iteration++)
            {
                if (t >= farDistance)
                    break;

                float stepLength = clamp(
                    abs(previousDensity) * 0.065,
                    0.02,
                    8.0);

                if (previousBaseDistance > 24.0 &&
                    previousBaseDistance < 128.0)
                {
                    stepLength = min(stepLength, 0.10);
                }

                // Step is bounded by the conservative field-distance estimate.
                // Do not cap it by pixel footprint: that would exhaust the fixed
                // iteration budget before a ray crosses a large world.
                stepLength = min(stepLength, farDistance - t);

                previousT = t;
                t += stepLength;

                float currentBaseDistance;
                vec3 currentGradient;
                float currentDensity = TerrainDensity(
                    uCameraPosition + rayDirection * t,
                    currentBaseDistance,
                    currentGradient);

                if ((currentDensity > 0.0) != (previousDensity > 0.0) ||
                    abs(currentDensity) < 0.015)
                {
                    float low = previousT;
                    float high = t;
                    bool previousInside = previousDensity > 0.0;

                    for (int refine = 0; refine < 10; refine++)
                    {
                        float middle = (low + high) * 0.5;
                        float middleBaseDistance;
                        vec3 middleGradient;
                        float middleDensity = TerrainDensity(
                            uCameraPosition + rayDirection * middle,
                            middleBaseDistance,
                            middleGradient);

                        if ((middleDensity > 0.0) == previousInside)
                            low = middle;
                        else
                            high = middle;
                    }

                    hitT = (low + high) * 0.5;
                    found = true;
                }
                else
                {
                    previousDensity = currentDensity;
                    previousBaseDistance = currentBaseDistance;
                }
            }

            if (!found)
            {
                finalColor = vec4(uBackgroundColor, 1.0);
                return;
            }

            vec3 hitPosition = uCameraPosition + rayDirection * hitT;
            vec3 normal = TerrainNormal(hitPosition);
            float diffuse = max(dot(normal, normalize(uSunDirection)), 0.0);
            float illumination = clamp(
                uAmbientLight + diffuse * uSunIntensity,
                0.05,
                1.5);

            vec3 albedo = uBaseColor;
            if (uCutEnabled != 0 &&
                abs(hitPosition.y - uCutHeight) < 0.025)
            {
                albedo = uCutColor;
            }

            finalColor = vec4(albedo * illumination, 1.0);
        }
        """;

    private readonly TerrainPipelineLogger _logger;
    private Shader _shader;
    private Texture2D _baseSurfaceTexture;
    private TerrainPalette _palette;
    private long _baseVersion = long.MinValue;
    private bool _disposed;
    private long _frame;
    private long _baseTextureUploads;

    private readonly int _baseSurfaceLocation;
    private readonly int _resolutionLocation;
    private readonly int _worldSizeLocation;
    private readonly int _cameraPositionLocation;
    private readonly int _cameraTargetLocation;
    private readonly int _cameraUpLocation;
    private readonly int _fovLocation;
    private readonly int _baseColorLocation;
    private readonly int _backgroundColorLocation;
    private readonly int _cutColorLocation;
    private readonly int _sunDirectionLocation;
    private readonly int _ambientLocation;
    private readonly int _sunIntensityLocation;
    private readonly int _cutEnabledLocation;
    private readonly int _cutHeightLocation;

    public ProceduralBaseRaymarchRenderer(
        WorldMap worldMap,
        TerrainPalette palette,
        TerrainPipelineLogger logger)
    {
        ArgumentNullException.ThrowIfNull(worldMap);
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _shader = LoadShaderFromMemory(null, FragmentShader);
        if (!IsShaderValid(_shader))
            throw new InvalidOperationException("The procedural terrain raymarch shader failed to compile.");

        _baseSurfaceLocation = GetShaderLocation(_shader, "uBaseSurface");
        _resolutionLocation = GetShaderLocation(_shader, "uResolution");
        _worldSizeLocation = GetShaderLocation(_shader, "uWorldSize");
        _cameraPositionLocation = GetShaderLocation(_shader, "uCameraPosition");
        _cameraTargetLocation = GetShaderLocation(_shader, "uCameraTarget");
        _cameraUpLocation = GetShaderLocation(_shader, "uCameraUp");
        _fovLocation = GetShaderLocation(_shader, "uFovY");
        _baseColorLocation = GetShaderLocation(_shader, "uBaseColor");
        _backgroundColorLocation = GetShaderLocation(_shader, "uBackgroundColor");
        _cutColorLocation = GetShaderLocation(_shader, "uCutColor");
        _sunDirectionLocation = GetShaderLocation(_shader, "uSunDirection");
        _ambientLocation = GetShaderLocation(_shader, "uAmbientLight");
        _sunIntensityLocation = GetShaderLocation(_shader, "uSunIntensity");
        _cutEnabledLocation = GetShaderLocation(_shader, "uCutEnabled");
        _cutHeightLocation = GetShaderLocation(_shader, "uCutHeight");

        if (_baseSurfaceLocation < 0 ||
            _resolutionLocation < 0 ||
            _worldSizeLocation < 0 ||
            _cameraPositionLocation < 0 ||
            _cameraTargetLocation < 0 ||
            _cameraUpLocation < 0 ||
            _fovLocation < 0 ||
            _baseColorLocation < 0 ||
            _backgroundColorLocation < 0 ||
            _cutColorLocation < 0 ||
            _sunDirectionLocation < 0 ||
            _ambientLocation < 0 ||
            _sunIntensityLocation < 0 ||
            _cutEnabledLocation < 0 ||
            _cutHeightLocation < 0)
        {
            UnloadShader(_shader);
            _shader = default;
            throw new InvalidOperationException("The procedural terrain shader is missing a required uniform.");
        }

        try
        {
            UploadBaseSurface(worldMap, createTexture: true);
            SetShaderValueTexture(_shader, _baseSurfaceLocation, _baseSurfaceTexture);
            _logger.Write(
                "PROCEDURAL_RAYMARCH_READY",
                $"world={worldMap.TileWidth}x{worldMap.TileHeight}m height={worldMap.Voxels.Height * SparseVoxelField.VoxelSizeMeters:0.0}m " +
                $"baseTexture={_baseSurfaceTexture.Width}x{_baseSurfaceTexture.Height} bytes={BaseTextureBytes} " +
                "source=procedural-height-and-3d-noise edits=not-rendered");
        }
        catch
        {
            if (_baseSurfaceTexture.Id != 0)
                UnloadTexture(_baseSurfaceTexture);
            UnloadShader(_shader);
            _baseSurfaceTexture = default;
            _shader = default;
            throw;
        }
    }

    public long BaseTextureBytes => (long)_baseSurfaceTexture.Width *
        _baseSurfaceTexture.Height * 4L;

    public void SetPalette(TerrainPalette palette)
    {
        ThrowIfDisposed();
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
    }

    public void Draw(
        WorldMap worldMap,
        Camera3D camera,
        int viewportWidth,
        int viewportHeight,
        bool cutEnabled,
        float cutHeightMeters)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(worldMap);

        if (_baseVersion != worldMap.Voxels.BaseVersion)
        {
            UploadBaseSurface(worldMap, createTexture: false);
            _logger.Write(
                "PROCEDURAL_BASE_TEXTURE_UPDATED",
                $"baseVersion={_baseVersion} bytes={BaseTextureBytes} uploads={_baseTextureUploads}");
        }

        viewportWidth = Math.Max(1, viewportWidth);
        viewportHeight = Math.Max(1, viewportHeight);

        SetShaderValue(
            _shader, _resolutionLocation,
            new Vector2(viewportWidth, viewportHeight),
            ShaderUniformDataType.Vec2);
        SetShaderValue(
            _shader, _worldSizeLocation,
            new Vector3(
                worldMap.TileWidth,
                worldMap.Voxels.Height * SparseVoxelField.VoxelSizeMeters,
                worldMap.TileHeight),
            ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _cameraPositionLocation,
            camera.Position, ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _cameraTargetLocation,
            camera.Target, ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _cameraUpLocation,
            camera.Up, ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _fovLocation,
            camera.FovY, ShaderUniformDataType.Float);
        SetShaderValue(
            _shader, _baseColorLocation,
            ToVector3(_palette.BaseRock),
            ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _backgroundColorLocation,
            ToVector3(_palette.Background),
            ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _cutColorLocation,
            ToVector3(_palette.CutHatching),
            ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _sunDirectionLocation,
            _palette.GetSunDirection(), ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _ambientLocation,
            _palette.AmbientLight, ShaderUniformDataType.Float);
        SetShaderValue(
            _shader, _sunIntensityLocation,
            _palette.SunIntensity, ShaderUniformDataType.Float);
        SetShaderValue(
            _shader, _cutEnabledLocation,
            cutEnabled ? 1 : 0, ShaderUniformDataType.Int);
        SetShaderValue(
            _shader, _cutHeightLocation,
            cutHeightMeters, ShaderUniformDataType.Float);

        _frame++;
        Stopwatch timer = Stopwatch.StartNew();
        BeginShaderMode(_shader);
        DrawRectangle(0, 0, viewportWidth, viewportHeight, Color.White);
        EndShaderMode();

        if ((_frame % 120) == 0)
        {
            _logger.Write(
                RenderLogMode.FrameSummary,
                "PROCEDURAL_RAYMARCH_FRAME",
                $"cpuSubmitMs={timer.Elapsed.TotalMilliseconds:0.000} draws=1 textureMiB={BaseTextureBytes / (1024d * 1024d):0.00} " +
                $"baseVersion={_baseVersion} textureUploads={_baseTextureUploads} cut={cutEnabled}");
        }
    }

    private void UploadBaseSurface(WorldMap worldMap, bool createTexture)
    {
        int width = worldMap.TileWidth;
        int height = worldMap.TileHeight;
        int count = checked(width * height);
        ushort[] heights = ArrayPool<ushort>.Shared.Rent(count);
        ushort[] materials = ArrayPool<ushort>.Shared.Rent(count);
        Color* pixels = null;

        try
        {
            worldMap.CopyBaseSurfaceData(
                heights.AsSpan(0, count),
                materials.AsSpan(0, count));

            pixels = (Color*)MemAlloc(checked((uint)(count * sizeof(Color))));
            if (pixels == null)
                throw new OutOfMemoryException("Could not allocate the procedural base texture staging buffer.");

            for (int i = 0; i < count; i++)
            {
                ushort h = heights[i];
                ushort material = materials[i];
                pixels[i] = new Color(
                    (byte)h,
                    (byte)(h >> 8),
                    (byte)material,
                    (byte)(material >> 8));
            }

            if (createTexture)
            {
                Image image = new()
                {
                    Data = pixels,
                    Width = width,
                    Height = height,
                    Mipmaps = 1,
                    Format = PixelFormat.UncompressedR8G8B8A8
                };
                _baseSurfaceTexture = LoadTextureFromImage(image);
                if (_baseSurfaceTexture.Id == 0)
                    throw new InvalidOperationException("Could not upload the procedural base texture.");

                SetTextureFilter(_baseSurfaceTexture, TextureFilter.Point);
                SetTextureWrap(_baseSurfaceTexture, TextureWrap.Clamp);
            }
            else
            {
                if (_baseSurfaceTexture.Id == 0 ||
                    _baseSurfaceTexture.Width != width ||
                    _baseSurfaceTexture.Height != height)
                {
                    throw new InvalidOperationException(
                        "World topology changed; recreate the procedural raymarch renderer.");
                }

                UpdateTexture(_baseSurfaceTexture, pixels);
            }

            _baseVersion = worldMap.Voxels.BaseVersion;
            _baseTextureUploads++;
        }
        finally
        {
            if (pixels != null)
                MemFree(pixels);
            ArrayPool<ushort>.Shared.Return(heights, clearArray: false);
            ArrayPool<ushort>.Shared.Return(materials, clearArray: false);
        }
    }

    private static Vector3 ToVector3(RgbColorSetting color) =>
        new(
            Math.Clamp(color.R, 0, 255) / 255f,
            Math.Clamp(color.G, 0, 255) / 255f,
            Math.Clamp(color.B, 0, 255) / 255f);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_baseSurfaceTexture.Id != 0)
        {
            UnloadTexture(_baseSurfaceTexture);
            _baseSurfaceTexture = default;
        }

        if (_shader.Id != 0)
        {
            UnloadShader(_shader);
            _shader = default;
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);
}
