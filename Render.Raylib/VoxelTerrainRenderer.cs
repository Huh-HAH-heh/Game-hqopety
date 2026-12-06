using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Core.Map;
using Raylib_cs;
using static Raylib_cs.Raylib;
using TerrainBuildInput = RimClone.Render.Terrain.VoxelChunkBuildInput;
using TerrainSurfaceMesher = RimClone.Render.Terrain.VoxelChunkMesher;
using SurfacePacket = RimClone.Render.Terrain.SurfacePacket;

namespace RimClone.Render.Raylib;

/// <summary>
/// Camera-local volumetric renderer. It walks 6.4 m XZ columns, selects dynamic
/// vertical cells, prepares a 26-cell neighbour halo and builds native 0.2 m
/// Surface Nets meshes. The GPU page cache retains unchanged geometry.
/// </summary>
internal sealed class VoxelTerrainRenderer : IDisposable
{
    // One render cell spans one 6.4 m spatial cell at the native 0.2 m sample step.
    internal const int ChunkCells = SparseVoxelField.SpatialMacroSize / MinimumDetailStep;
    // Requests now hold metadata + one shared immutable field snapshot; density arrays
    // are rented only by active workers, so the queue can cover the whole visible set.
    private const int MaximumPendingMeshJobs = 4096;
    private const int MaximumWorldSamplesPerAxis = 4096;
    // GPU pages keep indexed vertices. Each buffer stays within ushort addressing.
    private const int MaximumWorldMeshVertices = 48_000_000;
    private const int MaximumTotalGpuPageVertices = 64_000_000;
    private const int MaximumWorldMeshIndices = 72_000_000;
    private const int MaximumTotalGpuPageIndices = 96_000_000;
    private const int GpuPageBufferVertices = VoxelChunkMesher.MaximumVerticesPerMesh;
    private const int GpuPageBufferIndices = VoxelChunkMesher.MaximumIndicesPerMesh;
    private const int FallbackLodStep = MaximumRenderStep;
    // Native-resolution Surface Nets builds use at most two workers to cap scratch memory.
    private static int WorkerCount => Math.Clamp(Environment.ProcessorCount / 2, 1, 2);
    private const double GpuUploadBudgetMilliseconds = 3.0;
    private const int CutCapSettleFrames = 8;
    private const int MaximumRenderStep = 64;
    private const int BaseLodStep = 16;
    private const int MinimumDetailStep = 1;
    // Temporary acceptance mode: render the complete field at one fixed resolution.
    internal const int FixedRenderStep = MinimumDetailStep;
    private const int MaximumAdaptiveNodes = 8192;
    private const int CacheEvictionScanBudget = 4096;
    private const int MaximumCachedChunks = 4096;
    private const float LodFadeDurationSeconds = 0.25f;
    private const double LodTargetSettleMilliseconds = 750d;
    private const double LodMinimumResidenceMilliseconds = 1100d;

    private const string VertexShader = """
        #version 330
        in vec3 vertexPosition;
        in vec4 vertexColor;
        in vec3 vertexNormal;
        in vec2 vertexTexCoord2;
        uniform mat4 mvp;
        uniform mat4 matModel;
        out vec3 fragWorldPosition;
        out vec3 fragWorldNormal;
        out vec4 fragColor;
        flat out vec2 fragSurfaceTags;
        void main()
        {
            vec4 worldPosition = matModel * vec4(vertexPosition, 1.0);
            fragWorldPosition = worldPosition.xyz;
            fragWorldNormal = normalize(mat3(matModel) * vertexNormal);
            fragColor = vertexColor;
            fragSurfaceTags = vertexTexCoord2;
            gl_Position = mvp * worldPosition;
        }
        """;

    private const string FragmentShader = """
        #version 330
        in vec3 fragWorldPosition;
        in vec3 fragWorldNormal;
        in vec4 fragColor;
        flat in vec2 fragSurfaceTags;
        uniform int uSurfaceTagDebug;
        uniform int uCutEnabled;
        uniform float uCutHeight;
        uniform int uCutSurfacePass;
        uniform int uCutHatching;
        uniform vec3 uSunDirection;
        uniform float uAmbientLight;
        uniform float uSunIntensity;
        uniform float uLodFade;
        uniform int uLodRole;

        out vec4 finalColor;
        void main()
        {
            vec3 n = normalize(fragWorldNormal);
            float diffuse = max(dot(n, normalize(uSunDirection)), 0.0);
            float lighting = max(
                uAmbientLight + diffuse * uSunIntensity,
                0.05);

            if (uSurfaceTagDebug != 0)
            {
                uint materialId = uint(fragSurfaceTags.x + 0.5);
                uint surfaceFlags = uint(fragSurfaceTags.y + 0.5);
                vec3 tagColor = vec3(
                    float((materialId * 37u) & 255u) / 255.0,
                    float((surfaceFlags * 53u) & 255u) / 255.0,
                    float(((materialId ^ surfaceFlags) * 97u) & 255u) / 255.0);
                finalColor = vec4(tagColor, 1.0);
                return;
            }

            if (uCutSurfacePass != 0)
            {
                // Fixed in world coordinates: the hatch does not swim with the camera.
                float hatch = uCutHatching != 0
                    ? mod(floor((fragWorldPosition.x + fragWorldPosition.z) * 1.5), 2.0)
                    : 0.0;
                float shade = mix(1.0, 0.91, hatch);
                finalColor = vec4(fragColor.rgb * lighting * shade, fragColor.a);
                return;
            }

            if (uCutEnabled != 0 && fragWorldPosition.y > uCutHeight + 0.0001)
                discard;

            if (uLodRole >= 0)
            {
                float lodNoise = fract(sin(dot(
                    floor(gl_FragCoord.xy),
                    vec2(12.9898, 78.233))) * 43758.5453);
                if ((uLodRole == 0 && lodNoise < uLodFade) ||
                    (uLodRole == 1 && lodNoise >= uLodFade))
                    discard;
            }

            float faceAO = 0.85;
            if (n.y > 0.5)
                faceAO = 1.0;
            else if (n.y < -0.5)
                faceAO = 0.5;
            else if (abs(n.z) > 0.5)
                faceAO = 0.75;

            finalColor = vec4(
                fragColor.rgb * faceAO * lighting,
                fragColor.a);
        }
        """;

    private readonly record struct ChunkKey(int X, int Y, int Z, int Step);
    private readonly record struct GpuPageKey(int Step);
    private readonly record struct GpuMeshRegion(
        int BufferIndex,
        int VertexOffset,
        int VertexCapacity,
        int IndexOffset,
        int IndexCapacity,
        int VertexCount,
        int IndexCount);
    private readonly record struct GpuFreeRange(int Offset, int Capacity);
    private readonly record struct GpuSourceGroup(
        int FirstSource,
        int SourceCount,
        int VertexCount,
        int IndexCount);
    private readonly record struct GpuDrawRange(
        GpuMeshBuffer Buffer,
        int Step,
        int IndexOffset,
        int IndexCount);
    private readonly record struct CutSurfaceBuildResult(
        long Generation,
        int Layer,
        long Revision,
        int PaletteVersion,
        VoxelMeshData[] Meshes,
        double BuildMilliseconds,
        Exception? Error);

    private sealed class GpuMeshBuffer : IDisposable
    {
        public Mesh Mesh;
        public readonly int VertexCapacity;
        public readonly int IndexCapacity;
        public readonly List<GpuFreeRange> FreeVertexRanges = new(4);
        public readonly List<GpuFreeRange> FreeIndexRanges = new(4);
        public int ReservedVertexCount;
        public int ReservedIndexCount;

        public GpuMeshBuffer(Mesh mesh, int vertexCapacity, int indexCapacity)
        {
            Mesh = mesh;
            VertexCapacity = vertexCapacity;
            IndexCapacity = indexCapacity;
        }

        public void Dispose()
        {
            if (Mesh.VaoId != 0)
                UnloadMesh(Mesh);
            Mesh = default;
            ReservedVertexCount = 0;
            ReservedIndexCount = 0;
            FreeVertexRanges.Clear();
            FreeIndexRanges.Clear();
        }
    }

    // A page owns compact indexed buffers. Regions retain their own vertex
    // and index ranges, so visible regions can be drawn without expanding indices.
    private sealed class GpuMeshPage : IDisposable
    {
        public readonly List<GpuMeshBuffer> Buffers = new(4);
        public readonly Dictionary<ChunkKey, GpuMeshRegion[]> Regions = new();
        public int ReservedVertexCount;
        public int AllocatedVertexCount;
        public int ReservedIndexCount;
        public int AllocatedIndexCount;
        public long CapacityVersion;
        public bool Dirty;
        public bool HasMesh => Buffers.Count > 0;

        public void Dispose()
        {
            foreach (GpuMeshBuffer buffer in Buffers)
                buffer.Dispose();
            Buffers.Clear();
            Regions.Clear();
            ReservedVertexCount = 0;
            AllocatedVertexCount = 0;
            ReservedIndexCount = 0;
            AllocatedIndexCount = 0;
            Dirty = false;
        }
    }

    private sealed class ChunkEntry : IDisposable
    {
        public Mesh[] CutCap = Array.Empty<Mesh>();
        public long BaseVersion = long.MinValue;
        public bool SurfaceDirty = true;
        public int PaletteVersion = int.MinValue;
        public int CutLayer = int.MinValue;
        public long LastSeenFrame;
        public bool Built;

        public VoxelMeshData[] PendingSurface = Array.Empty<VoxelMeshData>();
        public bool HasPendingSurface;
        public ulong PendingSurfaceHash;
        public long PendingSurfaceBaseVersion;
        public int PendingSurfacePaletteVersion;
        public int PendingSurfaceCutLayer;

        public int RequestRevision;
        public long BuildGeneration;
        public int FailedRevision = int.MinValue;
        public int QueueRejectedRevision = int.MinValue;
        public bool BuildQueued;
        public BuildRequest? RunningBuild;
        public VoxelMeshBuildResult? ReadyBuild;
        public BuildRequest? ReadyRequest;
        public List<Mesh> UploadingCutCap = new();
        public int CutUploadIndex;
        public bool UploadQueued;
        public long UploadQueueGeneration;
        public long GpuUploadRetryFrame;
        public long GpuUploadRetryPageVersion = long.MinValue;
        public long GpuUploadRetryVersion = long.MinValue;

        public void Dispose()
        {
            ReturnMeshData(PendingSurface);
            foreach (Mesh mesh in CutCap) UnloadMesh(mesh);
            foreach (Mesh mesh in UploadingCutCap) UnloadMesh(mesh);
            PendingSurface = Array.Empty<VoxelMeshData>();
            CutCap = Array.Empty<Mesh>();
            UploadingCutCap.Clear();
            ReadyBuild = null;
            Built = false;
        }
    }

    private sealed class BuildRequest
    {
        public required ChunkKey Key { get; init; }
        public required ChunkEntry Entry { get; init; }
        public required int RequestRevision { get; init; }
        public required long Generation { get; init; }
        public required int PaletteVersion { get; init; }
        public required long SourceVersion { get; init; }
        public required long BaseVersion { get; init; }
        public required bool BuildSurface { get; init; }
        public required bool BuildCutCap { get; init; }
        public required int CutLayer { get; init; }
        public required TerrainPalette Palette { get; init; }
        public required IVoxelFieldSource Source { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }
        public long EnqueuedTimestamp { get; init; }
    }

    private readonly record struct VoxelMeshBuildResult(
        VoxelMeshData[] Surface,
        VoxelMeshData[] CutCap,
        bool HasSurface,
        bool HasCutCap,
        bool SurfaceWasEmpty,
        int CutLayer,
        double WorkerMilliseconds,
        double CaptureMilliseconds,
        int VertexCount,
        int TriangleCount,
        ulong SurfaceHash,
        ulong CutCapHash,
        VoxelMeshDecimationStats Decimation);

    private readonly record struct BuildCompletion(
        BuildRequest Request,
        VoxelMeshBuildResult? Result,
        Exception? Error,
        bool Cancelled,
        long WorkerStartedTimestamp,
        long WorkerCompletedTimestamp);

    private readonly record struct BuildIdentity(
        ChunkKey Key,
        int RequestRevision,
        long SourceVersion,
        long BaseVersion,
        int PaletteVersion,
        bool BuildSurface,
        bool BuildCutCap,
        int CutLayer);

    private readonly record struct ChunkGpuHashes(
        bool HasSurface,
        ulong SurfaceHash,
        bool HasCutCap,
        ulong CutCapHash,
        int CutLayer);

    private readonly record struct Candidate(
        ChunkKey Key,
        Vector3 Center,
        float Radius,
        float DistanceSquared);

    private readonly record struct ReadyUpload(
        ChunkKey Key,
        ChunkEntry Entry,
        long Generation);

    private readonly Dictionary<ChunkKey, ChunkEntry> _chunks = new();
    private readonly Dictionary<GpuPageKey, GpuMeshPage> _gpuPages = new();
    private readonly List<GpuPageKey> _dirtyGpuPageKeys = new();
    private readonly List<(GpuPageKey Key, GpuMeshPage Page)> _visiblePages = new();
    private readonly List<(GpuPageKey Key, GpuMeshPage Page)> _transitionVisiblePages = new();
    private readonly HashSet<GpuPageKey> _visiblePageKeys = new();
    private readonly HashSet<GpuPageKey> _transitionVisiblePageKeys = new();
    private readonly List<GpuDrawRange> _visibleGpuRanges = new(1024);
    private readonly List<GpuSourceGroup> _gpuSourceGroupsScratch = new(16);
    private readonly List<ChunkKey> _inactiveLodChunkScratch = new();
    private readonly List<Candidate> _coarseCandidateScratch = new();
    private readonly List<(Candidate Candidate, ChunkEntry Entry)> _coarseCandidateEntriesScratch = new();
    private readonly List<(GpuPageKey Key, GpuMeshPage Page)> _coarseVisiblePages = new();
    private readonly HashSet<ChunkKey> _coarseCandidateKeys = new();
    private readonly List<GpuPageKey> _inactiveLodPageScratch = new();
    // Whole-world snapshot is retained only for the separate cut-surface path.
    // Ordinary surface builds capture only the requested spatial cell and its halo.
    private IVoxelFieldSource? _worldBuildSnapshot;
    private SparseVoxelField? _snapshotField;
    private long _worldBuildSnapshotVersion = long.MinValue;
    private long _worldBuildSnapshotBaseVersion = long.MinValue;
    private readonly Dictionary<ChunkKey, ChunkGpuHashes> _gpuMeshHashCache = new();

    private readonly Queue<ReadyUpload> _readyUploadQueue = new();
    private readonly ConcurrentQueue<BuildRequest> _buildQueue = new();
    private readonly ConcurrentQueue<BuildCompletion> _completedBuildQueue = new();
    private readonly SemaphoreSlim _buildSignal = new(0);
    private int _batchWakePending;
    private int _pendingBatchWakeTokens;
    private readonly Task[] _workerTasks;
    private int _activeWorkers;
    private int _runningMeshJobs;
    private int _workerStopping;
    private int _renderStep = 1;
    private int _pendingRenderStep;
    private long _pendingRenderStepTimestamp;
    private int CurrentDisplayStep => _displayStep > 0 ? _displayStep : _renderStep;

    private readonly List<Candidate> _candidateScratch = new();
    private readonly List<Candidate> _adaptiveNodeScratch = new(1024);
    private readonly List<Candidate> _baseCandidateScratch = new();
    private readonly List<(Candidate Candidate, ChunkEntry Entry)> _baseCandidateEntriesScratch = new();
    private readonly HashSet<ChunkKey> _baseCandidateKeys = new();
    private readonly HashSet<ChunkKey> _splitChunkKeys = new();
    private readonly HashSet<ChunkKey> _nextSplitChunkKeys = new();
    private readonly HashSet<ChunkKey> _visibleChunkKeys = new();
    private readonly Dictionary<ChunkKey, int> _baseCandidateIndices = new(256);
    private long[] _detailCoverageVolumes = new long[256];
    private bool[] _detailCoverageReady = new bool[256];
    private readonly List<(Candidate Candidate, ChunkEntry Entry)> _candidateEntriesScratch = new();
    private readonly List<Candidate> _neighborCandidateScratch = new();
    private readonly List<(Candidate Candidate, ChunkEntry Entry)> _neighborEntriesScratch = new();
    private readonly HashSet<ChunkKey> _neighborCandidateKeys = new();
    private readonly List<Candidate> _transitionCandidateScratch = new();
    private readonly List<(Candidate Candidate, ChunkEntry Entry)> _transitionEntriesScratch = new();
    private readonly HashSet<ChunkKey> _transitionCandidateKeys = new();
    private readonly Queue<(ChunkKey Key, ChunkEntry Entry)> _evictionQueue = new();
    private readonly List<(ChunkKey Key, ChunkEntry Entry)> _visible = new();
    private readonly List<(ChunkKey Key, ChunkEntry Entry)> _transitionVisible = new();
    private readonly HashSet<ChunkKey> _visibleCandidateKeys = new();
    private int _displayStep;
    private int _minimumVisibleStep = BaseLodStep;
    private long _fallbackRetiredBaseVersion = long.MinValue;
    private int _previousDisplayStep;
    private long _lastLodSwitchTimestamp;
    private bool _lodTransitionActive;
    private float _lodFade;

    private readonly DynamicVoxelFragmentRenderer _dynamicFragments;
    private readonly TerrainPipelineLogger _logger;
    private readonly Dictionary<BuildIdentity, int> _completedBuildCounts = new();

    private readonly Material _material;
    private readonly Shader _shader;
    private readonly int _cutEnabledLocation;
    private readonly int _cutHeightLocation;
    private readonly int _cutSurfacePassLocation;
    private readonly int _cutHatchingLocation;
    private readonly int _surfaceTagDebugLocation;
    private readonly int _sunDirectionLocation;
    private readonly int _ambientLightLocation;
    private readonly int _sunIntensityLocation;
    private readonly int _lodFadeLocation;
    private readonly int _lodRoleLocation;
    private readonly int _mvpLocation;
    private readonly int _modelLocation;

    private TerrainPalette _palette;
    private SparseVoxelField? _observedField;
    private int _paletteVersion;
    private long _frame;
    private bool _disposed;

    private int _requestedCutLayer = int.MinValue;
    private int _stableCutLayer = int.MinValue;
    private int _cutLayerStableFrames;
    private int _cutSurfaceRequestedLayer = int.MinValue;
    private long _cutSurfaceRequestedRevision = long.MinValue;
    private int _cutSurfaceRequestedPaletteVersion = int.MinValue;
    private int _activeCutLayer = int.MinValue;
    private int _cutSurfaceDirty = 1;
    private long _cutSurfaceRetryFrame;
    private long _cutSurfaceRevision;
    private long _cutSurfaceGeneration;
    private CancellationTokenSource? _cutSurfaceCancellation;
    private readonly ConcurrentQueue<CutSurfaceBuildResult> _cutSurfaceCompletions = new();
    private readonly ConcurrentQueue<Task> _cutSurfaceBuildTasks = new();
    private VoxelMeshData[]? _pendingCutSurfaceData;
    private int _pendingCutSurfaceUploadIndex;
    private readonly List<Mesh> _uploadingCutSurfaceMeshes = new(8);
    private Mesh[] _cutSurfaceMeshes = Array.Empty<Mesh>();
    private int _pendingCutSurfaceLayer = int.MinValue;
    private long _pendingCutSurfaceRevision = long.MinValue;
    private int _pendingCutSurfacePaletteVersion = int.MinValue;
    private double _pendingCutSurfaceBuildMilliseconds;
    private long _cutSurfaceReadyRevision = long.MinValue;
    private int _cutSurfaceReadyPaletteVersion = int.MinValue;
    private int _cutSurfaceDrawnLayer = int.MinValue;
    private int _lastCutStateHash = int.MinValue;

    private long _totalBuildRequests;
    private long _totalBuildStarted;
    private long _totalBuildCompleted;
    private long _totalBuildCancelled;
    private long _totalBuildFailed;
    private long _totalStaleResults;
    private long _totalDuplicateRequestAttempts;
    private long _totalQueueSaturated;
    private long _totalRepeatedBuilds;
    private long _totalGpuUploads;
    private long _totalGpuUploadPayloadBytes;
    private long _gpuUploadPayloadBytesLastFrame;
    private long _totalGpuPageBufferCreations;
    private long _totalGpuUnloads;
    private long _totalGpuUploadFailures;
    private long _gpuCapacityVersion;
    private long _totalIdenticalSurfaceSkips;
    private long _totalIdenticalCutSkips;
    private long _totalEmptyChunks;

    public int ActiveRenderCellSize => _minimumVisibleStep;
    public float ActiveVoxelSizeMeters => SparseVoxelField.VoxelSizeMeters * _minimumVisibleStep;
    public float RenderChunkSizeMeters =>
        ChunkCells * _minimumVisibleStep * SparseVoxelField.VoxelSizeMeters;
    public bool IsUsingCoarseLod => false;
    public int Step1ChunksLastFrame { get; private set; }
    public int Step2ChunksLastFrame { get; private set; }
    public int Step4ChunksLastFrame { get; private set; }
    public int Step8ChunksLastFrame { get; private set; }
    public int Step16ChunksLastFrame { get; private set; }
    public int Step32ChunksLastFrame { get; private set; }
    public int Step64ChunksLastFrame { get; private set; }
    public int DrawCallsLastFrame { get; private set; }
    public int VisibleChunksLastFrame { get; private set; }
    public int RebuiltChunks { get; private set; }
    public int RebuiltCutCaps { get; private set; }
    public int LodPrewarmBuilds => 0;

    public double CpuCaptureMillisecondsLastFrame { get; private set; }
    public double GpuUploadMillisecondsLastFrame { get; private set; }
    public int RunningMeshJobs => Volatile.Read(ref _runningMeshJobs);
    public double CpuCaptureMilliseconds => CpuCaptureMillisecondsLastFrame;
    public double GpuUploadMilliseconds => GpuUploadMillisecondsLastFrame;
    public int PendingMeshJobs => _buildQueue.Count;
    public int CompletedMeshResultsPending => _completedBuildQueue.Count;
    public double WorkerBuildMillisecondsLastFrame { get; private set; }
    public double LastWorkerBuildMilliseconds { get; private set; }
    public double LastWorkerQueueWaitMilliseconds { get; private set; }
    public double LastWorkerResultDeliveryMilliseconds { get; private set; }
    public int BuildsCompletedLastFrame { get; private set; }
    public int LastBuildStep { get; private set; } = 1;
    public int LastBuildVertices { get; private set; }
    public int LastBuildTriangles { get; private set; }
    public int GpuUploadsLastFrame { get; private set; }
    public int GpuPageBuffersCreatedLastFrame { get; private set; }
    public long GpuUploadPayloadBytesLastFrame => _gpuUploadPayloadBytesLastFrame;

    public long TotalBuildRequests => _totalBuildRequests;
    public long TotalBuildStarted => _totalBuildStarted;
    public long TotalBuildCompleted => _totalBuildCompleted;
    public long TotalBuildCancelled => _totalBuildCancelled;
    public long TotalBuildFailed => _totalBuildFailed;
    public long TotalStaleResults => _totalStaleResults;
    public long TotalDuplicateRequestAttempts => _totalDuplicateRequestAttempts;
    public long TotalQueueSaturated => _totalQueueSaturated;
    public long TotalRepeatedBuilds => _totalRepeatedBuilds;
    public long TotalGpuUploads => _totalGpuUploads;
    public long TotalGpuUploadPayloadBytes => _totalGpuUploadPayloadBytes;
    public long TotalGpuPageBufferCreations => _totalGpuPageBufferCreations;
    public long TotalGpuUnloads => _totalGpuUnloads;
    public long TotalIdenticalSurfaceSkips => _totalIdenticalSurfaceSkips;
    public long TotalIdenticalCutSkips => _totalIdenticalCutSkips;
    public long TotalEmptyChunks => _totalEmptyChunks;

    public int FrustumCandidatesLastFrame { get; private set; }
    public int MacroFrustumTestsLastFrame { get; private set; }
    public int VisibleMacroRegionsLastFrame { get; private set; }
    public int CandidateOverflowLastFrame { get; private set; }
    public string DiagnosticsLogPath => _logger.LogPath;
    public int VisibleCandidatesLastFrame => _visibleCandidateKeys.Count;
    public int CachedChunks => _chunks.Count;
    public int DynamicFragmentCount => _dynamicFragments.Count;
    public bool IsMergingFragments => _dynamicFragments.IsMerging;

    public VoxelTerrainRenderer(TerrainPalette palette, TerrainPipelineLogger logger)
    {
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dynamicFragments = new DynamicVoxelFragmentRenderer(_logger);

        _shader = LoadShaderFromMemory(VertexShader, FragmentShader);
        if (!IsShaderValid(_shader))
            throw new InvalidOperationException("The 3D voxel surface shader could not be created.");

        _cutEnabledLocation = GetShaderLocation(_shader, "uCutEnabled");
        _cutHeightLocation = GetShaderLocation(_shader, "uCutHeight");
        _cutSurfacePassLocation = GetShaderLocation(_shader, "uCutSurfacePass");
        _cutHatchingLocation = GetShaderLocation(_shader, "uCutHatching");
        _surfaceTagDebugLocation = GetShaderLocation(_shader, "uSurfaceTagDebug");
        _sunDirectionLocation = GetShaderLocation(_shader, "uSunDirection");
        _ambientLightLocation = GetShaderLocation(_shader, "uAmbientLight");
        _sunIntensityLocation = GetShaderLocation(_shader, "uSunIntensity");
        _lodFadeLocation = GetShaderLocation(_shader, "uLodFade");
        _lodRoleLocation = GetShaderLocation(_shader, "uLodRole");
        _mvpLocation = GetShaderLocation(_shader, "mvp");
        _modelLocation = GetShaderLocation(_shader, "matModel");

        if (_cutEnabledLocation < 0 ||
            _cutHeightLocation < 0 ||
            _cutSurfacePassLocation < 0 ||
            _cutHatchingLocation < 0 ||
            _sunDirectionLocation < 0 ||
            _ambientLightLocation < 0 ||
            _sunIntensityLocation < 0 ||
            _lodFadeLocation < 0 ||
            _lodRoleLocation < 0 ||
            _mvpLocation < 0 ||
            _modelLocation < 0)
        {
            UnloadShader(_shader);
            throw new InvalidOperationException("The 3D voxel shader is missing a required uniform.");
        }

        _material = LoadMaterialDefault();
        _material.Shader = _shader;

        int workerCount = WorkerCount;
        _workerTasks = new Task[workerCount];
        _activeWorkers = workerCount;
        for (int i = 0; i < workerCount; i++)
            _workerTasks[i] = Task.Run(WorkerLoopAsync);

        _logger.Write(
            "RENDERER_START",
            $"sourceVoxel={SparseVoxelField.VoxelSizeMeters:0.0}m;renderStep={FixedRenderStep};renderSpacing={SparseVoxelField.VoxelSizeMeters * FixedRenderStep:0.0}m;baseHeightAnchor=1.0m;renderCell={ChunkCells * SparseVoxelField.VoxelSizeMeters * FixedRenderStep:0.0}m;renderMode=fixed;gpuMesh=indexed-pages;columnTraversal=camera-frustum-bounded;chunkCells={ChunkCells};workers={workerCount};build=background-worker-pool;pendingLimit={MaximumPendingMeshJobs};mesher=surface-nets-density;cut=disabled;lod=disabled");
        _logger.Write(RenderLogMode.ErrorsOnly, "VOXEL_RENDERER_READY", $"logPath=\"{_logger.LogPath}\" workers={workerCount} build=background");
    }

    public void SetPalette(TerrainPalette palette)
    {
        ThrowIfDisposed();
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        _paletteVersion++;
        _cutSurfaceRetryFrame = 0;
        Interlocked.Increment(ref _cutSurfaceRevision);
        Interlocked.Exchange(ref _cutSurfaceDirty, 1);
        CancelPendingCutSurfaceBuild();

        foreach (ChunkEntry entry in _chunks.Values)
        {
            entry.SurfaceDirty = true;
            entry.RequestRevision++;
            entry.FailedRevision = int.MinValue;
            InvalidatePendingBuild(entry);
        }
    }

    public void Draw(
        SparseVoxelField field,
        Camera3D camera,
        int viewportWidth,
        int viewportHeight,
        float maximumViewDistanceMeters,
        bool cutEnabled,
        float cutHeightMeters)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(field);
        EnsureFieldSubscription(field);

        // Native 0.2 m density sampling; candidate discovery is camera-local.
        _ = cutEnabled;
        _ = cutHeightMeters;

        _displayStep = FixedRenderStep;
        _renderStep = FixedRenderStep;
        _pendingRenderStep = 0;
        _pendingRenderStepTimestamp = 0;
        _lodTransitionActive = false;
        _lodFade = 0f;
        _minimumVisibleStep = FixedRenderStep;

        long frameStarted = Stopwatch.GetTimestamp();
        float frameTime = Math.Clamp(GetFrameTime(), 0f, 0.05f);
        _dynamicFragments.Update(field, frameTime);

        _frame++;
        RebuiltChunks = 0;
        RebuiltCutCaps = 0;
        CpuCaptureMillisecondsLastFrame = 0d;
        WorkerBuildMillisecondsLastFrame = 0d;
        BuildsCompletedLastFrame = 0;
        GpuUploadsLastFrame = 0;
        GpuPageBuffersCreatedLastFrame = 0;
        _gpuUploadPayloadBytesLastFrame = 0;
        GpuUploadMillisecondsLastFrame = 0d;

        Step1ChunksLastFrame = 0;
        Step2ChunksLastFrame = 0;
        Step4ChunksLastFrame = 0;
        Step8ChunksLastFrame = 0;
        Step16ChunksLastFrame = 0;
        Step32ChunksLastFrame = 0;
        Step64ChunksLastFrame = 0;

        CollectCompletedBuilds(field);

        int frustumTests = 0;
        int macroFrustumTests = 0;
        int visibleMacroRegions = 0;

        // Walk only horizontal cells intersecting the camera frustum, then
        // inspect their dynamic vertical index. Visible cells are kept separate
        // from their one-cell 26-neighbour preparation halo.
        _candidateScratch.Clear();
        CollectVisibleCandidates(
            field,
            camera,
            viewportWidth,
            viewportHeight,
            maximumViewDistanceMeters,
            FixedRenderStep,
            _candidateScratch,
            ref frustumTests,
            ref macroFrustumTests,
            ref visibleMacroRegions);
        _candidateScratch.Sort(static (a, b) =>
            a.DistanceSquared.CompareTo(b.DistanceSquared));

        _visibleCandidateKeys.Clear();
        PrepareCandidateEntries(
            field,
            _candidateScratch,
            _candidateEntriesScratch,
            _visibleCandidateKeys);

        CollectNeighborCandidates(
            field,
            _candidateScratch,
            FixedRenderStep,
            _neighborCandidateScratch,
            _neighborCandidateKeys,
            _visibleCandidateKeys);
        _neighborCandidateScratch.Sort(static (a, b) =>
            a.DistanceSquared.CompareTo(b.DistanceSquared));
        PrepareCandidateEntries(
            field,
            _neighborCandidateScratch,
            _neighborEntriesScratch,
            keys: null);

        CancelUnseenBuilds();
        SignalBuildWorkers();

        FrustumCandidatesLastFrame = frustumTests;
        MacroFrustumTestsLastFrame = macroFrustumTests;
        VisibleMacroRegionsLastFrame = visibleMacroRegions;
        CandidateOverflowLastFrame = 0;
        Step1ChunksLastFrame = _candidateScratch.Count;

        EvictInactiveLodChunks();
        CollectCompletedBuilds(field);

        // Only visible spatial cells contribute draw ranges. The 26-neighbour halo
        // is prepared separately and remains cached without being drawn out of view.
        UploadReadyMeshes();
        RetryPendingGpuUploads();
        UploadDirtyGpuPages();

        double remainingUploadBudget = Math.Max(
            0d,
            GpuUploadBudgetMilliseconds - GpuUploadMillisecondsLastFrame);
        if (remainingUploadBudget > 0d)
            GpuUploadMillisecondsLastFrame +=
                _dynamicFragments.UploadPendingMeshes(remainingUploadBudget);

        _dynamicFragments.ReleaseBakedBodies(
            bounds => AreCachedMeshesCurrent(bounds, field));

        if ((_frame % 600) == 0)
        {
            GetGpuVertexUsage(
                out long gpuPhysicalVertices,
                out long gpuLiveVertices,
                out long gpuPhysicalIndices,
                out long gpuLiveIndices);
            GetGpuFreeRangeSummary(
                out long freeVertices,
                out long largestFreeVertexRange,
                out int vertexFreeRanges,
                out long freeIndices,
                out long largestFreeIndexRange,
                out int indexFreeRanges);
            GetGpuGeometryUsage(
                out long gpuActualVertices,
                out long gpuActualIndices);
            long gpuLiveBytes = EstimateGpuPayloadBytes(gpuActualVertices, gpuActualIndices);
            long gpuReservedBytes = EstimateGpuPayloadBytes(gpuLiveVertices, gpuLiveIndices);
            long gpuPhysicalBytes = EstimateGpuPayloadBytes(gpuPhysicalVertices, gpuPhysicalIndices);
            long gpuFreeBytes = EstimateGpuPayloadBytes(freeVertices, freeIndices);
            string summary =
                $"mode=column-grid cell={SparseVoxelField.SpatialMacroSize * SparseVoxelField.VoxelSizeMeters:0.0}m step={FixedRenderStep} " +
                $"visibleCells={_candidateScratch.Count} neighborCells={_neighborCandidateScratch.Count} " +
                $"columns={macroFrustumTests} frustumTests={frustumTests} cached={_chunks.Count} pending={_buildQueue.Count} " +
                $"gpuVReserved={gpuLiveVertices / 1_000_000d:0.0}/{gpuPhysicalVertices / 1_000_000d:0.0}M " +
                $"gpuVFree={freeVertices / 1_000_000d:0.0}M largest={largestFreeVertexRange / 1_000_000d:0.000}M ranges={vertexFreeRanges} " +
                $"gpuIReserved={gpuLiveIndices / 1_000_000d:0.0}/{gpuPhysicalIndices / 1_000_000d:0.0}M " +
                $"gpuIFree={freeIndices / 1_000_000d:0.0}M largest={largestFreeIndexRange / 1_000_000d:0.000}M ranges={indexFreeRanges} " +
                $"gpuMiB=live:{ToMiB(gpuLiveBytes):0.0}/reserved:{ToMiB(gpuReservedBytes):0.0}/free:{ToMiB(gpuFreeBytes):0.0}/physical:{ToMiB(gpuPhysicalBytes):0.0} " +
                $"uploadMiB={ToMiB(_gpuUploadPayloadBytesLastFrame):0.00}/total:{ToMiB(_totalGpuUploadPayloadBytes):0.0} " +
                $"pageBuffers={GpuPageBuffersCreatedLastFrame}/total:{_totalGpuPageBufferCreations} " +
                $"builds={_totalBuildCompleted}/{_totalBuildRequests} uploads={_totalGpuUploads} unloads={_totalGpuUnloads} uploadFail={_totalGpuUploadFailures}";
            _logger.Write("FRAME_SUMMARY", summary);
            Console.WriteLine($"[TERRAIN][PERF] {summary}");
        }

        float voxelSize = SparseVoxelField.VoxelSizeMeters;
        float widthMeters = field.Width * voxelSize;
        float heightMeters = field.Height * voxelSize;
        float depthMeters = field.Depth * voxelSize;
        float worldRadius = 0.5f * MathF.Sqrt(
            widthMeters * widthMeters +
            heightMeters * heightMeters +
            depthMeters * depthMeters);
        float distanceToOrigin = camera.Position.Length();
        float cameraDistance = Vector3.Distance(camera.Position, camera.Target);
        float nearPlane = Math.Clamp(cameraDistance * 0.002f, 0.02f, 2f);
        Rlgl.SetClipPlanes(
            nearPlane,
            MathF.Max(1000f, distanceToOrigin + worldRadius + 100f));

        _visibleGpuRanges.Clear();
        int drawableChunks = 0;
        foreach ((Candidate candidate, ChunkEntry entry) in _candidateEntriesScratch)
        {
            int rangeCount = _visibleGpuRanges.Count;
            AddVisibleGpuRanges(candidate.Key, entry);
            if (_visibleGpuRanges.Count > rangeCount)
                drawableChunks++;
        }

        BeginMode3D(camera);
        BeginShaderMode(_shader);
        Matrix4x4 view = Rlgl.GetMatrixModelview();
        Matrix4x4 projection = Rlgl.GetMatrixProjection();
        SetShaderValueMatrix(
            _shader,
            _mvpLocation,
            Raymath.MatrixMultiply(view, projection));
        SetShaderValueMatrix(_shader, _modelLocation, Matrix4x4.Identity);
        SetLighting();

        // Always render the complete, uncut terrain surface.
        SetCutShader(false, 0f);
        SetLodShader(-1, 0f);
        int draws = DrawVisibleGpuRanges();
        EndShaderMode();

        _dynamicFragments.Draw(_material);
        EndMode3D();

        DrawCallsLastFrame = draws;
        VisibleChunksLastFrame = drawableChunks;

        if (_logger.IsEnabled(RenderLogMode.FrameSummary))
        {
            GetGpuVertexUsage(
                out long physicalVertices,
                out long reservedVertices,
                out long physicalIndices,
                out long reservedIndices);
            GetGpuGeometryUsage(
                out long actualVertices,
                out long actualIndices);
            long actualGpuBytes = EstimateGpuPayloadBytes(actualVertices, actualIndices);
            long reservedGpuBytes = EstimateGpuPayloadBytes(reservedVertices, reservedIndices);
            long physicalGpuBytes = EstimateGpuPayloadBytes(physicalVertices, physicalIndices);
            _logger.Write(RenderLogMode.FrameSummary, "VOXEL_FRAME",
                $"elapsedMs={Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds:0.000} " +
                $"mode=column-grid cell={SparseVoxelField.SpatialMacroSize * SparseVoxelField.VoxelSizeMeters:0.0}m step={FixedRenderStep} " +
                $"visibleCells={_candidateScratch.Count} neighbors={_neighborCandidateScratch.Count} visible={VisibleChunksLastFrame} " +
                $"draws={DrawCallsLastFrame} cache={_chunks.Count} " +
                $"rebuilt={RebuiltChunks} uploadsFrame={GpuUploadsLastFrame} buildQueue={PendingMeshJobs} " +
                $"gpuVertices={actualVertices}/{reservedVertices}/{physicalVertices} " +
                $"gpuIndices={actualIndices}/{reservedIndices}/{physicalIndices} " +
                $"gpuMiB=live:{ToMiB(actualGpuBytes):0.0}/reserved:{ToMiB(reservedGpuBytes):0.0}/physical:{ToMiB(physicalGpuBytes):0.0} " +
                $"uploadMiB={ToMiB(_gpuUploadPayloadBytesLastFrame):0.00}/total:{ToMiB(_totalGpuUploadPayloadBytes):0.0} " +
                $"pageBuffers={GpuPageBuffersCreatedLastFrame}/total:{_totalGpuPageBufferCreations} " +
                $"uploads={_totalGpuUploads} unloads={_totalGpuUnloads} " +
                $"captureMs={CpuCaptureMillisecondsLastFrame:0.00} gpuMs={GpuUploadMillisecondsLastFrame:0.00}");
        }
    }

    private void CollectAdaptiveCandidates(
        SparseVoxelField field,
        Camera3D camera,
        int viewportHeight,
        List<Candidate> roots,
        List<Candidate> leaves)
    {
        leaves.Clear();
        _adaptiveNodeScratch.Clear();
        _nextSplitChunkKeys.Clear();
        foreach (Candidate root in roots)
            _adaptiveNodeScratch.Add(root);

        for (int nodeIndex = 0; nodeIndex < _adaptiveNodeScratch.Count; nodeIndex++)
        {
            Candidate node = _adaptiveNodeScratch[nodeIndex];
            ChunkKey key = node.Key;
            if (key.Step <= MinimumDetailStep)
            {
                if (key.Step < BaseLodStep) leaves.Add(node);
                continue;
            }

            float distance = DistanceToChunkBounds(camera.Position, field, key);
            float projectedVoxel = GetPixelsPerVoxel(camera, viewportHeight, distance) * key.Step;
            bool wasSplit = _splitChunkKeys.Contains(key);
            bool split = projectedVoxel > (wasSplit ? 0.62f : 0.95f);
            if (!split)
            {
                if (key.Step < BaseLodStep) leaves.Add(node);
                continue;
            }

            int childStep = key.Step >> 1;
            int childSpan = ChunkCells * childStep;
            int firstChildX = key.X * 2;
            int firstChildY = key.Y * 2;
            int firstChildZ = key.Z * 2;
            int childCount = 0;
            for (int dy = 0; dy < 2; dy++)
            for (int dz = 0; dz < 2; dz++)
            for (int dx = 0; dx < 2; dx++)
            {
                int x = firstChildX + dx;
                int y = firstChildY + dy;
                int z = firstChildZ + dz;
                if (x * childSpan < field.Width &&
                    y * childSpan < field.Height &&
                    z * childSpan < field.Depth)
                    childCount++;
            }

            if (_adaptiveNodeScratch.Count + childCount > MaximumAdaptiveNodes)
            {
                if (key.Step < BaseLodStep) leaves.Add(node);
                continue;
            }

            _nextSplitChunkKeys.Add(key);
            for (int dy = 0; dy < 2; dy++)
            for (int dz = 0; dz < 2; dz++)
            for (int dx = 0; dx < 2; dx++)
            {
                ChunkKey child = new(
                    firstChildX + dx,
                    firstChildY + dy,
                    firstChildZ + dz,
                    childStep);
                if (child.X * childSpan >= field.Width ||
                    child.Y * childSpan >= field.Height ||
                    child.Z * childSpan >= field.Depth)
                    continue;

                _adaptiveNodeScratch.Add(CreateCandidate(field, child, camera.Position));
            }
        }

        _splitChunkKeys.Clear();
        foreach (ChunkKey key in _nextSplitChunkKeys)
            _splitChunkKeys.Add(key);

        leaves.Sort(static (a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
    }

    private static ChunkKey GetBaseAncestor(ChunkKey key)
    {
        int scale = BaseLodStep / key.Step;
        return new ChunkKey(
            key.X / scale,
            key.Y / scale,
            key.Z / scale,
            BaseLodStep);
    }

    private static long GetChunkVolume(SparseVoxelField field, ChunkKey key)
    {
        int span = ChunkCells * key.Step;
        int originX = key.X * span;
        int originY = key.Y * span;
        int originZ = key.Z * span;
        int sizeX = Math.Clamp(field.Width - originX, 0, span);
        int sizeY = Math.Clamp(field.Height - originY, 0, span);
        int sizeZ = Math.Clamp(field.Depth - originZ, 0, span);
        return (long)sizeX * sizeY * sizeZ;
    }

    private static Candidate CreateCandidate(
        SparseVoxelField field,
        ChunkKey key,
        Vector3 cameraPosition)
    {
        int span = ChunkCells * key.Step;
        int originX = key.X * span;
        int originY = key.Y * span;
        int originZ = key.Z * span;
        int sizeX = Math.Min(span, field.Width - originX);
        int sizeY = Math.Min(span, field.Height - originY);
        int sizeZ = Math.Min(span, field.Depth - originZ);
        float voxelSize = SparseVoxelField.VoxelSizeMeters;
        Vector3 center = new(
            (originX + sizeX * 0.5f) * voxelSize,
            (originY + sizeY * 0.5f) * voxelSize,
            (originZ + sizeZ * 0.5f) * voxelSize);
        float halfX = sizeX * voxelSize * 0.5f;
        float halfY = sizeY * voxelSize * 0.5f;
        float halfZ = sizeZ * voxelSize * 0.5f;
        float radius = MathF.Sqrt(halfX * halfX + halfY * halfY + halfZ * halfZ);
        return new Candidate(key, center, radius, Vector3.DistanceSquared(center, cameraPosition));
    }

    private static float DistanceToChunkBounds(
        Vector3 point,
        SparseVoxelField field,
        ChunkKey key)
    {
        int span = ChunkCells * key.Step;
        float voxelSize = SparseVoxelField.VoxelSizeMeters;
        float minX = key.X * span * voxelSize;
        float minY = key.Y * span * voxelSize;
        float minZ = key.Z * span * voxelSize;
        float maxX = Math.Min((key.X + 1) * span, field.Width) * voxelSize;
        float maxY = Math.Min((key.Y + 1) * span, field.Height) * voxelSize;
        float maxZ = Math.Min((key.Z + 1) * span, field.Depth) * voxelSize;
        float dx = MathF.Max(MathF.Max(minX - point.X, 0f), point.X - maxX);
        float dy = MathF.Max(MathF.Max(minY - point.Y, 0f), point.Y - maxY);
        float dz = MathF.Max(MathF.Max(minZ - point.Z, 0f), point.Z - maxZ);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static float GetPixelsPerVoxel(Camera3D camera, int viewportHeight, float distance)
    {
        float fovy = float.IsFinite(camera.FovY)
            ? Math.Clamp(camera.FovY, 1f, 175f)
            : 45f;
        float pixelsPerMeter = Math.Max(1, viewportHeight) /
            (2f * MathF.Max(distance, 12f) * MathF.Tan(fovy * (MathF.PI / 360f)));
        return pixelsPerMeter * SparseVoxelField.VoxelSizeMeters;
    }

    private void CollectCachedVisibleCandidates(
        SparseVoxelField field,
        Camera3D camera,
        int renderStep,
        List<Candidate> candidates,
        List<(Candidate Candidate, ChunkEntry Entry)> entries,
        HashSet<ChunkKey> keys)
    {
        candidates.Clear();
        entries.Clear();
        keys.Clear();

        float voxelSize = SparseVoxelField.VoxelSizeMeters;
        Vector3 cameraPosition = camera.Position;

        foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
        {
            if (key.Step != renderStep || !entry.Built)
                continue;

            int chunkSpan = ChunkCells * renderStep;
            int originX = key.X * chunkSpan;
            int originY = key.Y * chunkSpan;
            int originZ = key.Z * chunkSpan;
            int sizeX = Math.Min(chunkSpan, field.Width - originX);
            int sizeY = Math.Min(chunkSpan, field.Height - originY);
            int sizeZ = Math.Min(chunkSpan, field.Depth - originZ);

            Vector3 center = new(
                (originX + sizeX * 0.5f) * voxelSize,
                (originY + sizeY * 0.5f) * voxelSize,
                (originZ + sizeZ * 0.5f) * voxelSize);
            float halfX = sizeX * voxelSize * 0.5f;
            float halfY = sizeY * voxelSize * 0.5f;
            float halfZ = sizeZ * voxelSize * 0.5f;
            float radius = MathF.Sqrt(
                halfX * halfX + halfY * halfY + halfZ * halfZ);

            Candidate candidate = new(
                key, center, radius,
                Vector3.DistanceSquared(center, cameraPosition));
            entries.Add((candidate, entry));
            keys.Add(key);
            entry.LastSeenFrame = _frame;
        }

        entries.Sort(static (a, b) =>
            a.Candidate.DistanceSquared.CompareTo(b.Candidate.DistanceSquared));
        candidates.Clear();
        foreach ((Candidate candidate, ChunkEntry _) in entries)
            candidates.Add(candidate);
    }

    

    private static GpuPageKey GetGpuPageKey(ChunkKey key) => new(key.Step);

    private static int GetGpuRegionVertexCapacity(int vertexCount)
    {
        if (vertexCount <= 0) return 0;
        int reserve = Math.Max(64, vertexCount / 32);
        return Math.Min(GpuPageBufferVertices, checked(vertexCount + reserve));
    }

    private static int GetGpuRegionIndexCapacity(int indexCount)
    {
        if (indexCount <= 0) return 0;
        int reserve = Math.Max(96, indexCount / 32);
        int capacity = Math.Min(
            GpuPageBufferIndices,
            checked(indexCount + reserve));
        return checked(((capacity + 2) / 3) * 3);
    }

    private bool HasCachedSurface(ChunkKey key)
    {
        GpuPageKey pageKey = GetGpuPageKey(key);
        return _gpuPages.TryGetValue(pageKey, out GpuMeshPage? page) &&
            page.Regions.TryGetValue(key, out GpuMeshRegion[]? regions) &&
            regions.Length > 0;
    }

    private static int ExpectedChunkCount(SparseVoxelField field, int step)
    {
        int span = ChunkCells * step;
        long count = (long)DivideRoundUp(field.Width, span) *
            DivideRoundUp(field.Height, span) *
            DivideRoundUp(field.Depth, span);
        return checked((int)count);
    }

    private bool HasCompleteCachedLod(
        List<(Candidate Candidate, ChunkEntry Entry)> entries,
        SparseVoxelField field,
        int step,
        out int readyCount)
    {
        readyCount = 0;
        int expected = ExpectedChunkCount(field, step);
        foreach ((Candidate _, ChunkEntry entry) in entries)
            if (entry.Built)
                readyCount++;
        return entries.Count == expected && readyCount == expected;
    }

    private bool AreLodCandidatesReady(
        List<(Candidate Candidate, ChunkEntry Entry)> entries,
        SparseVoxelField field,
        out int readyCount)
    {
        readyCount = 0;
        int expected = ExpectedChunkCount(field, _renderStep);
        foreach ((Candidate candidate, ChunkEntry entry) in entries)
        {
            bool ready = entry.Built &&
                !entry.SurfaceDirty &&
                !entry.HasPendingSurface &&
                !entry.BuildQueued &&
                entry.RunningBuild == null &&
                !entry.ReadyBuild.HasValue &&
                entry.BaseVersion == field.BaseVersion &&
                entry.PaletteVersion == _paletteVersion &&
                entry.FailedRevision != entry.RequestRevision;
            if (ready) readyCount++;
        }
        return entries.Count == expected && readyCount == expected;
    }

    private void MarkGpuPageDirty(ChunkKey key)
    {
        GpuPageKey pageKey = GetGpuPageKey(key);
        if (!_gpuPages.TryGetValue(pageKey, out GpuMeshPage? page))
        {
            page = new GpuMeshPage();
            _gpuPages.Add(pageKey, page);
        }

        if (page.Dirty) return;
        page.Dirty = true;
        _dirtyGpuPageKeys.Add(pageKey);
    }

    private void QueueSurfacePageUpdate(
        ChunkKey key,
        ChunkEntry entry,
        VoxelMeshData[] surface,
        ulong hash,
        BuildRequest request)
    {
        if (entry.HasPendingSurface) ReturnMeshData(entry.PendingSurface);
        entry.PendingSurface = surface;
        entry.HasPendingSurface = true;
        entry.PendingSurfaceHash = hash;
        entry.PendingSurfaceBaseVersion = request.BaseVersion;
        entry.PendingSurfacePaletteVersion = request.PaletteVersion;
        entry.PendingSurfaceCutLayer = request.CutLayer;
        entry.SurfaceDirty = true;
        MarkGpuPageDirty(key);
    }

    private static GpuMeshBuffer CreateGpuBuffer(int vertexCapacity, int indexCapacity)
    {
        Mesh mesh = new(vertexCapacity, indexCapacity / 3);
        try
        {
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords2();
            mesh.AllocColors();
            mesh.AllocIndices();
            mesh.VerticesAs<Vector3>().Clear();
            mesh.NormalsAs<Vector3>().Clear();
            mesh.TexCoords2As<Vector2>().Clear();
            mesh.ColorsAs<byte>().Clear();
            mesh.IndicesAs<ushort>().Clear();
            UploadMesh(ref mesh, false);
            return new GpuMeshBuffer(mesh, vertexCapacity, indexCapacity);
        }
        catch
        {
            if (mesh.VaoId != 0) UnloadMesh(mesh);
            throw;
        }
    }

    private static int GetGpuBufferCapacity(
        int required,
        int available,
        int minimum,
        bool indices)
    {
        if (required <= 0 || available < required)
            return 0;

        int capacity = Math.Min(available, minimum);
        while (capacity < required)
            capacity = capacity <= available / 2 ? capacity * 2 : available;

        if (indices)
            capacity = Math.Min(available, checked(((capacity + 2) / 3) * 3));

        return capacity >= required ? capacity : 0;
    }

    private static bool CanReserveRange(
        List<GpuFreeRange> freeRanges,
        int reservedCount,
        int totalCapacity,
        int required)
    {
        if (required <= 0) return false;
        if (reservedCount <= totalCapacity - required)
            return true;

        for (int i = 0; i < freeRanges.Count; i++)
            if (freeRanges[i].Capacity >= required)
                return true;

        return false;
    }

    private static int ReserveRange(
        List<GpuFreeRange> freeRanges,
        ref int reservedCount,
        int required)
    {
        int bestIndex = -1;
        int bestCapacity = int.MaxValue;
        for (int i = 0; i < freeRanges.Count; i++)
        {
            int capacity = freeRanges[i].Capacity;
            if (capacity >= required && capacity < bestCapacity)
            {
                bestIndex = i;
                bestCapacity = capacity;
            }
        }

        if (bestIndex >= 0)
        {
            GpuFreeRange range = freeRanges[bestIndex];
            int offset = range.Offset;
            if (range.Capacity == required)
                freeRanges.RemoveAt(bestIndex);
            else
                freeRanges[bestIndex] = new GpuFreeRange(
                    range.Offset + required,
                    range.Capacity - required);
            return offset;
        }

        int tail = reservedCount;
        reservedCount = checked(reservedCount + required);
        return tail;
    }

    private static void ReleaseRange(
        List<GpuFreeRange> freeRanges,
        ref int reservedCount,
        int offset,
        int capacity)
    {
        if (capacity <= 0) return;

        int insert = 0;
        while (insert < freeRanges.Count && freeRanges[insert].Offset < offset)
            insert++;

        if (insert > 0)
        {
            GpuFreeRange left = freeRanges[insert - 1];
            if (left.Offset + left.Capacity == offset)
            {
                offset = left.Offset;
                capacity += left.Capacity;
                freeRanges.RemoveAt(--insert);
            }
        }

        if (insert < freeRanges.Count)
        {
            GpuFreeRange right = freeRanges[insert];
            if (offset + capacity == right.Offset)
            {
                capacity += right.Capacity;
                freeRanges.RemoveAt(insert);
            }
        }

        freeRanges.Insert(insert, new GpuFreeRange(offset, capacity));

        while (freeRanges.Count > 0)
        {
            int lastIndex = freeRanges.Count - 1;
            GpuFreeRange last = freeRanges[lastIndex];
            if (last.Offset + last.Capacity != reservedCount)
                break;
            reservedCount = last.Offset;
            freeRanges.RemoveAt(lastIndex);
        }
    }

    private GpuMeshRegion AllocateGpuRegion(
        GpuMeshPage page,
        int vertexCapacity,
        int indexCapacity,
        int vertexCount,
        int indexCount)
    {
        if (vertexCapacity <= 0 || indexCapacity <= 0 ||
            vertexCapacity > GpuPageBufferVertices ||
            indexCapacity > GpuPageBufferIndices)
            throw new InvalidOperationException("Indexed mesh region exceeds GPU buffer limits.");

        if ((long)page.ReservedVertexCount + vertexCapacity > MaximumWorldMeshVertices ||
            (long)page.ReservedIndexCount + indexCapacity > MaximumWorldMeshIndices)
            throw new InvalidOperationException(
                $"LOD page exceeds indexed geometry budget ({MaximumWorldMeshVertices:N0} vertices).");

        for (int bufferIndex = 0; bufferIndex < page.Buffers.Count; bufferIndex++)
        {
            GpuMeshBuffer buffer = page.Buffers[bufferIndex];
            if (!CanReserveRange(
                    buffer.FreeVertexRanges,
                    buffer.ReservedVertexCount,
                    buffer.VertexCapacity,
                    vertexCapacity) ||
                !CanReserveRange(
                    buffer.FreeIndexRanges,
                    buffer.ReservedIndexCount,
                    buffer.IndexCapacity,
                    indexCapacity))
                continue;

            int vertexOffset = ReserveRange(
                buffer.FreeVertexRanges,
                ref buffer.ReservedVertexCount,
                vertexCapacity);
            int indexOffset = ReserveRange(
                buffer.FreeIndexRanges,
                ref buffer.ReservedIndexCount,
                indexCapacity);

            page.ReservedVertexCount += vertexCapacity;
            page.ReservedIndexCount += indexCapacity;
            return new GpuMeshRegion(
                bufferIndex,
                vertexOffset,
                vertexCapacity,
                indexOffset,
                indexCapacity,
                vertexCount,
                indexCount);
        }

        int pageVertexAvailable = MaximumWorldMeshVertices - page.AllocatedVertexCount;
        int pageIndexAvailable = MaximumWorldMeshIndices - page.AllocatedIndexCount;
        GetGpuVertexUsage(
            out long totalPhysicalVertices,
            out _,
            out long totalPhysicalIndices,
            out _);
        int globalVertexAvailable = (int)Math.Clamp(
            MaximumTotalGpuPageVertices - totalPhysicalVertices,
            0L, int.MaxValue);
        int globalIndexAvailable = (int)Math.Clamp(
            MaximumTotalGpuPageIndices - totalPhysicalIndices,
            0L, int.MaxValue);

        int vertexBufferCapacity = GetGpuBufferCapacity(
            vertexCapacity,
            Math.Min(GpuPageBufferVertices,
                Math.Min(pageVertexAvailable, globalVertexAvailable)),
            4096,
            indices: false);
        int indexBufferCapacity = GetGpuBufferCapacity(
            indexCapacity,
            Math.Min(GpuPageBufferIndices,
                Math.Min(pageIndexAvailable, globalIndexAvailable)),
            6144,
            indices: true);

        if (vertexBufferCapacity < vertexCapacity ||
            indexBufferCapacity < indexCapacity)
        {
            bool pageLimited = pageVertexAvailable < vertexCapacity ||
                pageIndexAvailable < indexCapacity;
            throw new InvalidOperationException(
                pageLimited
                    ? "No reusable GPU page range or physical capacity remains."
                    : "No global GPU page capacity remains.");
        }

        GpuMeshBuffer nextBuffer = CreateGpuBuffer(
            vertexBufferCapacity,
            indexBufferCapacity);
        page.Buffers.Add(nextBuffer);
        page.AllocatedVertexCount += vertexBufferCapacity;
        page.AllocatedIndexCount += indexBufferCapacity;

        nextBuffer.ReservedVertexCount = vertexCapacity;
        nextBuffer.ReservedIndexCount = indexCapacity;
        page.ReservedVertexCount += vertexCapacity;
        page.ReservedIndexCount += indexCapacity;
        GpuPageBuffersCreatedLastFrame++;
        _totalGpuPageBufferCreations++;

        return new GpuMeshRegion(
            page.Buffers.Count - 1,
            0,
            vertexCapacity,
            0,
            indexCapacity,
            vertexCount,
            indexCount);
    }

    private void BuildGpuSourceGroups(VoxelMeshData[] data)
    {
        _gpuSourceGroupsScratch.Clear();

        int firstSource = -1;
        int sourceCount = 0;
        int vertexCount = 0;
        int indexCount = 0;

        for (int i = 0; i < data.Length; i++)
        {
            VoxelMeshData source = data[i];
            if (source.VertexCount <= 0 || source.IndexCount <= 0)
                continue;

            if (source.VertexCount > GpuPageBufferVertices ||
                source.IndexCount > GpuPageBufferIndices)
                throw new InvalidOperationException(
                    "Surface packet exceeds indexed GPU page limits.");

            if (sourceCount > 0 &&
                (vertexCount + source.VertexCount > GpuPageBufferVertices ||
                 indexCount + source.IndexCount > GpuPageBufferIndices))
            {
                _gpuSourceGroupsScratch.Add(new GpuSourceGroup(
                    firstSource, sourceCount, vertexCount, indexCount));
                firstSource = -1;
                sourceCount = 0;
                vertexCount = 0;
                indexCount = 0;
            }

            if (sourceCount == 0)
                firstSource = i;

            sourceCount++;
            vertexCount += source.VertexCount;
            indexCount += source.IndexCount;
        }

        if (sourceCount > 0)
            _gpuSourceGroupsScratch.Add(new GpuSourceGroup(
                firstSource, sourceCount, vertexCount, indexCount));
    }

    private bool CanUpdateGpuRegions(
        GpuMeshRegion[] regions,
        List<GpuSourceGroup> groups)
    {
        if (regions.Length != groups.Count)
            return false;

        for (int i = 0; i < groups.Count; i++)
        {
            GpuSourceGroup group = groups[i];
            GpuMeshRegion region = regions[i];
            if (group.VertexCount > region.VertexCapacity ||
                group.IndexCount > region.IndexCapacity)
                return false;
        }

        return true;
    }

    private GpuMeshRegion[] AppendGpuRegions(
        GpuMeshPage page,
        VoxelMeshData[] data)
    {
        List<GpuSourceGroup> groups = _gpuSourceGroupsScratch;
        GpuMeshRegion[] regions = new GpuMeshRegion[groups.Count];
        int originalBufferCount = page.Buffers.Count;
        int allocatedCount = 0;

        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                GpuSourceGroup group = groups[i];
                int vertexCapacity = GetGpuRegionVertexCapacity(group.VertexCount);
                int indexCapacity = GetGpuRegionIndexCapacity(group.IndexCount);
                GpuMeshRegion region = AllocateGpuRegion(
                    page,
                    vertexCapacity,
                    indexCapacity,
                    group.VertexCount,
                    group.IndexCount);
                regions[i] = region;
                allocatedCount++;

                GpuMeshBuffer buffer = page.Buffers[region.BufferIndex];
                VoxelChunkMesher.UpdateIndexedMesh(
                    ref buffer.Mesh,
                    region.VertexOffset,
                    region.VertexCapacity,
                    region.IndexOffset,
                    region.IndexCapacity,
                    data,
                    group.FirstSource,
                    group.SourceCount);
            }

            return regions;
        }
        catch
        {
            // Roll back the whole append transaction. Ranges released here were
            // acquired by this same attempt, so this does not create new capacity.
            for (int i = allocatedCount - 1; i >= 0; i--)
                ReleaseGpuRegion(page, regions[i], notifyWaiters: false);

            // Buffers created by the failed transaction have no committed regions.
            // Destroy them instead of retaining empty VRAM pages after an OOM.
            while (page.Buffers.Count > originalBufferCount)
            {
                int last = page.Buffers.Count - 1;
                GpuMeshBuffer buffer = page.Buffers[last];
                if (buffer.ReservedVertexCount != 0 || buffer.ReservedIndexCount != 0)
                    throw new InvalidOperationException("GPU append rollback left a reserved buffer.");

                page.AllocatedVertexCount -= buffer.VertexCapacity;
                page.AllocatedIndexCount -= buffer.IndexCapacity;
                buffer.Dispose();
                page.Buffers.RemoveAt(last);
                _totalGpuUnloads++;
            }

            throw;
        }
    }

    private void ReleaseGpuRegion(
        GpuMeshPage page,
        GpuMeshRegion region,
        bool notifyWaiters = true)
    {
        if (region.VertexCapacity <= 0 ||
            (uint)region.BufferIndex >= (uint)page.Buffers.Count)
            return;

        GpuMeshBuffer buffer = page.Buffers[region.BufferIndex];
        ReleaseRange(
            buffer.FreeVertexRanges,
            ref buffer.ReservedVertexCount,
            region.VertexOffset,
            region.VertexCapacity);
        ReleaseRange(
            buffer.FreeIndexRanges,
            ref buffer.ReservedIndexCount,
            region.IndexOffset,
            region.IndexCapacity);

        page.ReservedVertexCount -= region.VertexCapacity;
        page.ReservedIndexCount -= region.IndexCapacity;
        if (notifyWaiters)
            page.CapacityVersion++;
    }

    private void ReleaseGpuRegions(GpuMeshPage page, GpuMeshRegion[] regions)
    {
        for (int i = 0; i < regions.Length; i++)
            ReleaseGpuRegion(page, regions[i]);
    }

    private void AddVisibleGpuRanges(ChunkKey key, ChunkEntry entry)
    {
        if (!entry.Built ||
            !_gpuPages.TryGetValue(GetGpuPageKey(key), out GpuMeshPage? page) ||
            page.Dirty ||
            !page.Regions.TryGetValue(key, out GpuMeshRegion[]? regions))
            return;

        foreach (GpuMeshRegion region in regions)
        {
            if (region.IndexCount <= 0 ||
                (uint)region.BufferIndex >= (uint)page.Buffers.Count)
                continue;

            _visibleGpuRanges.Add(new GpuDrawRange(
                page.Buffers[region.BufferIndex],
                key.Step,
                region.IndexOffset,
                region.IndexCount));
        }
    }

    private unsafe int DrawVisibleGpuRanges()
    {
        if (_visibleGpuRanges.Count == 0)
            return 0;

        _visibleGpuRanges.Sort(static (a, b) =>
        {
            int bufferOrder = a.Buffer.Mesh.VaoId.CompareTo(b.Buffer.Mesh.VaoId);
            return bufferOrder != 0
                ? bufferOrder
                : a.IndexOffset.CompareTo(b.IndexOffset);
        });

        bool vertexArrayBound = false;
        uint currentVao = 0;
        int draws = 0;

        try
        {
            int index = 0;
            while (index < _visibleGpuRanges.Count)
            {
                GpuDrawRange first = _visibleGpuRanges[index];
                uint vao = first.Buffer.Mesh.VaoId;
                if (!vertexArrayBound || currentVao != vao)
                {
                    if (vertexArrayBound)
                        Rlgl.DisableVertexArray();

                    if (!Rlgl.EnableVertexArray(vao))
                        throw new InvalidOperationException(
                            $"Could not bind indexed terrain VAO {vao}.");

                    vertexArrayBound = true;
                    currentVao = vao;
                }

                    int start = first.IndexOffset;
                int count = first.IndexCount;
                index++;

                while (index < _visibleGpuRanges.Count)
                {
                    GpuDrawRange next = _visibleGpuRanges[index];
                    if (next.Buffer.Mesh.VaoId != vao ||
                        next.Step != first.Step ||
                        next.IndexOffset != start + count)
                        break;

                    count += next.IndexCount;
                    index++;
                }

                Rlgl.DrawVertexArrayElements(start, count, null);
                draws++;
            }
        }
        finally
        {
            if (vertexArrayBound)
                Rlgl.DisableVertexArray();
            }

        return draws;
    }

    private void RequestCutSurfaceBuild(SparseVoxelField field, int layer)
    {
        if ((uint)layer > (uint)field.Height)
            return;

        CancelPendingCutSurfaceBuild();

        long generation = Interlocked.Increment(ref _cutSurfaceGeneration);
        long revision = Interlocked.Read(ref _cutSurfaceRevision);
        IVoxelFieldSource snapshot = GetWorldBuildSnapshot(field);
        long sourceVersion = _worldBuildSnapshotVersion;
        long baseVersion = _worldBuildSnapshotBaseVersion;
        int paletteVersion = _paletteVersion;
        TerrainPalette palette = _palette;
        CancellationTokenSource cancellation = new();
        CancellationToken token = cancellation.Token;

        _cutSurfaceRequestedLayer = layer;
        _cutSurfaceRequestedRevision = revision;
        _cutSurfaceRequestedPaletteVersion = paletteVersion;
        _cutSurfaceCancellation = cancellation;
        Interlocked.Exchange(ref _cutSurfaceDirty, 0);

        _logger.Write(
            RenderLogMode.FrameSummary,
            "CUT_SURFACE_BUILD_REQUEST",
            $"layer={layer} step={MinimumDetailStep} generation={generation} " +
            $"revision={revision} source={sourceVersion} base={baseVersion} palette={paletteVersion}");

        Task task = Task.Run(() =>
        {
            VoxelMeshData[] meshes = Array.Empty<VoxelMeshData>();
            try
            {
                long started = Stopwatch.GetTimestamp();
                SurfacePacket[] packets = TerrainSurfaceMesher.BuildCutSurfaceData(
                    snapshot,
                    layer,
                    MinimumDetailStep,
                    token,
                    sourceVersion,
                    baseVersion,
                    revision);
                try
                {
                    meshes = VoxelChunkMesher.AdaptSurfacePackets(packets, palette, token);
                }
                finally
                {
                    foreach (SurfacePacket packet in packets)
                        packet.ReturnCpuArrays();
                }
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                if (generation != Volatile.Read(ref _cutSurfaceGeneration))
                    return;

                _cutSurfaceCompletions.Enqueue(new CutSurfaceBuildResult(
                    generation,
                    layer,
                    revision,
                    paletteVersion,
                    meshes,
                    elapsed,
                    null));
                meshes = Array.Empty<VoxelMeshData>();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                if (generation == Volatile.Read(ref _cutSurfaceGeneration))
                {
                    _cutSurfaceCompletions.Enqueue(new CutSurfaceBuildResult(
                        generation,
                        layer,
                        revision,
                        paletteVersion,
                        Array.Empty<VoxelMeshData>(),
                        0d,
                        exception));
                }
            }
            finally
            {
                ReturnMeshData(meshes);
                cancellation.Dispose();
            }
        });
        _cutSurfaceBuildTasks.Enqueue(task);
    }

    private void CancelPendingCutSurfaceBuild()
    {
        Interlocked.Increment(ref _cutSurfaceGeneration);
        _cutSurfaceRetryFrame = 0;

        if (_cutSurfaceCancellation != null)
        {
            try { _cutSurfaceCancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            _cutSurfaceCancellation = null;
        }

        if (_pendingCutSurfaceData != null)
        {
            ReturnMeshData(_pendingCutSurfaceData);
            _pendingCutSurfaceData = null;
        }

        _pendingCutSurfaceUploadIndex = 0;
        _pendingCutSurfaceLayer = int.MinValue;
        _pendingCutSurfaceRevision = long.MinValue;
        _pendingCutSurfacePaletteVersion = int.MinValue;
        _pendingCutSurfaceBuildMilliseconds = 0d;
        _cutSurfaceRequestedLayer = int.MinValue;
        _cutSurfaceRequestedRevision = long.MinValue;
        _cutSurfaceRequestedPaletteVersion = int.MinValue;

        foreach (Mesh mesh in _uploadingCutSurfaceMeshes)
        {
            if (mesh.VaoId != 0)
            {
                UnloadMesh(mesh);
                _totalGpuUnloads++;
            }
        }
        _uploadingCutSurfaceMeshes.Clear();

        while (_cutSurfaceCompletions.TryDequeue(out CutSurfaceBuildResult completion))
            ReturnMeshData(completion.Meshes);
    }

    private void ProcessCutSurfaceCompletions()
    {
        while (_cutSurfaceCompletions.TryDequeue(out CutSurfaceBuildResult result))
        {
            bool current = result.Generation == Volatile.Read(ref _cutSurfaceGeneration) &&
                result.Layer == _cutSurfaceRequestedLayer &&
                result.Revision == Interlocked.Read(ref _cutSurfaceRevision) &&
                result.PaletteVersion == _paletteVersion;

            if (!current)
            {
                ReturnMeshData(result.Meshes);
                if (result.Revision != Interlocked.Read(ref _cutSurfaceRevision))
                    Interlocked.Exchange(ref _cutSurfaceDirty, 1);
                continue;
            }

            if (result.Error != null)
            {
                ReturnMeshData(result.Meshes);
                _cutSurfaceRequestedLayer = int.MinValue;
                _cutSurfaceRequestedRevision = long.MinValue;
                _cutSurfaceRequestedPaletteVersion = int.MinValue;
                Interlocked.Exchange(ref _cutSurfaceDirty, 1);
                _cutSurfaceRetryFrame = _frame + 120;
                _logger.Error(
                    "CUT_SURFACE_BUILD_FAILED",
                    $"layer={result.Layer} generation={result.Generation} retryFrame={_cutSurfaceRetryFrame} error={result.Error}");
                continue;
            }

            if (_pendingCutSurfaceData != null)
                ReturnMeshData(_pendingCutSurfaceData);

            _pendingCutSurfaceData = result.Meshes;
            _pendingCutSurfaceUploadIndex = 0;
            _pendingCutSurfaceLayer = result.Layer;
            _pendingCutSurfaceRevision = result.Revision;
            _pendingCutSurfacePaletteVersion = result.PaletteVersion;
            _pendingCutSurfaceBuildMilliseconds = result.BuildMilliseconds;

            _logger.Write(
                RenderLogMode.FrameSummary,
                "CUT_SURFACE_BUILD_READY",
                $"layer={result.Layer} meshes={result.Meshes.Length} " +
                $"vertices={SumVertices(result.Meshes)} triangles={SumTriangles(result.Meshes)} " +
                $"buildMs={result.BuildMilliseconds:0.000} revision={result.Revision}");
        }
    }

    private double UploadPendingCutSurfaceMeshes(double budgetMilliseconds)
    {
        VoxelMeshData[]? data = _pendingCutSurfaceData;
        if (data == null)
            return 0d;

        Stopwatch timer = Stopwatch.StartNew();
        int firstUploadIndex = _pendingCutSurfaceUploadIndex;
        try
        {
            while (_pendingCutSurfaceUploadIndex < data.Length &&
                (_pendingCutSurfaceUploadIndex == firstUploadIndex ||
                 timer.Elapsed.TotalMilliseconds < budgetMilliseconds))
            {
                int index = _pendingCutSurfaceUploadIndex++;
                VoxelMeshData source = data[index];
                try
                {
                    Mesh mesh = VoxelChunkMesher.UploadOne(source);
                    _uploadingCutSurfaceMeshes.Add(mesh);
                    GpuUploadsLastFrame++;
                    _totalGpuUploads++;
                }
                finally
                {
                    source.ReturnCpuArrays();
                }
            }

            if (_pendingCutSurfaceUploadIndex >= data.Length)
                CommitPendingCutSurfaceMeshes();
        }
        catch (Exception exception)
        {
            ReturnMeshData(data);
            _pendingCutSurfaceData = null;
            _pendingCutSurfaceUploadIndex = 0;

            foreach (Mesh mesh in _uploadingCutSurfaceMeshes)
            {
                if (mesh.VaoId == 0)
                    continue;
                UnloadMesh(mesh);
                _totalGpuUnloads++;
            }
            _uploadingCutSurfaceMeshes.Clear();
            _cutSurfaceRequestedLayer = int.MinValue;
            _cutSurfaceRequestedRevision = long.MinValue;
            _cutSurfaceRequestedPaletteVersion = int.MinValue;
            Interlocked.Exchange(ref _cutSurfaceDirty, 1);
            _cutSurfaceRetryFrame = _frame + 120;

            _logger.Error(
                "CUT_SURFACE_GPU_UPLOAD_FAILED",
                $"layer={_pendingCutSurfaceLayer} retryFrame={_cutSurfaceRetryFrame} error={exception}");
        }

        return timer.Elapsed.TotalMilliseconds;
    }

    private void CommitPendingCutSurfaceMeshes()
    {
        VoxelMeshData[]? pending = _pendingCutSurfaceData;
        if (pending == null)
            return;

        if (_pendingCutSurfaceRevision != Interlocked.Read(ref _cutSurfaceRevision) ||
            _pendingCutSurfacePaletteVersion != _paletteVersion ||
            _pendingCutSurfaceLayer != _cutSurfaceRequestedLayer)
        {
            ReturnMeshData(pending);
            _pendingCutSurfaceData = null;
            _pendingCutSurfaceUploadIndex = 0;
            foreach (Mesh mesh in _uploadingCutSurfaceMeshes)
            {
                if (mesh.VaoId == 0)
                    continue;
                UnloadMesh(mesh);
                _totalGpuUnloads++;
            }
            _uploadingCutSurfaceMeshes.Clear();
            Interlocked.Exchange(ref _cutSurfaceDirty, 1);
            return;
        }

        Mesh[] previous = _cutSurfaceMeshes;
        _cutSurfaceMeshes = _uploadingCutSurfaceMeshes.ToArray();
        _uploadingCutSurfaceMeshes.Clear();

        _activeCutLayer = _pendingCutSurfaceLayer;
        _cutSurfaceReadyRevision = _pendingCutSurfaceRevision;
        _cutSurfaceReadyPaletteVersion = _pendingCutSurfacePaletteVersion;
        _cutSurfaceRetryFrame = 0;
        _cutSurfaceDrawnLayer = int.MinValue;
        RebuiltCutCaps++;

        foreach (Mesh mesh in previous)
        {
            if (mesh.VaoId == 0)
                continue;
            UnloadMesh(mesh);
            _totalGpuUnloads++;
        }

        int vertices = SumVertices(pending);
        int triangles = SumTriangles(pending);
        _logger.Write(
            RenderLogMode.FrameSummary,
            "CUT_SURFACE_READY",
            $"layer={_activeCutLayer} meshes={_cutSurfaceMeshes.Length} " +
            $"vertices={vertices} triangles={triangles} " +
            $"buildMs={_pendingCutSurfaceBuildMilliseconds:0.000} " +
            $"revision={_cutSurfaceReadyRevision}");

        _pendingCutSurfaceData = null;
        _pendingCutSurfaceUploadIndex = 0;
        _pendingCutSurfaceLayer = int.MinValue;
        _pendingCutSurfaceRevision = long.MinValue;
        _pendingCutSurfacePaletteVersion = int.MinValue;
        _pendingCutSurfaceBuildMilliseconds = 0d;
    }

    private unsafe int DrawCutSurfaceMeshes()
    {
        if (_cutSurfaceMeshes.Length == 0)
            return 0;

        SetShaderValue(
            _shader,
            _cutSurfacePassLocation,
            1,
            ShaderUniformDataType.Int);
        SetShaderValue(
            _shader,
            _cutHatchingLocation,
            _palette.ShowCutHatching ? 1 : 0,
            ShaderUniformDataType.Int);

        int draws = 0;
        Rlgl.DisableBackfaceCulling();
        try
        {
            foreach (Mesh mesh in _cutSurfaceMeshes)
            {
                if (mesh.VaoId == 0 || mesh.TriangleCount <= 0)
                    continue;

                if (!Rlgl.EnableVertexArray(mesh.VaoId))
                    throw new InvalidOperationException(
                        $"Could not bind cut surface VAO {mesh.VaoId}.");

                try
                {
                    Rlgl.DrawVertexArrayElements(
                        0,
                        mesh.TriangleCount * 3,
                        null);
                    draws++;
                }
                finally
                {
                    Rlgl.DisableVertexArray();
                }
            }
        }
        finally
        {
            Rlgl.EnableBackfaceCulling();
            SetShaderValue(
                _shader,
                _cutSurfacePassLocation,
                0,
                ShaderUniformDataType.Int);
        }

        return draws;
    }

    private void TrimCompletedCutSurfaceTasks()
    {
        while (_cutSurfaceBuildTasks.TryPeek(out Task? task) && task.IsCompleted)
            _cutSurfaceBuildTasks.TryDequeue(out _);
    }

    private static long SumMeshPayloadBytes(VoxelMeshData[] meshes)
    {
        long bytes = 0;
        foreach (VoxelMeshData mesh in meshes)
            bytes = checked(bytes + mesh.CpuPayloadBytes);
        return bytes;
    }

    private static long EstimateGpuPayloadBytes(long vertices, long indices) =>
        checked(vertices * 28L + indices * sizeof(ushort));

    private static double ToMiB(long bytes) =>
        bytes / (1024d * 1024d);

    private void GetGpuVertexUsage(
        out long physicalVertices,
        out long liveVertices,
        out long physicalIndices,
        out long liveIndices)
    {
        physicalVertices = 0;
        liveVertices = 0;
        physicalIndices = 0;
        liveIndices = 0;

        foreach (GpuMeshPage page in _gpuPages.Values)
        {
            physicalVertices += page.AllocatedVertexCount;
            liveVertices += page.ReservedVertexCount;
            physicalIndices += page.AllocatedIndexCount;
            liveIndices += page.ReservedIndexCount;
        }
    }

    private void GetGpuGeometryUsage(
        out long actualVertices,
        out long actualIndices)
    {
        actualVertices = 0;
        actualIndices = 0;
        foreach (GpuMeshPage page in _gpuPages.Values)
        foreach (GpuMeshRegion[] regions in page.Regions.Values)
        foreach (GpuMeshRegion region in regions)
        {
            actualVertices += region.VertexCount;
            actualIndices += region.IndexCount;
        }
    }

    private void GetGpuFreeRangeSummary(
        out long freeVertices,
        out long largestFreeVertexRange,
        out int vertexFreeRangeCount,
        out long freeIndices,
        out long largestFreeIndexRange,
        out int indexFreeRangeCount)
    {
        freeVertices = 0;
        largestFreeVertexRange = 0;
        vertexFreeRangeCount = 0;
        freeIndices = 0;
        largestFreeIndexRange = 0;
        indexFreeRangeCount = 0;

        foreach (GpuMeshPage page in _gpuPages.Values)
        foreach (GpuMeshBuffer buffer in page.Buffers)
        {
            int vertexTail = buffer.VertexCapacity - buffer.ReservedVertexCount;
            int indexTail = buffer.IndexCapacity - buffer.ReservedIndexCount;

            if (vertexTail > 0)
            {
                freeVertices += vertexTail;
                largestFreeVertexRange = Math.Max(largestFreeVertexRange, vertexTail);
                vertexFreeRangeCount++;
            }

            if (indexTail > 0)
            {
                freeIndices += indexTail;
                largestFreeIndexRange = Math.Max(largestFreeIndexRange, indexTail);
                indexFreeRangeCount++;
            }

            foreach (GpuFreeRange range in buffer.FreeVertexRanges)
            {
                freeVertices += range.Capacity;
                largestFreeVertexRange = Math.Max(largestFreeVertexRange, range.Capacity);
                vertexFreeRangeCount++;
            }

            foreach (GpuFreeRange range in buffer.FreeIndexRanges)
            {
                freeIndices += range.Capacity;
                largestFreeIndexRange = Math.Max(largestFreeIndexRange, range.Capacity);
                indexFreeRangeCount++;
            }
        }
    }

    private void UploadDirtyGpuPages()
    {
        int dirtyCount = _dirtyGpuPageKeys.Count;
        if (dirtyCount == 0) return;
        Stopwatch timer = Stopwatch.StartNew();

        for (int dirtyIndex = 0; dirtyIndex < dirtyCount; dirtyIndex++)
        {
            GpuPageKey pageKey = _dirtyGpuPageKeys[dirtyIndex];
            if (!_gpuPages.TryGetValue(pageKey, out GpuMeshPage? page))
                continue;

            page.Dirty = false;
            foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
            {
                if (key.Step != pageKey.Step || !entry.HasPendingSurface)
                    continue;

                // Another chunk can dirty this page while this region is blocked.
                // Skip it until capacity changes; otherwise each page flush retries
                // the same failed upload and spends the frame repeating the exception.
                if ((entry.GpuUploadRetryPageVersion == page.CapacityVersion &&
                     entry.GpuUploadRetryVersion == _gpuCapacityVersion) ||
                    _frame < entry.GpuUploadRetryFrame)
                    continue;

                VoxelMeshData[] pending = entry.PendingSurface;
                int vertexCount = VoxelChunkMesher.CountVertices(pending);
                int indexCount = VoxelChunkMesher.CountIndices(pending);
                long pendingPayloadBytes = SumMeshPayloadBytes(pending);

                try
                {
                    bool hadRegions = page.Regions.TryGetValue(
                        key, out GpuMeshRegion[]? oldRegions);

                    if (vertexCount == 0 || indexCount == 0)
                    {
                        if (hadRegions)
                            ReleaseGpuRegions(page, oldRegions!);
                        page.Regions.Remove(key);
                    }
                    else
                    {
                        BuildGpuSourceGroups(pending);
                        if (_gpuSourceGroupsScratch.Count == 0)
                        {
                            if (hadRegions)
                                ReleaseGpuRegions(page, oldRegions!);
                            page.Regions.Remove(key);
                        }
                        else if (hadRegions &&
                            CanUpdateGpuRegions(oldRegions!, _gpuSourceGroupsScratch))
                        {
                            for (int groupIndex = 0;
                                 groupIndex < _gpuSourceGroupsScratch.Count;
                                 groupIndex++)
                            {
                                GpuSourceGroup group = _gpuSourceGroupsScratch[groupIndex];
                                GpuMeshRegion oldRegion = oldRegions![groupIndex];
                                GpuMeshBuffer buffer = page.Buffers[oldRegion.BufferIndex];

                                VoxelChunkMesher.UpdateIndexedMesh(
                                    ref buffer.Mesh,
                                    oldRegion.VertexOffset,
                                    oldRegion.VertexCapacity,
                                    oldRegion.IndexOffset,
                                    oldRegion.IndexCapacity,
                                    pending,
                                    group.FirstSource,
                                    group.SourceCount);

                                oldRegions[groupIndex] = oldRegion with
                                {
                                    VertexCount = group.VertexCount,
                                    IndexCount = group.IndexCount
                                };
                            }

                            page.Regions[key] = oldRegions!;
                        }
                        else
                        {
                            // Detail chunks may fall back to their parent while replacing
                            // storage. Keep base/fallback geometry until its replacement commits.
                            bool preserveOldRegions = hadRegions;
                            if (hadRegions && !preserveOldRegions)
                            {
                                page.Regions.Remove(key);
                                ReleaseGpuRegions(page, oldRegions!);
                            }

                            GpuMeshRegion[] nextRegions = AppendGpuRegions(page, pending);
                            if (preserveOldRegions)
                                ReleaseGpuRegions(page, oldRegions!);
                            page.Regions[key] = nextRegions;
                        }
                    }

                    entry.PendingSurface = Array.Empty<VoxelMeshData>();
                    entry.HasPendingSurface = false;
                    entry.BaseVersion = entry.PendingSurfaceBaseVersion;
                    entry.PaletteVersion = entry.PendingSurfacePaletteVersion;
                    entry.CutLayer = entry.PendingSurfaceCutLayer;
                    entry.SurfaceDirty = false;
                    entry.Built = true;
                    entry.GpuUploadRetryFrame = 0;
                    entry.GpuUploadRetryPageVersion = long.MinValue;
                    entry.GpuUploadRetryVersion = long.MinValue;
                    DiscardLegacyCutCap(key, entry);
                    SetSurfaceGpuHash(key, entry.PendingSurfaceHash);
                    ReturnMeshData(pending);
                    _gpuUploadPayloadBytesLastFrame += pendingPayloadBytes;
                    _totalGpuUploadPayloadBytes += pendingPayloadBytes;

                    RebuiltChunks++;
                    if (entry.PendingSurfaceCutLayer != int.MinValue)
                        RebuiltCutCaps++;
                    GpuUploadsLastFrame++;
                    _totalGpuUploads++;
                }
                catch (Exception exception)
                {
                    bool capacityBlocked = exception is InvalidOperationException &&
                        (exception.Message.StartsWith("No reusable GPU page range", StringComparison.Ordinal) ||
                         exception.Message.StartsWith("No global GPU page capacity", StringComparison.Ordinal) ||
                         exception.Message.StartsWith("LOD page exceeds", StringComparison.Ordinal));
                    entry.GpuUploadRetryFrame = capacityBlocked ? long.MaxValue : _frame + 60;
                    entry.GpuUploadRetryPageVersion = capacityBlocked
                        ? page.CapacityVersion
                        : long.MinValue;
                    entry.GpuUploadRetryVersion = capacityBlocked
                        ? _gpuCapacityVersion
                        : long.MinValue;
                    entry.SurfaceDirty = true;
                    _totalGpuUploadFailures++;
                    _logger.Error(
                        "WORLD_MESH_REGION_UPDATE_FAILED",
                        $"chunk=({key.X},{key.Y},{key.Z}) step={key.Step} retryFrame={entry.GpuUploadRetryFrame} error={exception}");
                }
            }
        }

        _dirtyGpuPageKeys.RemoveRange(0, dirtyCount);
        GpuUploadMillisecondsLastFrame += timer.Elapsed.TotalMilliseconds;
    }

    private void RetryPendingGpuUploads()
    {
        foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
        {
            if (!entry.HasPendingSurface) continue;

            if (entry.GpuUploadRetryPageVersion != long.MinValue ||
                entry.GpuUploadRetryVersion != long.MinValue)
            {
                long pageVersion = _gpuPages.TryGetValue(
                    GetGpuPageKey(key), out GpuMeshPage? page)
                    ? page.CapacityVersion
                    : long.MinValue;

                if (pageVersion == entry.GpuUploadRetryPageVersion &&
                    _gpuCapacityVersion == entry.GpuUploadRetryVersion)
                    continue;

                entry.GpuUploadRetryPageVersion = long.MinValue;
                entry.GpuUploadRetryVersion = long.MinValue;
                entry.GpuUploadRetryFrame = 0;
            }

            if (_frame < entry.GpuUploadRetryFrame) continue;
            entry.GpuUploadRetryFrame = 0;
            MarkGpuPageDirty(key);
        }
    }

    private void PrepareCandidateEntries(
        SparseVoxelField field,
        List<Candidate> candidates,
        List<(Candidate Candidate, ChunkEntry Entry)> destination,
        HashSet<ChunkKey>? keys)
    {
        destination.Clear();
        keys?.Clear();
        foreach (Candidate candidate in candidates)
        {
            ChunkKey key = candidate.Key;
            keys?.Add(key);
            if (!_chunks.TryGetValue(key, out ChunkEntry? entry))
            {
                entry = new ChunkEntry();
                _chunks.Add(key, entry);
                _evictionQueue.Enqueue((key, entry));
            }

            entry.LastSeenFrame = _frame;
            bool surfaceStale = !entry.Built ||
                entry.SurfaceDirty ||
                entry.BaseVersion != field.BaseVersion ||
                entry.PaletteVersion != _paletteVersion;

            if (surfaceStale && !HasPendingWork(entry))
            {
                RequestBuild(
                    field, key, entry,
                    buildSurface: true, buildCutCap: false,
                    cutLayer: int.MinValue);
            }

            destination.Add((candidate, entry));
        }
    }



        

    private void UpdateStableCutLayer(bool cutEnabled, int cutLayer)
    {
        if (!cutEnabled)
        {
            _requestedCutLayer = int.MinValue;
            _stableCutLayer = int.MinValue;
            _cutLayerStableFrames = 0;
            return;
        }

        if (cutLayer != _requestedCutLayer)
        {
            bool firstCutRequest = _requestedCutLayer == int.MinValue;
            if (_cutSurfaceRequestedLayer != cutLayer)
                CancelPendingCutSurfaceBuild();

            _requestedCutLayer = cutLayer;
            _cutLayerStableFrames = firstCutRequest ? CutCapSettleFrames : 0;
            if (firstCutRequest)
                _stableCutLayer = cutLayer;
            return;
        }

        if (_cutLayerStableFrames < CutCapSettleFrames)
            _cutLayerStableFrames++;

        if (_cutLayerStableFrames >= CutCapSettleFrames)
            _stableCutLayer = cutLayer;
    }

    private void CollectVisibleCandidates(
        SparseVoxelField field,
        Camera3D camera,
        int viewportWidth,
        int viewportHeight,
        float maximumViewDistanceMeters,
        int renderStep,
        List<Candidate> candidates,
        ref int frustumTests,
        ref int macroFrustumTests,
        ref int visibleMacroRegions)
    {
        candidates.Clear();
        frustumTests = 0;
        macroFrustumTests = 0;
        visibleMacroRegions = 0;

        int cellSpan = checked(ChunkCells * renderStep);
        float cellMeters = cellSpan * SparseVoxelField.VoxelSizeMeters;
        int cellsX = DivideRoundUp(field.Width, cellSpan);
        int cellsY = DivideRoundUp(field.Height, cellSpan);
        int cellsZ = DivideRoundUp(field.Depth, cellSpan);
        if (cellsX <= 0 || cellsY <= 0 || cellsZ <= 0)
            return;

        Vector3 forward = camera.Target - camera.Position;
        if (forward.LengthSquared() < 0.000001f)
            forward = -Vector3.UnitY;
        else
            forward = Vector3.Normalize(forward);

        Vector3 cameraUp = camera.Up;
        if (cameraUp.LengthSquared() < 0.000001f)
            cameraUp = Vector3.UnitY;
        else
            cameraUp = Vector3.Normalize(cameraUp);

        Vector3 right = Vector3.Cross(forward, cameraUp);
        if (right.LengthSquared() < 0.000001f)
            right = Vector3.UnitX;
        else
            right = Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));

        float fovY = float.IsFinite(camera.FovY)
            ? Math.Clamp(camera.FovY, 1f, 175f)
            : 45f;
        float tanVertical = MathF.Tan(fovY * (MathF.PI / 360f));
        float aspect = Math.Max(1, viewportWidth) / (float)Math.Max(1, viewportHeight);
        float tanHorizontal = tanVertical * aspect;

        float worldWidth = field.Width * SparseVoxelField.VoxelSizeMeters;
        float worldHeight = field.Height * SparseVoxelField.VoxelSizeMeters;
        float worldDepth = field.Depth * SparseVoxelField.VoxelSizeMeters;
        float worldDiagonal = MathF.Sqrt(
            worldWidth * worldWidth +
            worldHeight * worldHeight +
            worldDepth * worldDepth);
        float maxDistance = float.IsFinite(maximumViewDistanceMeters) &&
            maximumViewDistanceMeters > 0f
                ? MathF.Min(maximumViewDistanceMeters, worldDiagonal)
                : worldDiagonal;
        maxDistance = MathF.Max(maxDistance, cellMeters);

        // Project the far plane into XZ. The camera position plus its four far
        // corners conservatively bound the horizontal footprint of the frustum.
        Vector3 farCenter = camera.Position + forward * maxDistance;
        float farHalfWidth = maxDistance * tanHorizontal;
        float farHalfHeight = maxDistance * tanVertical;
        Vector3 c0 = farCenter - right * farHalfWidth - up * farHalfHeight;
        Vector3 c1 = farCenter + right * farHalfWidth - up * farHalfHeight;
        Vector3 c2 = farCenter - right * farHalfWidth + up * farHalfHeight;
        Vector3 c3 = farCenter + right * farHalfWidth + up * farHalfHeight;

        float minWorldX = MathF.Min(camera.Position.X,
            MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X))) - cellMeters;
        float maxWorldX = MathF.Max(camera.Position.X,
            MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X))) + cellMeters;
        float minWorldZ = MathF.Min(camera.Position.Z,
            MathF.Min(MathF.Min(c0.Z, c1.Z), MathF.Min(c2.Z, c3.Z))) - cellMeters;
        float maxWorldZ = MathF.Max(camera.Position.Z,
            MathF.Max(MathF.Max(c0.Z, c1.Z), MathF.Max(c2.Z, c3.Z))) + cellMeters;

        int minCellX = Math.Clamp((int)MathF.Floor(minWorldX / cellMeters), 0, cellsX - 1);
        int maxCellX = Math.Clamp((int)MathF.Floor(maxWorldX / cellMeters), 0, cellsX - 1);
        int minCellZ = Math.Clamp((int)MathF.Floor(minWorldZ / cellMeters), 0, cellsZ - 1);
        int maxCellZ = Math.Clamp((int)MathF.Floor(maxWorldZ / cellMeters), 0, cellsZ - 1);
        if (maxCellX < minCellX || maxCellZ < minCellZ)
            return;

        float halfCell = cellMeters * 0.5f;
        float radius = MathF.Sqrt(3f) * halfCell;
        float radiusVertical = radius * MathF.Sqrt(1f + tanVertical * tanVertical);
        float radiusHorizontal = radius * MathF.Sqrt(1f + tanHorizontal * tanHorizontal);
        float nearDistance = 0.05f;

        for (int z = minCellZ; z <= maxCellZ; z++)
        for (int x = minCellX; x <= maxCellX; x++)
        {
            macroFrustumTests++;
            ulong verticalMask = field.GetPotentialVerticalSpatialCellMask(x, z);
            bool columnAdded = false;

            for (int y = 0; y < Math.Min(cellsY, 16); y++)
            {
                if ((verticalMask & (1UL << y)) == 0)
                    continue;

                frustumTests++;
                if (!TryAddVisibleSpatialCell(
                    field, camera.Position, forward, right, up,
                    tanVertical, tanHorizontal, nearDistance, maxDistance,
                    radiusVertical, radiusHorizontal,
                    x, y, z, renderStep, cellSpan, halfCell, radius, candidates))
                    continue;

                columnAdded = true;
            }

            for (int y = 16; y < cellsY; y++)
            {
                if (!field.HasPotentialVerticalSpatialCell(x, z, y))
                    continue;

                frustumTests++;
                if (!TryAddVisibleSpatialCell(
                    field, camera.Position, forward, right, up,
                    tanVertical, tanHorizontal, nearDistance, maxDistance,
                    radiusVertical, radiusHorizontal,
                    x, y, z, renderStep, cellSpan, halfCell, radius, candidates))
                    continue;

                columnAdded = true;
            }

            if (columnAdded)
                visibleMacroRegions++;
        }
    }

    private static bool TryAddVisibleSpatialCell(
        SparseVoxelField field,
        Vector3 cameraPosition,
        Vector3 forward,
        Vector3 right,
        Vector3 up,
        float tanVertical,
        float tanHorizontal,
        float nearDistance,
        float maxDistance,
        float radiusVertical,
        float radiusHorizontal,
        int cellX,
        int cellY,
        int cellZ,
        int renderStep,
        int cellSpan,
        float halfCell,
        float radius,
        List<Candidate> candidates)
    {
        int originX = cellX * cellSpan;
        int originY = cellY * cellSpan;
        int originZ = cellZ * cellSpan;
        if (originX >= field.Width || originY >= field.Height || originZ >= field.Depth)
            return false;

        int sizeX = Math.Min(cellSpan, field.Width - originX);
        int sizeY = Math.Min(cellSpan, field.Height - originY);
        int sizeZ = Math.Min(cellSpan, field.Depth - originZ);
        Vector3 center = new(
            (originX + sizeX * 0.5f) * SparseVoxelField.VoxelSizeMeters,
            (originY + sizeY * 0.5f) * SparseVoxelField.VoxelSizeMeters,
            (originZ + sizeZ * 0.5f) * SparseVoxelField.VoxelSizeMeters);

        Vector3 relative = center - cameraPosition;
        float depth = Vector3.Dot(relative, forward);
        if (depth + radius < nearDistance || depth - radius > maxDistance)
            return false;

        float vertical = MathF.Abs(Vector3.Dot(relative, up));
        if (vertical > MathF.Max(0f, depth) * tanVertical + radiusVertical)
            return false;

        float horizontal = MathF.Abs(Vector3.Dot(relative, right));
        if (horizontal > MathF.Max(0f, depth) * tanHorizontal + radiusHorizontal)
            return false;

        float halfX = sizeX * SparseVoxelField.VoxelSizeMeters * 0.5f;
        float halfY = sizeY * SparseVoxelField.VoxelSizeMeters * 0.5f;
        float halfZ = sizeZ * SparseVoxelField.VoxelSizeMeters * 0.5f;
        float boundsRadius = MathF.Sqrt(halfX * halfX + halfY * halfY + halfZ * halfZ);

        candidates.Add(new Candidate(
            new ChunkKey(cellX, cellY, cellZ, renderStep),
            center,
            boundsRadius,
            Vector3.DistanceSquared(center, cameraPosition)));
        return true;
    }

    private void CollectNeighborCandidates(
        SparseVoxelField field,
        List<Candidate> visible,
        int renderStep,
        List<Candidate> neighbors,
        HashSet<ChunkKey> neighborKeys,
        HashSet<ChunkKey> visibleKeys)
    {
        neighbors.Clear();
        neighborKeys.Clear();

        int cellSpan = checked(ChunkCells * renderStep);
        int cellsX = DivideRoundUp(field.Width, cellSpan);
        int cellsY = DivideRoundUp(field.Height, cellSpan);
        int cellsZ = DivideRoundUp(field.Depth, cellSpan);

        foreach (Candidate source in visible)
        {
            ChunkKey origin = source.Key;
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx | dy | dz) == 0)
                    continue;

                int x = origin.X + dx;
                int y = origin.Y + dy;
                int z = origin.Z + dz;
                if ((uint)x >= (uint)cellsX ||
                    (uint)y >= (uint)cellsY ||
                    (uint)z >= (uint)cellsZ)
                    continue;

                ChunkKey key = new(x, y, z, renderStep);
                if (visibleKeys.Contains(key) || !neighborKeys.Add(key))
                    continue;
                if (!field.HasPotentialVerticalSpatialCell(x, z, y))
                    continue;

                int originX = x * cellSpan;
                int originY = y * cellSpan;
                int originZ = z * cellSpan;
                int sizeX = Math.Min(cellSpan, field.Width - originX);
                int sizeY = Math.Min(cellSpan, field.Height - originY);
                int sizeZ = Math.Min(cellSpan, field.Depth - originZ);
                Vector3 center = new(
                    (originX + sizeX * 0.5f) * SparseVoxelField.VoxelSizeMeters,
                    (originY + sizeY * 0.5f) * SparseVoxelField.VoxelSizeMeters,
                    (originZ + sizeZ * 0.5f) * SparseVoxelField.VoxelSizeMeters);

                float halfX = sizeX * SparseVoxelField.VoxelSizeMeters * 0.5f;
                float halfY = sizeY * SparseVoxelField.VoxelSizeMeters * 0.5f;
                float halfZ = sizeZ * SparseVoxelField.VoxelSizeMeters * 0.5f;
                float radius = MathF.Sqrt(
                    halfX * halfX + halfY * halfY + halfZ * halfZ);

                neighbors.Add(new Candidate(
                    key, center, radius,
                    Vector3.DistanceSquared(center, source.Center)));
            }
        }
    }

    private void UpdateRenderStep(SparseVoxelField field, Camera3D camera, int viewportHeight)
    {
        if (_lodTransitionActive)
            return;

        float distance = Vector3.Distance(camera.Position, camera.Target);
        float fovy = float.IsFinite(camera.FovY)
            ? Math.Clamp(camera.FovY, 1f, 175f)
            : 45f;
        float pixelsPerMeter = Math.Max(1, viewportHeight) /
            (2f * MathF.Max(distance, 1f) * MathF.Tan(fovy * (MathF.PI / 360f)));
        float pixelsPerVoxel = pixelsPerMeter * SparseVoxelField.VoxelSizeMeters;

        int desiredStep = 1;
        while (desiredStep < MaximumRenderStep &&
            pixelsPerVoxel * desiredStep < 0.85f)
            desiredStep <<= 1;

        int worldExtent = Math.Max(field.Width, Math.Max(field.Height, field.Depth));
        int worldStep = 1;
        while (worldStep < MaximumRenderStep &&
            DivideRoundUp(worldExtent, worldStep) > MaximumWorldSamplesPerAxis)
            worldStep <<= 1;
        desiredStep = Math.Max(desiredStep, worldStep);

        if (_displayStep == 0)
        {
            // Start from one coarse world representation. Detail is prepared
            // in the background and replaces it only after full map coverage.
            _displayStep = FallbackLodStep;
            _renderStep = FallbackLodStep;
            _pendingRenderStep = 0;
            _pendingRenderStepTimestamp = 0;
            _lastLodSwitchTimestamp = Stopwatch.GetTimestamp();
            _logger.Write(
                "VOXEL_LOD_INITIAL",
                $"display={_displayStep} desired={desiredStep} voxelMeters={ActiveVoxelSizeMeters:0.0} distance={distance:0.0} pixelsPerVoxel={pixelsPerVoxel:0.000}");
            return;
        }

        float currentVoxelPixels = pixelsPerVoxel * _displayStep;
        if (desiredStep > _displayStep && currentVoxelPixels > 0.60f)
            desiredStep = _displayStep;
        else if (desiredStep < _displayStep && currentVoxelPixels < 1.45f)
            desiredStep = _displayStep;

        desiredStep = Math.Max(desiredStep, worldStep);
        if (desiredStep != _displayStep && worldStep <= _displayStep &&
            _lastLodSwitchTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_lastLodSwitchTimestamp).TotalMilliseconds < LodMinimumResidenceMilliseconds)
            desiredStep = _displayStep;

        int nextTargetStep = desiredStep;

        // Do not abandon an expensive world build for another nearby LOD target.
        // The only allowed retarget is a return to the currently displayed level.
        if (_renderStep != _displayStep && nextTargetStep != _displayStep)
            return;

        if (nextTargetStep == _renderStep)
        {
            _pendingRenderStep = 0;
            _pendingRenderStepTimestamp = 0;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_pendingRenderStep != nextTargetStep)
        {
            _pendingRenderStep = nextTargetStep;
            _pendingRenderStepTimestamp = now;
            return;
        }

        if (Stopwatch.GetElapsedTime(_pendingRenderStepTimestamp, now).TotalMilliseconds <
            LodTargetSettleMilliseconds)
            return;

        _pendingRenderStep = 0;
        _pendingRenderStepTimestamp = 0;
        int previousTargetStep = _renderStep;
        if (previousTargetStep != _displayStep)
            CancelPendingBuildsForStep(previousTargetStep);

        _renderStep = nextTargetStep;
        _transitionCandidateScratch.Clear();
        _transitionEntriesScratch.Clear();
        _transitionCandidateKeys.Clear();

        if (_renderStep != _displayStep)
            _logger.Write(
                "VOXEL_LOD_PREPARE",
                $"display={_displayStep} target={_renderStep} desired={nextTargetStep} distance={distance:0.0} pixelsPerVoxel={pixelsPerVoxel:0.000} currentPixels={currentVoxelPixels:0.000} voxelMeters={SparseVoxelField.VoxelSizeMeters * _renderStep:0.0} chunkMeters={ChunkCells * SparseVoxelField.VoxelSizeMeters * _renderStep:0.0}");
        else if (previousTargetStep != _displayStep)
            _logger.Write(
                "VOXEL_LOD_CANCEL",
                $"display={_displayStep} abandonedTarget={previousTargetStep}");
    }

    private void RetireFallbackLod()
    {
        _inactiveLodChunkScratch.Clear();
        foreach (ChunkKey key in _chunks.Keys)
            if (key.Step == FallbackLodStep)
                _inactiveLodChunkScratch.Add(key);

        foreach (ChunkKey key in _inactiveLodChunkScratch)
        {
            if (!_chunks.Remove(key, out ChunkEntry? entry)) continue;
            InvalidatePendingBuild(entry);
            entry.Dispose();
            _gpuMeshHashCache.Remove(key);
        }

        GpuPageKey fallbackKey = new(FallbackLodStep);
        if (_gpuPages.Remove(fallbackKey, out GpuMeshPage? fallbackPage))
        {
            _totalGpuUnloads += fallbackPage.Buffers.Count;
            fallbackPage.Dispose();
            _gpuCapacityVersion++;
        }

        _dirtyGpuPageKeys.RemoveAll(key => key.Step == FallbackLodStep);
        _visibleCandidateKeys.ExceptWith(_coarseCandidateKeys);
        _coarseCandidateKeys.Clear();
        _inactiveLodChunkScratch.Clear();
    }

    private void ReleaseInactiveLodData()
    {
        _inactiveLodChunkScratch.Clear();
        if (_chunks.Count > MaximumCachedChunks)
            _previousDisplayStep = 0;

        foreach (ChunkKey key in _chunks.Keys)
            if (key.Step != _displayStep && key.Step != _previousDisplayStep && key.Step != FallbackLodStep)
                _inactiveLodChunkScratch.Add(key);

        foreach (ChunkKey key in _inactiveLodChunkScratch)
        {
            if (!_chunks.Remove(key, out ChunkEntry? entry)) continue;
            InvalidatePendingBuild(entry);
            entry.Dispose();
            _gpuMeshHashCache.Remove(key);
        }

        _inactiveLodPageScratch.Clear();
        foreach (GpuPageKey key in _gpuPages.Keys)
            if (key.Step != _displayStep && key.Step != _previousDisplayStep && key.Step != FallbackLodStep)
                _inactiveLodPageScratch.Add(key);

        foreach (GpuPageKey key in _inactiveLodPageScratch)
        {
            if (!_gpuPages.Remove(key, out GpuMeshPage? page)) continue;
            _totalGpuUnloads += page.Buffers.Count;
            page.Dispose();
        }

        _dirtyGpuPageKeys.RemoveAll(key =>
            key.Step != _displayStep && key.Step != _previousDisplayStep &&
            key.Step != FallbackLodStep);
        _inactiveLodChunkScratch.Clear();
        _inactiveLodPageScratch.Clear();
    }

    private void CancelPendingBuildsForStep(int step)
    {
        foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
            if (key.Step == step && HasPendingWork(entry))
                InvalidatePendingBuild(entry);
    }

    

        

    private void EvictInactiveLodChunks()
    {
        int scanCount = Math.Min(_evictionQueue.Count, CacheEvictionScanBudget);
        for (int i = 0; i < scanCount; i++)
        {
            (ChunkKey key, ChunkEntry queuedEntry) = _evictionQueue.Dequeue();
            if (!_chunks.TryGetValue(key, out ChunkEntry? entry) ||
                !ReferenceEquals(entry, queuedEntry))
                continue;

            bool inactiveLod = key.Step != FixedRenderStep &&
                entry.LastSeenFrame + 2 < _frame;
            bool expired = inactiveLod && entry.LastSeenFrame + 360 < _frame;
            bool cacheOverBudget = inactiveLod && _chunks.Count > MaximumCachedChunks;
            if (expired || cacheOverBudget)
            {
                RemoveCachedChunk(key, cacheOverBudget ? "lod-cache-budget" : "inactive-lod");
                continue;
            }

            _evictionQueue.Enqueue((key, entry));
        }
    }

    private void RemoveCachedChunk(ChunkKey key, string reason)
    {
        if (!_chunks.Remove(key, out ChunkEntry? entry))
            return;

        _gpuMeshHashCache.Remove(key);
        GpuPageKey pageKey = GetGpuPageKey(key);
        if (_gpuPages.TryGetValue(pageKey, out GpuMeshPage? page))
        {
            if (page.Regions.Remove(key, out GpuMeshRegion[]? regions))
                ReleaseGpuRegions(page, regions);

            // A fully unused detail page must return its physical VBO allocation
            // to the global budget so another LOD can claim it.
            if (page.Regions.Count == 0 &&
                pageKey.Step != BaseLodStep &&
                pageKey.Step != FallbackLodStep)
            {
                _gpuPages.Remove(pageKey);
                _dirtyGpuPageKeys.RemoveAll(dirtyKey => dirtyKey.Equals(pageKey));
                _totalGpuUnloads += page.Buffers.Count;
                page.Dispose();
                _gpuCapacityVersion++;
            }
        }

        int residentMeshes = entry.CutCap.Length;
        int partialMeshes = entry.UploadingCutCap.Count;
        InvalidatePendingBuild(entry);
        _totalGpuUnloads += residentMeshes;

        _logger.Write(RenderLogMode.Detailed, "MESH_GPU_EVICT",
            $"reason={reason} chunk=({key.X},{key.Y},{key.Z}) resident={residentMeshes} partial={partialMeshes}");

        entry.Dispose();
    }

    private void RequestBuild(
        SparseVoxelField field,
        ChunkKey key,
        ChunkEntry entry,
        bool buildSurface,
        bool buildCutCap,
        int cutLayer)
    {
        if (_disposed || entry.FailedRevision == entry.RequestRevision)
            return;
        if (entry.RunningBuild != null || entry.BuildQueued || entry.ReadyBuild.HasValue)
        {
            _totalDuplicateRequestAttempts++;
            return;
        }
        // Queue each visible spatial cell before the single batch wake-up.
        // Requests retain only a local immutable field snapshot; workers rent density buffers on demand.
        if (_buildQueue.Count >= MaximumPendingMeshJobs)
        {
            // Count one deferred revision, not every per-frame retry while the queue stays full.
            if (entry.QueueRejectedRevision != entry.RequestRevision)
            {
                entry.QueueRejectedRevision = entry.RequestRevision;
                _totalQueueSaturated++;
            }
            return;
        }

        CancellationTokenSource? cancellation = null;
        try
        {
            IVoxelFieldSource source = field.CreateChunkSnapshot(
                key.X, key.Y, key.Z, key.Step, ChunkCells);
            long sourceVersion = field.Version;
            cancellation = new CancellationTokenSource();

            BuildRequest request = new()
            {
                Key = key,
                Entry = entry,
                RequestRevision = entry.RequestRevision,
                Generation = ++entry.BuildGeneration,
                PaletteVersion = _paletteVersion,
                SourceVersion = sourceVersion,
                BaseVersion = field.BaseVersion,
                BuildSurface = buildSurface,
                BuildCutCap = buildCutCap,
                CutLayer = cutLayer,
                Palette = _palette,
                Source = source,
                Cancellation = cancellation,
                EnqueuedTimestamp = Stopwatch.GetTimestamp()
            };

            entry.QueueRejectedRevision = int.MinValue;
            entry.BuildQueued = true;
            entry.RunningBuild = request;
            _buildQueue.Enqueue(request);
            _totalBuildRequests++;
            if (_logger.IsEnabled(RenderLogMode.Detailed))
                _logger.Write(RenderLogMode.Detailed, "MESH_BUILD_REQUEST",
                    $"cell=({key.X},{key.Y},{key.Z}) snapshot=local step={key.Step} generation={request.Generation} revision={request.RequestRevision} source={request.SourceVersion} base={request.BaseVersion} palette={request.PaletteVersion} cut={cutLayer} queued={_buildQueue.Count}");
        }
        catch (Exception exception)
        {
            cancellation?.Dispose();
            entry.FailedRevision = entry.RequestRevision;
            _totalBuildFailed++;
            _logger.Error("MESH_REQUEST_FAILED",
                $"chunk=({key.X},{key.Y},{key.Z}) error={exception}");
        }
    }

    private IVoxelFieldSource GetWorldBuildSnapshot(SparseVoxelField field)
    {
        if (_worldBuildSnapshot == null ||
            !ReferenceEquals(_snapshotField, field) ||
            _worldBuildSnapshotVersion != field.Version ||
            _worldBuildSnapshotBaseVersion != field.BaseVersion)
        {
            long captureStarted = Stopwatch.GetTimestamp();
            _worldBuildSnapshot = field.CreateWorldSnapshot();
            double captureMilliseconds =
                Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
            _snapshotField = field;
            _worldBuildSnapshotVersion = field.Version;
            _worldBuildSnapshotBaseVersion = field.BaseVersion;
            _logger.Write(RenderLogMode.FrameSummary, "VOXEL_WORLD_SNAPSHOT",
                $"version={field.Version} base={field.BaseVersion} storageChunks={field.ChunkCount} captureMs={captureMilliseconds:0.000}");
        }

        return _worldBuildSnapshot;
    }

    private void CancelUnseenBuilds()
    {
        long oldestVisibleFrame = _frame - 2;
        foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
        {
            if (entry.LastSeenFrame >= oldestVisibleFrame || !HasPendingWork(entry))
                continue;

            InvalidatePendingBuild(entry);
        }
    }

    private void SignalBuildWorkers()
    {
        if (_buildQueue.IsEmpty ||
            Interlocked.CompareExchange(ref _batchWakePending, 1, 0) != 0)
            return;

        Volatile.Write(ref _pendingBatchWakeTokens, _workerTasks.Length);
        for (int i = 0; i < _workerTasks.Length; i++)
            _buildSignal.Release();

        if (_logger.IsEnabled(RenderLogMode.FrameSummary))
            _logger.Write(RenderLogMode.FrameSummary, "MESH_BUILD_BATCH_SIGNAL",
                $"workers={_workerTasks.Length} queued={_buildQueue.Count}");
    }

    private async Task WorkerLoopAsync()
    {
        while (true)
        {
            await _buildSignal.WaitAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _workerStopping) != 0)
                break;

            while (_buildQueue.TryDequeue(out BuildRequest? request))
            {
                // Invalidation leaves a lightweight record in ConcurrentQueue.
                // Drop it immediately instead of letting obsolete LOD/view work
                // consume a worker slot or wait behind current visible terrain.
                if (Volatile.Read(ref request.Entry.BuildGeneration) != request.Generation)
                {
                    request.Cancellation.Dispose();
                    Interlocked.Increment(ref _totalBuildCancelled);
                    continue;
                }

                Interlocked.Increment(ref _runningMeshJobs);
                try
                {
                    ProcessBuildRequest(request);
                }
                finally
                {
                    Interlocked.Decrement(ref _runningMeshJobs);
                }
            }

            if (Interlocked.Decrement(ref _pendingBatchWakeTokens) == 0)
            {
                Volatile.Write(ref _batchWakePending, 0);
                if (!_buildQueue.IsEmpty)
                    SignalBuildWorkers();
            }
        }

        if (Interlocked.Decrement(ref _activeWorkers) == 0)
            DrainCompletedBuildQueue();
    }

    private void ProcessBuildRequest(BuildRequest request)
    {
        long buildStarted = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _totalBuildStarted);
        if (_logger.IsEnabled(RenderLogMode.Detailed))
            _logger.Write(RenderLogMode.Detailed, "MESH_BUILD_STARTED",
                $"mode=worker chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) step={request.Key.Step} queuedMs={Stopwatch.GetElapsedTime(request.EnqueuedTimestamp, buildStarted).TotalMilliseconds:0.000}");

        VoxelMeshData[] surface = Array.Empty<VoxelMeshData>();
        VoxelMeshDecimationStats decimationStats = default;
        TerrainBuildInput? input = null;
        try
        {
            CancellationToken token = request.Cancellation.Token;
            token.ThrowIfCancellationRequested();

            input = new TerrainBuildInput(
                request.Source,
                request.Key.X, request.Key.Y, request.Key.Z,
                request.Key.Step,
                ChunkCells,
                request.SourceVersion,
                request.BaseVersion,
                request.RequestRevision);

            long captureStarted = Stopwatch.GetTimestamp();
            input.CaptureAll(token);
            double captureMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;

            token.ThrowIfCancellationRequested();
            if (request.BuildSurface && input.HasPotentialSurface)
            {
                SurfacePacket[] packets = TerrainSurfaceMesher.BuildSurfaceData(input, token);
                try
                {
                    surface = VoxelChunkMesher.AdaptSurfacePackets(packets, request.Palette, token);
                }
                finally
                {
                    foreach (SurfacePacket packet in packets)
                        packet.ReturnCpuArrays();
                }
            }

            token.ThrowIfCancellationRequested();
            int vertices = SumVertices(surface);
            int triangles = SumTriangles(surface);
            bool hasSurface = surface.Length > 0;
            ulong surfaceHash = hasSurface ? ComputeMeshHash(surface) : 0UL;
            double buildMs = Stopwatch.GetElapsedTime(buildStarted).TotalMilliseconds;

            VoxelMeshBuildResult result = new(
                surface, Array.Empty<VoxelMeshData>(), hasSurface, false,
                request.BuildSurface && !hasSurface, request.CutLayer,
                buildMs, captureMs, vertices, triangles, surfaceHash, 0UL,
                decimationStats);

            surface = Array.Empty<VoxelMeshData>();
            _completedBuildQueue.Enqueue(new BuildCompletion(
                request, result, null, false, buildStarted, Stopwatch.GetTimestamp()));

            if (_logger.IsEnabled(RenderLogMode.Detailed))
                _logger.Write(RenderLogMode.Detailed, "MESH_BUILD_COMPLETED",
                    $"mode=worker mesher=surface-nets;materialBatches chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) step={request.Key.Step} " +
                    $"ms={buildMs:0.000} captureMs={captureMs:0.000} submeshes={result.Surface.Length} " +
                    $"originalVertices={decimationStats.OriginalVertices} optimizedVertices={decimationStats.OptimizedVertices} " +
                    $"originalTriangles={decimationStats.OriginalTriangles} optimizedTriangles={decimationStats.OptimizedTriangles} " +
                    $"originalIndices={decimationStats.OriginalIndices} optimizedIndices={decimationStats.OptimizedIndices} " +
                    $"originalBytes={decimationStats.OriginalBytes} optimizedBytes={decimationStats.OptimizedBytes} " +
                    $"decimationErrorMeters={decimationStats.MaximumErrorMeters:0.0000} " +
                    $"preservedBoundaryVertices={decimationStats.PreservedBoundaryVertices} collapses={decimationStats.Collapses} " +
                    $"vertices={vertices} triangles={triangles} hash={surfaceHash:X16}");
        }
        catch (OperationCanceledException)
        {
            ReturnMeshData(surface);
            _completedBuildQueue.Enqueue(new BuildCompletion(
                request, null, null, true, buildStarted, Stopwatch.GetTimestamp()));
        }
        catch (Exception exception)
        {
            ReturnMeshData(surface);
            _completedBuildQueue.Enqueue(new BuildCompletion(
                request, null, exception, false, buildStarted, Stopwatch.GetTimestamp()));
        }
        finally
        {
            input?.Dispose();
        }
    }

    private void DrainCompletedBuildQueue()
    {
        while (_completedBuildQueue.TryDequeue(out BuildCompletion completion))
        {
            if (completion.Result is VoxelMeshBuildResult result)
                ReturnBuildCpuData(result);
            completion.Request.Cancellation.Dispose();
        }
    }

    private void CollectCompletedBuilds(SparseVoxelField field)
    {
        int completionsToProcess = _completedBuildQueue.Count;

        for (int completionIndex = 0;
             completionIndex < completionsToProcess;
             completionIndex++)
        {
            if (!_completedBuildQueue.TryDequeue(out BuildCompletion completion))
                break;

            BuildRequest request = completion.Request;
            ChunkEntry entry = request.Entry;
            request.Cancellation.Dispose();

            bool wasCurrentRequest = ReferenceEquals(entry.RunningBuild, request);
            if (wasCurrentRequest)
            {
                entry.RunningBuild = null;
                entry.BuildQueued = false;
            }

            if (completion.Cancelled)
            {
                _totalBuildCancelled++;
                _logger.Write(RenderLogMode.Detailed, "MESH_COMPLETION_CANCELLED", $"chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) generation={request.Generation}");
                continue;
            }

            bool isCurrentRequest = wasCurrentRequest &&
                _chunks.TryGetValue(request.Key, out ChunkEntry? current) &&
                ReferenceEquals(current, entry) &&
                request.Generation == entry.BuildGeneration &&
                request.RequestRevision == entry.RequestRevision &&
                request.PaletteVersion == _paletteVersion &&
                request.BaseVersion == field.BaseVersion;

            if (!isCurrentRequest)
            {
                if (completion.Result is VoxelMeshBuildResult staleBuild)
                    ReturnBuildCpuData(staleBuild);

                _totalStaleResults++;
                _logger.Write(RenderLogMode.Detailed, "MESH_RESULT_STALE", $"chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) generation={request.Generation} current={wasCurrentRequest} revision={request.RequestRevision}/{entry.RequestRevision} source={request.SourceVersion}/{field.Version} base={request.BaseVersion}/{field.BaseVersion} palette={request.PaletteVersion}/{_paletteVersion}");
                continue;
            }

            if (completion.Error != null)
            {
                _totalBuildFailed++;
                entry.FailedRevision = request.RequestRevision;
                _logger.Error("MESH_FAILED", $"chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) error={completion.Error}");
                continue;
            }

            if (!completion.Result.HasValue)
            {
                _totalBuildFailed++;
                entry.FailedRevision = request.RequestRevision;
                _logger.Error("MESH_FAILED", $"chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) error=missing build result");
                continue;
            }

            VoxelMeshBuildResult build = completion.Result.Value;

            if (entry.ReadyBuild.HasValue)
            {
                ReturnBuildCpuData(build);
                _totalRepeatedBuilds++;
                continue;
            }

            BuildIdentity identity = new(
                request.Key,
                request.RequestRevision,
                request.SourceVersion,
                request.BaseVersion,
                request.PaletteVersion,
                request.BuildSurface,
                request.BuildCutCap,
                request.CutLayer);

            int repeated = _completedBuildCounts.TryGetValue(identity, out int previous)
                ? previous + 1
                : 1;
            _completedBuildCounts[identity] = repeated;

            if (_completedBuildCounts.Count > 4096)
                _completedBuildCounts.Clear();

            if (repeated > 1)
                _totalRepeatedBuilds++;

            _totalBuildCompleted++;
            BuildsCompletedLastFrame++;
            if (_logger.IsEnabled(RenderLogMode.Detailed))
                _logger.Write(RenderLogMode.Detailed, "MESH_RESULT_ACCEPTED", $"chunk=({request.Key.X},{request.Key.Y},{request.Key.Z}) generation={request.Generation} buildMs={build.WorkerMilliseconds:0.000} vertices={build.VertexCount} triangles={build.TriangleCount} surfacePackets={build.Surface.Length} cutPackets={build.CutCap.Length}");
            WorkerBuildMillisecondsLastFrame += build.WorkerMilliseconds;
            CpuCaptureMillisecondsLastFrame += build.CaptureMilliseconds;
            LastWorkerBuildMilliseconds = build.WorkerMilliseconds;
            LastWorkerQueueWaitMilliseconds = Math.Max(
                0d,
                Stopwatch.GetElapsedTime(
                    request.EnqueuedTimestamp,
                    completion.WorkerStartedTimestamp).TotalMilliseconds);
            LastWorkerResultDeliveryMilliseconds = Math.Max(
                0d,
                Stopwatch.GetElapsedTime(
                    completion.WorkerCompletedTimestamp,
                    Stopwatch.GetTimestamp()).TotalMilliseconds);

            LastBuildStep = request.Key.Step;
            LastBuildVertices = build.VertexCount;
            LastBuildTriangles = build.TriangleCount;

            bool uploadSurface = build.HasSurface;
            bool uploadCutCap = build.HasCutCap;

            bool hasGpuHashes = _gpuMeshHashCache.TryGetValue(
                request.Key,
                out ChunkGpuHashes gpuHashes);

            if (build.SurfaceWasEmpty)
            {
                QueueSurfacePageUpdate(
                    request.Key, entry, Array.Empty<VoxelMeshData>(), 0UL, request);
                DiscardLegacyCutCap(request.Key, entry);
                uploadSurface = false;
                _totalEmptyChunks++;
            }
            else if (uploadSurface &&
                entry.Built &&
                hasGpuHashes &&
                gpuHashes.HasSurface &&
                gpuHashes.SurfaceHash == build.SurfaceHash)
            {
                ReturnMeshData(build.Surface);
                build = build with { Surface = Array.Empty<VoxelMeshData>() };
                entry.BaseVersion = request.BaseVersion;
                entry.PaletteVersion = request.PaletteVersion;
                entry.SurfaceDirty = false;
                entry.CutLayer = request.CutLayer;
                DiscardLegacyCutCap(request.Key, entry);
                uploadSurface = false;
                _totalIdenticalSurfaceSkips++;
            }
            else if (uploadSurface)
            {
                VoxelMeshData[] data = build.Surface;
                build = build with { Surface = Array.Empty<VoxelMeshData>() };
                QueueSurfacePageUpdate(
                    request.Key, entry, data, build.SurfaceHash, request);
                uploadSurface = false;
            }

            if (uploadCutCap &&
                hasGpuHashes &&
                gpuHashes.HasCutCap &&
                gpuHashes.CutLayer == build.CutLayer &&
                gpuHashes.CutCapHash == build.CutCapHash)
            {
                ReturnMeshData(build.CutCap);
                build = build with { CutCap = Array.Empty<VoxelMeshData>() };

                uploadCutCap = false;
                _totalIdenticalCutSkips++;
            }

            if (!uploadSurface && !uploadCutCap)
            {
                ReturnBuildCpuData(build);
                continue;
            }

            entry.ReadyBuild = build with
            {
                Surface = uploadSurface ? build.Surface : Array.Empty<VoxelMeshData>(),
                CutCap = uploadCutCap ? build.CutCap : Array.Empty<VoxelMeshData>(),
                HasSurface = uploadSurface,
                HasCutCap = uploadCutCap
            };

            entry.ReadyRequest = request;
            entry.CutUploadIndex = 0;
            entry.UploadingCutCap.Clear();

            EnqueueReadyUpload(request.Key, entry);
        }
    }

    private void UploadReadyMeshes()
    {
        Stopwatch timer = Stopwatch.StartNew();
        GpuUploadMillisecondsLastFrame = 0d;
        int readyAtFrameStart = _readyUploadQueue.Count;

        for (int visited = 0; visited < readyAtFrameStart; visited++)
        {
            if (!_readyUploadQueue.TryDequeue(out ReadyUpload queued)) break;
            if (!_chunks.TryGetValue(queued.Key, out ChunkEntry? currentEntry) ||
                !ReferenceEquals(currentEntry, queued.Entry) ||
                queued.Generation != queued.Entry.UploadQueueGeneration)
                continue;

            ChunkEntry entry = queued.Entry;
            entry.UploadQueued = false;
            if (!entry.ReadyBuild.HasValue) continue;

            VoxelMeshBuildResult result = entry.ReadyBuild.Value;
            BuildRequest? request = entry.ReadyRequest;
            if (request == null ||
                request.Generation != entry.BuildGeneration ||
                request.RequestRevision != entry.RequestRevision ||
                request.PaletteVersion != _paletteVersion)
            {
                InvalidatePendingBuild(entry);
                continue;
            }

            try
            {
                while (result.HasCutCap && entry.CutUploadIndex < result.CutCap.Length)
                {
                    VoxelMeshData source = result.CutCap[entry.CutUploadIndex];
                    long payloadBytes = source.CpuPayloadBytes;
                    Mesh mesh = VoxelChunkMesher.UploadOne(source);
                    source.ReturnCpuArrays();
                    _gpuUploadPayloadBytesLastFrame += payloadBytes;
                    _totalGpuUploadPayloadBytes += payloadBytes;
                    entry.CutUploadIndex++;
                    entry.UploadingCutCap.Add(mesh);
                    GpuUploadsLastFrame++;
                    _totalGpuUploads++;
                }

                if (result.HasCutCap)
                {
                    foreach (Mesh oldMesh in entry.CutCap)
                    {
                        UnloadMesh(oldMesh);
                        _totalGpuUnloads++;
                    }
                    entry.CutCap = entry.UploadingCutCap.ToArray();
                    entry.UploadingCutCap.Clear();
                    SetCutCapGpuHash(queued.Key, result.CutCapHash, result.CutLayer);
                    entry.CutLayer = result.CutLayer;
                    RebuiltCutCaps++;
                }

                entry.ReadyBuild = null;
                entry.ReadyRequest = null;
                entry.CutUploadIndex = 0;
            }
            catch (Exception exception)
            {
                _totalBuildFailed++;
                entry.FailedRevision = request.RequestRevision;
                _logger.Error("MESH_GPU_UPLOAD_FAILED",
                    $"kind=cut-cap chunk=({queued.Key.X},{queued.Key.Y},{queued.Key.Z}) error={exception}");
                InvalidatePendingBuild(entry);
            }
        }

        GpuUploadMillisecondsLastFrame += timer.Elapsed.TotalMilliseconds;
    }

    private void EnqueueReadyUpload(ChunkKey key, ChunkEntry entry)
    {
        if (entry.UploadQueued)
            return;

        entry.UploadQueued = true;
        long generation = ++entry.UploadQueueGeneration;
        _readyUploadQueue.Enqueue(new ReadyUpload(key, entry, generation));
    }

    private void InvalidatePendingBuild(ChunkEntry entry)
    {
        entry.RunningBuild?.Cancellation.Cancel();
        entry.RunningBuild = null;

        entry.BuildQueued = false;
        entry.BuildGeneration++;
        entry.UploadQueued = false;
        entry.UploadQueueGeneration++;

        if (entry.ReadyBuild is VoxelMeshBuildResult readyBuild)
            ReturnBuildCpuData(readyBuild);

        if (entry.HasPendingSurface) ReturnMeshData(entry.PendingSurface);
        entry.PendingSurface = Array.Empty<VoxelMeshData>();
        entry.HasPendingSurface = false;

        entry.ReadyBuild = null;
        entry.ReadyRequest = null;
        entry.CutUploadIndex = 0;
        entry.GpuUploadRetryFrame = 0;
        entry.GpuUploadRetryPageVersion = long.MinValue;
        entry.GpuUploadRetryVersion = long.MinValue;

        foreach (Mesh mesh in entry.UploadingCutCap)
        {
            UnloadMesh(mesh);
            _totalGpuUnloads++;
        }
        entry.UploadingCutCap.Clear();
    }

    private static bool HasPendingWork(ChunkEntry entry) =>
        entry.RunningBuild != null ||
        entry.BuildQueued ||
        entry.HasPendingSurface ||
        entry.ReadyBuild.HasValue ||
        entry.UploadingCutCap.Count > 0;

    private bool IsCurrentMeshReady(ChunkEntry entry, SparseVoxelField field) =>
        entry.Built &&
        !entry.SurfaceDirty &&
        entry.BaseVersion == field.BaseVersion &&
        entry.PaletteVersion == _paletteVersion;

    private void AddVisible(ChunkKey key, ChunkEntry entry)
    {
        if (!entry.Built)
            return;

        entry.LastSeenFrame = _frame;
        _visible.Add((key, entry));
    }

    private bool AreCachedMeshesCurrent(
        SparseVoxelField.VoxelBounds bounds,
        SparseVoxelField field)
    {
        foreach (ChunkKey key in _visibleCandidateKeys)
        {
            int chunkSpan = ChunkCells * key.Step;
            int minX = key.X * chunkSpan;
            int minY = key.Y * chunkSpan;
            int minZ = key.Z * chunkSpan;
            int maxX = minX + chunkSpan;
            int maxY = minY + chunkSpan;
            int maxZ = minZ + chunkSpan;
            bool overlaps =
                minX < bounds.MaxX && bounds.MinX < maxX &&
                minY < bounds.MaxY && bounds.MinY < maxY &&
                minZ < bounds.MaxZ && bounds.MinZ < maxZ;
            if (!overlaps)
                continue;
            if (!_chunks.TryGetValue(key, out ChunkEntry? entry) ||
                !IsCurrentMeshReady(entry, field))
                return false;
        }
        return true;
    }

    private void SetLighting()
    {
        SetShaderValue(
            _shader, _surfaceTagDebugLocation,
            0, ShaderUniformDataType.Int);

        Vector3 direction = _palette.GetSunDirection();
        SetShaderValue(
            _shader, _sunDirectionLocation,
            direction, ShaderUniformDataType.Vec3);
        SetShaderValue(
            _shader, _ambientLightLocation,
            _palette.AmbientLight, ShaderUniformDataType.Float);
        SetShaderValue(
            _shader, _sunIntensityLocation,
            _palette.SunIntensity, ShaderUniformDataType.Float);
    }

    private void SetCutShader(bool enabled, float height)
    {
        SetShaderValue(
            _shader,
            _cutEnabledLocation,
            enabled ? 1 : 0,
            ShaderUniformDataType.Int);
        SetShaderValue(
            _shader,
            _cutHeightLocation,
            height,
            ShaderUniformDataType.Float);
    }

    private void SetLodShader(int role, float fade)
    {
        SetShaderValue(
            _shader, _lodRoleLocation,
            role, ShaderUniformDataType.Int);
        SetShaderValue(
            _shader, _lodFadeLocation,
            fade, ShaderUniformDataType.Float);
    }

    private void DiscardLegacyCutCap(ChunkKey key, ChunkEntry entry)
    {
        foreach (Mesh mesh in entry.CutCap)
        {
            UnloadMesh(mesh);
            _totalGpuUnloads++;
        }

        entry.CutCap = Array.Empty<Mesh>();

        _gpuMeshHashCache.TryGetValue(key, out ChunkGpuHashes current);
        _gpuMeshHashCache[key] = current with
        {
            HasCutCap = false,
            CutCapHash = 0UL,
            CutLayer = int.MinValue
        };
    }

    private void EnsureFieldSubscription(SparseVoxelField field)
    {
        if (ReferenceEquals(_observedField, field))
            return;

        if (_observedField != null)
            _observedField.Changed -= OnVoxelFieldChanged;

        _observedField = field;
        _observedField.Changed += OnVoxelFieldChanged;
        Interlocked.Increment(ref _cutSurfaceRevision);
        Interlocked.Exchange(ref _cutSurfaceDirty, 1);
        CancelPendingCutSurfaceBuild();
    }

    private void OnVoxelFieldChanged(SparseVoxelField.VoxelBounds bounds)
    {
        int activeLayer = _activeCutLayer;
        int requestedLayer = _cutSurfaceRequestedLayer;
        int targetLayer = _requestedCutLayer;
        bool intersectsActive = activeLayer >= 0 &&
            bounds.MinY <= activeLayer && bounds.MaxY > activeLayer - 1;
        bool intersectsRequested = requestedLayer >= 0 &&
            bounds.MinY <= requestedLayer && bounds.MaxY > requestedLayer - 1;
        bool intersectsTarget = targetLayer >= 0 &&
            bounds.MinY <= targetLayer && bounds.MaxY > targetLayer - 1;
        if (intersectsActive || intersectsRequested || intersectsTarget)
        {
            Interlocked.Increment(ref _cutSurfaceRevision);
            Interlocked.Exchange(ref _cutSurfaceDirty, 1);
            CancelPendingCutSurfaceBuild();
        }

        foreach ((ChunkKey key, ChunkEntry entry) in _chunks)
        {
            int chunkSpan = ChunkCells * key.Step;
            int halo = key.Step;
            int firstX = key.X * chunkSpan - halo;
            int firstY = key.Y * chunkSpan - halo;
            int firstZ = key.Z * chunkSpan - halo;
            int lastX = (key.X + 1) * chunkSpan + halo;
            int lastY = (key.Y + 1) * chunkSpan + halo;
            int lastZ = (key.Z + 1) * chunkSpan + halo;
            bool surfaceChanged =
                Intersects(firstX, lastX, bounds.MinX, bounds.MaxX) &&
                Intersects(firstY, lastY, bounds.MinY, bounds.MaxY) &&
                Intersects(firstZ, lastZ, bounds.MinZ, bounds.MaxZ);
            if (!surfaceChanged)
                continue;

            entry.SurfaceDirty = true;
            entry.RequestRevision++;
            entry.FailedRevision = int.MinValue;
            InvalidatePendingBuild(entry);
        }
    }

    private static bool Intersects(int minA, int maxA, int minB, int maxB) =>
        minA < maxB && minB < maxA;

    private static int DivideRoundUp(int value, int divisor) =>
        (value + divisor - 1) / divisor;

    private static int SumVertices(VoxelMeshData[] meshes)
    {
        int total = 0;
        foreach (VoxelMeshData mesh in meshes)
            total += mesh.VertexCount;
        return total;
    }

    private static int SumTriangles(VoxelMeshData[] meshes)
    {
        int total = 0;
        foreach (VoxelMeshData mesh in meshes)
            total += mesh.TriangleCount;
        return total;
    }

    internal static ulong ComputeMeshHash(VoxelMeshData[] meshes)
    {
        const ulong offset = 14695981039346656037UL;
        ulong hash = offset;
        AddHashUInt(ref hash, (uint)meshes.Length);

        foreach (VoxelMeshData mesh in meshes)
        {
            AddHashUInt(ref hash, (uint)mesh.VertexCount);
            AddHashUInt(ref hash, (uint)mesh.IndexCount);
            foreach (ushort materialId in mesh.TriangleMaterials)
                AddHashUInt(ref hash, materialId);

            foreach (ushort flags in mesh.TriangleFlags)
                AddHashUInt(ref hash, flags);

            foreach (Vector3 vertex in mesh.Vertices)
            {
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(vertex.X)));
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(vertex.Y)));
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(vertex.Z)));
            }

            foreach (Vector3 normal in mesh.Normals)
            {
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(normal.X)));
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(normal.Y)));
                AddHashUInt(ref hash, unchecked((uint)BitConverter.SingleToInt32Bits(normal.Z)));
            }

            foreach (byte color in mesh.Colors)
                AddHashByte(ref hash, color);

            foreach (ushort index in mesh.Indices)
                AddHashUInt(ref hash, index);
        }

        return hash;
    }

    private static void AddHashUInt(ref ulong hash, uint value)
    {
        AddHashByte(ref hash, (byte)value);
        AddHashByte(ref hash, (byte)(value >> 8));
        AddHashByte(ref hash, (byte)(value >> 16));
        AddHashByte(ref hash, (byte)(value >> 24));
    }

    private static void AddHashByte(ref ulong hash, byte value)
    {
        unchecked
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
    }

    private void SetSurfaceGpuHash(ChunkKey key, ulong hash)
    {
        _gpuMeshHashCache.TryGetValue(key, out ChunkGpuHashes current);
        _gpuMeshHashCache[key] = current with
        {
            HasSurface = true,
            SurfaceHash = hash
        };
    }

    private void SetCutCapGpuHash(ChunkKey key, ulong hash, int cutLayer)
    {
        _gpuMeshHashCache.TryGetValue(key, out ChunkGpuHashes current);
        _gpuMeshHashCache[key] = current with
        {
            HasCutCap = true,
            CutCapHash = hash,
            CutLayer = cutLayer
        };
    }

    private static void ReturnMeshData(VoxelMeshData[] meshes)
    {
        foreach (VoxelMeshData mesh in meshes)
            mesh.ReturnCpuArrays();
    }

    private static void ReturnBuildCpuData(VoxelMeshBuildResult build)
    {
        ReturnMeshData(build.Surface);
        ReturnMeshData(build.CutCap);
    }

    public int DetachLooseFragments(
        SparseVoxelField field,
        Vector3 centerMeters,
        Vector3 halfExtentsMeters)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(field);
        if (_dynamicFragments.AvailableSlots == 0)
            return 0;

        List<VoxelFragmentSnapshot> fragments = field.DetachLooseComponents(
            centerMeters,
            halfExtentsMeters,
            maximumFragments: 1);

        int detached = 0;
        foreach (VoxelFragmentSnapshot fragment in fragments)
        {
            if (_dynamicFragments.TryAdd(fragment, centerMeters, _palette, field))
            {
                detached++;
            }
            else
            {
                field.RestoreFragment(fragment);
            }
        }

        return detached;
    }

    public void BeginVoxelEdit() => _dynamicFragments.BeginEdit();

    public void EndVoxelEdit(bool commit) => _dynamicFragments.EndEdit(commit);

    public void UndoVoxelEdit() => _dynamicFragments.UndoLastEdit();

    public void RedoVoxelEdit() => _dynamicFragments.RedoLastEdit();

    public void ClearDynamicFragments()
    {
        ThrowIfDisposed();
        _dynamicFragments.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_observedField != null) _observedField.Changed -= OnVoxelFieldChanged;
        _observedField = null;

        CancelPendingCutSurfaceBuild();
        Task[] cutBuilds = _cutSurfaceBuildTasks.ToArray();
        if (cutBuilds.Length > 0)
        {
            try { Task.WhenAll(cutBuilds).GetAwaiter().GetResult(); }
            catch (Exception exception)
            {
                _logger.Error("CUT_SURFACE_WORKER_STOP_FAILED", exception.ToString());
            }
        }
        while (_cutSurfaceCompletions.TryDequeue(out CutSurfaceBuildResult completion))
            ReturnMeshData(completion.Meshes);
        while (_cutSurfaceBuildTasks.TryDequeue(out _)) { }

        foreach (Mesh mesh in _cutSurfaceMeshes)
        {
            if (mesh.VaoId == 0)
                continue;
            UnloadMesh(mesh);
            _totalGpuUnloads++;
        }
        _cutSurfaceMeshes = Array.Empty<Mesh>();

        foreach (ChunkEntry entry in _chunks.Values)
        {
            InvalidatePendingBuild(entry);
            if (entry.ReadyBuild is VoxelMeshBuildResult readyBuild)
                ReturnBuildCpuData(readyBuild);
            entry.Dispose();
        }

        foreach (GpuMeshPage page in _gpuPages.Values)
        {
            _totalGpuUnloads += page.Buffers.Count;
            page.Dispose();
        }

        Interlocked.Exchange(ref _workerStopping, 1);
        for (int i = 0; i < _workerTasks.Length; i++) _buildSignal.Release();
        while (_buildQueue.TryDequeue(out BuildRequest? pending))
        {
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
        }

        DrainCompletedBuildQueue();
        _dynamicFragments.Dispose();

        _chunks.Clear();
        _gpuPages.Clear();
        _worldBuildSnapshot = null;
        _snapshotField = null;
        _gpuMeshHashCache.Clear();
        _readyUploadQueue.Clear();
        _dirtyGpuPageKeys.Clear();
        _evictionQueue.Clear();
        _transitionCandidateScratch.Clear();
        _transitionEntriesScratch.Clear();
        _transitionCandidateKeys.Clear();
        _transitionVisible.Clear();
        _adaptiveNodeScratch.Clear();
        _baseCandidateScratch.Clear();
        _baseCandidateEntriesScratch.Clear();
        _baseCandidateKeys.Clear();
        _splitChunkKeys.Clear();
        _nextSplitChunkKeys.Clear();
        _visibleChunkKeys.Clear();
        _baseCandidateIndices.Clear();
        _visiblePages.Clear();
        _transitionVisiblePages.Clear();
        _visiblePageKeys.Clear();
        _transitionVisiblePageKeys.Clear();
        _inactiveLodChunkScratch.Clear();
        _coarseCandidateScratch.Clear();
        _coarseCandidateEntriesScratch.Clear();
        _coarseVisiblePages.Clear();
        _coarseCandidateKeys.Clear();
        _inactiveLodPageScratch.Clear();

        UnloadMaterial(_material);
        _logger.Write(RenderLogMode.ErrorsOnly, "VOXEL_RENDERER_STOP",
            $"requests={_totalBuildRequests} started={_totalBuildStarted} completed={_totalBuildCompleted} cancelled={_totalBuildCancelled} failed={_totalBuildFailed} stale={_totalStaleResults} gpuUploads={_totalGpuUploads} gpuUnloads={_totalGpuUnloads} cache={_chunks.Count}");
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);
}
