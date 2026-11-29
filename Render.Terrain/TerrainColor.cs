namespace RimClone.Render.Terrain;

public readonly struct TerrainColor
{
    public readonly byte R;
    public readonly byte G;
    public readonly byte B;
    public readonly byte A;

    public TerrainColor(byte r, byte g, byte b, byte a = 255)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }
}

/// <summary>
/// Renderer-neutral palette for CPU surface extraction. Lighting stays in
/// the engine material/shader rather than being baked into vertex colors.
/// </summary>
public sealed class TerrainMeshPalette
{
    public TerrainColor BaseRock { get; set; } = new(92, 96, 103, 255);

    public TerrainColor GetSurfaceColor(float height, ushort materialId) => BaseRock;
}
