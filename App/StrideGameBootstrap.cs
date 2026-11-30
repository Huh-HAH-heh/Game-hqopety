using Core.Map;
using RimClone.Render.Stride;
using World;

namespace RimClone.App;

public static class StrideGameBootstrap
{
    public static void Run()
    {
        Console.WriteLine("[Game] Generating RimClone world for Stride renderer...");

        WorldMap worldMap = new(
            regionsX: 12,
            regionsY: 12);
        WorldGenerator.GenerateSmooth(worldMap);

        string voxelSavePath = GetVoxelSavePath();
        try
        {
            if (worldMap.LoadVoxelEdits(voxelSavePath))
                Console.WriteLine($"[Voxel] Restored edited chunks: {voxelSavePath}");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"[Voxel] Could not load terrain edits from '{voxelSavePath}': {exception.Message}");
        }

        Console.WriteLine(
            $"[World] Generated {worldMap.TileWidth}x{worldMap.TileHeight} columns; " +
            $"voxel field={worldMap.Voxels.Width}x{worldMap.Voxels.Height}x{worldMap.Voxels.Depth}.");

        StrideTerrainGame.Run(worldMap.Voxels);
    }

    private static string GetVoxelSavePath()
    {
        string? configuredPath =
            Environment.GetEnvironmentVariable("RIMCLONE_VOXEL_SAVE_PATH");
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return Path.GetFullPath(configuredPath);

        string localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        string root = string.IsNullOrWhiteSpace(localData)
            ? AppContext.BaseDirectory
            : localData;
        return Path.Combine(root, "RimClone", "voxel-terrain.rvx");
    }
}
