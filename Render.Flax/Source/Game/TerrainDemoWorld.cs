using System.Numerics;
using Core.Map;

internal static class TerrainDemoWorld
{
    public static SparseVoxelField Create()
    {
        SparseVoxelField field = new(
            width: 80,
            height: 48,
            depth: 80,
            baseDensity: static (x, y, z) =>
            {
                float height =
                    31.0f +
                    MathF.Sin(x * 0.105f) * 2.0f +
                    MathF.Cos(z * 0.087f) * 1.5f +
                    MathF.Sin((x + z) * 0.045f) * 0.8f;

                return (height - (y + 0.5f)) * SparseVoxelField.VoxelSizeMeters;
            },
            baseMaterial: static (_, _, _) => (ushort)1);

        field.CarveCapsule(
            new Vector3(4.0f, 2.0f, 0.35f),
            new Vector3(4.0f, 2.0f, 7.65f),
            0.8f);

        return field;
    }
}
