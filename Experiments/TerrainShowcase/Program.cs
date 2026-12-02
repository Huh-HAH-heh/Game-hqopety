using System;
using System.IO;
using System.Numerics;
using Core.Map;
using RimClone.Render.Raylib;

internal static class Program
{
    private const ushort BaseMaterial = 1;
    private const ushort AccentMaterial = 2;

    private static void Main()
    {
        string localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            localData = AppContext.BaseDirectory;

        string profileDirectory = Path.Combine(
            localData,
            "RimClone",
            "TerrainShowcase");

        Environment.SetEnvironmentVariable(
            "RIMCLONE_VIEWER_SETTINGS_PATH",
            Path.Combine(profileDirectory, "settings.json"));

        Console.WriteLine("[Showcase] Creating a compact 384 x 384 m terrain field...");
        WorldMap world = new(
            regionsX: 2,
            regionsY: 2,
            layerCount: 500,
            useProceduralBaseDetail: false);
        BuildBaseSurface(world);
        BuildVoxelFeatures(world);

        int editBricks = world.Voxels.EditedChunkStorageCount;
        Console.WriteLine(
            $"[Showcase] World={world.TileWidth}x{world.TileHeight} m, " +
            $"editBricks={editBricks}, editBytes={world.Voxels.EstimatedStorageBytes:N0}");

        if (editBricks > 1536)
        {
            throw new InvalidOperationException(
                $"The showcase created {editBricks} edit bricks; " +
                "the demonstration budget is 1536 to leave atlas headroom.");
        }

        Console.WriteLine("[Showcase] F10 compares fullscreen raymarch with the voxel mesh backend.");
        RaylibTerrainViewer.RunShowcase(world);
    }

    private static void BuildBaseSurface(WorldMap world)
    {
        int width = world.TileWidth;
        int depth = world.TileHeight;
        int centerX = width / 2;
        int centerZ = depth / 2;
        ushort[] heights = new ushort[checked(width * depth)];

        for (int z = 0; z < depth; z++)
        {
            float dz = (z - centerZ) / 28f;

            for (int x = 0; x < width; x++)
            {
                float dx = (x - centerX) / 46f;
                float ridge = 22f * MathF.Exp(-(dx * dx + dz * dz));
                float undulation =
                    MathF.Sin(x * 0.021f) * MathF.Cos(z * 0.018f) * 0.18f;

                float heightMeters = Math.Clamp(
                    16.5f + ridge + undulation,
                    15f,
                    42f);

                heights[x + z * width] = checked((ushort)Math.Clamp(
                    (int)MathF.Round(heightMeters * WorldMap.HeightUnitsPerMeter),
                    1,
                    world.LayerCount));
            }
        }

        world.SetSurfaceHeightPatches(
            heights,
            patchSize: 1,
            materialId: BaseMaterial);
    }

    private static void BuildVoxelFeatures(WorldMap world)
    {
        float centerX = world.TileWidth * 0.5f;
        float centerZ = world.TileHeight * 0.5f;

        world.CarveVoxelCapsule(
            new Vector3(centerX - 70f, 18.5f, centerZ),
            new Vector3(centerX + 70f, 18.5f, centerZ),
            radiusMeters: 1.5f);

        world.CarveVoxelSphere(
            new Vector3(centerX, 20f, centerZ),
            radiusMeters: 4.5f);

        world.CarveVoxelCapsule(
            new Vector3(centerX, 20f, centerZ),
            new Vector3(centerX, 44f, centerZ),
            radiusMeters: 1.0f);

        world.AddVoxelSphere(
            new Vector3(centerX + 48f, 30f, centerZ + 20f),
            radiusMeters: 2.2f,
            materialId: AccentMaterial);

        world.AddVoxelCapsule(
            new Vector3(centerX + 34f, 27.5f, centerZ + 12f),
            new Vector3(centerX + 46f, 29.5f, centerZ + 19f),
            radiusMeters: 0.8f,
            materialId: AccentMaterial);
    }
}
