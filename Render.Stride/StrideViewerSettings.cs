using System.Text.Json;

namespace RimClone.Render.Stride;

public enum StrideCameraMode : byte
{
    Rts,
    Orbit,
    TopDown
}

public sealed class StrideViewerSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public int WindowWidth { get; set; } = 1600;
    public int WindowHeight { get; set; } = 900;
    public bool Fullscreen { get; set; }
    public int TargetFps { get; set; } = 144;
    public bool VSync { get; set; } = true;
    public bool Msaa4x { get; set; } = true;

    public StrideCameraMode CameraMode { get; set; } = StrideCameraMode.Rts;
    public float CameraMoveSpeed { get; set; } = 1f;
    public float CameraRotationSpeed { get; set; } = 1f;
    public float CameraPanSpeed { get; set; } = 1f;
    public float CameraZoomSpeed { get; set; } = 1f;
    public float CameraVerticalSpeed { get; set; } = 1f;

    public bool CutawayEnabled { get; set; }
    public float CutawayHeightMeters { get; set; } = 17f;
    public float CutawayStepMeters { get; set; } = 0.1f;
    public int TerrainMode { get; set; } = 0;
    public bool ShowHud { get; set; } = true;
    public bool ShowControls { get; set; } = true;
    public bool ShowPerformanceStats { get; set; } = true;
    public bool ShowCaveCoordinates { get; set; } = true;
    public float RenderDistanceMeters { get; set; } = 8000f;
    public bool RenderLoggingEnabled { get; set; }
    public int LogMode { get; set; } = 2;
    public StridePaletteSettings Palette { get; set; } = new();

    public static string GetSettingsPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = AppContext.BaseDirectory;

        return Path.Combine(root, "RimClone", "raylib-viewer-settings.json");
    }

    public static StrideViewerSettings Load()
    {
        try
        {
            string path = GetSettingsPath();
            if (!File.Exists(path))
                return new StrideViewerSettings();

            StrideViewerSettings? settings =
                JsonSerializer.Deserialize<StrideViewerSettings>(File.ReadAllText(path), JsonOptions);
            settings ??= new StrideViewerSettings();
            settings.Palette ??= new StridePaletteSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception error)
        {
            Console.WriteLine($"[Settings] Could not load viewer settings: {error.Message}");
            return new StrideViewerSettings();
        }
    }

    public void Save()
    {
        try
        {
            Normalize();
            string path = GetSettingsPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error)
        {
            Console.WriteLine($"[Settings] Could not save viewer settings: {error.Message}");
        }
    }

    public void Normalize()
    {
        WindowWidth = Math.Clamp(WindowWidth, 960, 7680);
        WindowHeight = Math.Clamp(WindowHeight, 540, 4320);
        int[] frameRates = { 30, 45, 60, 90, 120, 144, 165, 240, 0 };
        if (Array.IndexOf(frameRates, TargetFps) < 0)
            TargetFps = 144;

        if (!Enum.IsDefined(CameraMode))
            CameraMode = StrideCameraMode.Rts;
        CameraMoveSpeed = Math.Clamp(CameraMoveSpeed, 0.25f, 4f);
        CameraRotationSpeed = Math.Clamp(CameraRotationSpeed, 0.25f, 4f);
        CameraPanSpeed = Math.Clamp(CameraPanSpeed, 0.25f, 4f);
        CameraZoomSpeed = Math.Clamp(CameraZoomSpeed, 0.25f, 4f);
        CameraVerticalSpeed = Math.Clamp(CameraVerticalSpeed, 0.25f, 4f);
        RenderDistanceMeters = Math.Clamp(RenderDistanceMeters, 500f, 18000f);
        CutawayHeightMeters = float.IsFinite(CutawayHeightMeters)
            ? Math.Clamp(CutawayHeightMeters, 0f, 49.9f)
            : 17f;
        CutawayStepMeters = CutawayStepMeters >= 0.5f ? 1f : 0.1f;
        Palette ??= new StridePaletteSettings();
        Palette.Normalize();
    }
}

public sealed class StridePaletteSettings
{
    public StrideRgbSettings BaseRock { get; set; } = new(92, 96, 103);
    public StrideRgbSettings CutHatching { get; set; } = new(137, 143, 152);
    public StrideRgbSettings Background { get; set; } = new(31, 35, 43);
    public bool ShowCutHatching { get; set; } = true;
    public float SunDirectionX { get; set; } = -0.45f;
    public float SunDirectionY { get; set; } = 0.82f;
    public float SunDirectionZ { get; set; } = 0.35f;
    public float AmbientLight { get; set; } = 0.70f;
    public float SunIntensity { get; set; } = 0.58f;

    public void Normalize()
    {
        BaseRock ??= new StrideRgbSettings(92, 96, 103);
        CutHatching ??= new StrideRgbSettings(137, 143, 152);
        Background ??= new StrideRgbSettings(31, 35, 43);
        BaseRock.Normalize();
        CutHatching.Normalize();
        Background.Normalize();
        if (!float.IsFinite(SunDirectionX)) SunDirectionX = -0.45f;
        if (!float.IsFinite(SunDirectionY)) SunDirectionY = 0.82f;
        if (!float.IsFinite(SunDirectionZ)) SunDirectionZ = 0.35f;
        if (!float.IsFinite(AmbientLight)) AmbientLight = 0.70f;
        if (!float.IsFinite(SunIntensity)) SunIntensity = 0.58f;
        AmbientLight = Math.Clamp(AmbientLight, 0.05f, 1f);
        SunIntensity = Math.Clamp(SunIntensity, 0f, 1.5f);
    }
}

public sealed class StrideRgbSettings
{
    public int R { get; set; }
    public int G { get; set; }
    public int B { get; set; }

    public StrideRgbSettings() { }
    public StrideRgbSettings(int r, int g, int b) => (R, G, B) = (r, g, b);

    public void Normalize()
    {
        R = Math.Clamp(R, 0, 255);
        G = Math.Clamp(G, 0, 255);
        B = Math.Clamp(B, 0, 255);
    }
}
