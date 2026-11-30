using Core.Map;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.UI;
using Stride.UI;
using Stride.UI.Controls;
using Stride.UI.Panels;

namespace RimClone.Render.Stride;

public static class StrideTerrainGame
{
    public static void Run(SparseVoxelField field)
    {
        ArgumentNullException.ThrowIfNull(field);

        using Game game = new();
        game.Script.AddTask(() => Start(game, field));
        game.Run();
    }

    private static Task Start(Game game, SparseVoxelField field)
    {
        game.Window.Title = "RimClone — Stride terrain renderer";

        Scene scene = game.SceneSystem.SceneInstance.RootScene;
        GraphicsCompositor compositor = GraphicsCompositorHelper.CreateDefault(
            enablePostEffects: true,
            clearColor: new Color(31, 35, 43));
        ConfigureUiStage(compositor);
        game.SceneSystem.GraphicsCompositor = compositor;

        float centerX = field.Width * SparseVoxelField.VoxelSizeMeters * 0.5f;
        float centerZ = field.Depth * SparseVoxelField.VoxelSizeMeters * 0.5f;
        float surfaceY = FindSurfaceHeight(field, field.Width / 2, field.Depth / 2);
        float cameraHeight = surfaceY + 18f;

        Entity camera = new("Terrain Camera")
        {
            new CameraComponent { Slot = compositor.Cameras[0].ToSlotId() },
            new TerrainFlyCamera { MoveSpeed = 18f, FastMultiplier = 4f }
        };
        camera.Transform.Position = new Vector3(centerX, cameraHeight, centerZ - 28f);
        camera.Transform.Rotation = Quaternion.RotationYawPitchRoll(
            0f, MathUtil.DegreesToRadians(-28f), 0f);
        scene.Entities.Add(camera);

        Entity sun = new("Sun")
        {
            new LightComponent
            {
                Intensity = 18f,
                Type = new LightDirectional
                {
                    Color = new ColorRgbProvider(Color.White),
                    Shadow = { Enabled = true }
                }
            }
        };
        sun.Transform.Rotation =
            Quaternion.RotationX(MathUtil.DegreesToRadians(-48f)) *
            Quaternion.RotationY(MathUtil.DegreesToRadians(-25f));
        scene.Entities.Add(sun);
        scene.Entities.Add(new Entity("Ambient")
        {
            new LightComponent { Intensity = 0.22f, Type = new LightAmbient() }
        });

        Material terrainMaterial = Material.New(
            game.GraphicsDevice,
            new MaterialDescriptor
            {
                Attributes =
                {
                    DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                    Diffuse = new MaterialDiffuseMapFeature
                    {
                        DiffuseMap = new ComputeVertexStreamColor()
                    }
                }
            });

        SparseVoxelFieldFactory.Create(
            scene, game, field, terrainMaterial, centerPageX: field.Width / 2 / SparseVoxelFieldFactory.PageSpanSamples,
            centerPageZ: field.Depth / 2 / SparseVoxelFieldFactory.PageSpanSamples);

        AddRendererBanner(game, scene);
        Console.WriteLine(
            "[RENDERER] STRIDE VOXEL TERRAIN RENDERER ACTIVE | " +
            "source=WorldMap.Voxels | Surface Nets | storage=0.1m | render=0.4m | Stride 4.4.3");

        return Task.CompletedTask;
    }

    private static float FindSurfaceHeight(SparseVoxelField field, int x, int z)
    {
        for (int y = field.Height; y >= 0; y--)
        {
            if (field.GetDensity(x, y, z) > 0f)
                return (y + 1) * SparseVoxelField.VoxelSizeMeters;
        }

        return field.Height * SparseVoxelField.VoxelSizeMeters * 0.5f;
    }

    private static void ConfigureUiStage(GraphicsCompositor compositor)
    {
        SceneCameraSlot cameraSlot = compositor.Cameras[0];
        ForwardRenderer forwardRenderer = (ForwardRenderer)compositor.SingleView;

        RenderGroupMask allGroups = Enum.GetValues<RenderGroupMask>()
            .Aggregate((mask, next) => mask | next);
        RenderGroupMask nonUiGroups = allGroups & ~RenderGroupMask.Group31;

        RenderStage uiStage = new("UiStage", "Main")
        {
            SortMode = new BackToFrontSortMode()
        };
        compositor.RenderStages.Add(uiStage);

        compositor.RenderFeatures.Add(new UIRenderFeature
        {
            RenderStageSelectors =
            {
                new SimpleGroupToRenderStageSelector
                {
                    RenderStage = forwardRenderer.TransparentRenderStage,
                    EffectName = "Test",
                    RenderGroup = nonUiGroups
                },
                new SimpleGroupToRenderStageSelector
                {
                    RenderStage = uiStage,
                    EffectName = "UiStage",
                    RenderGroup = RenderGroupMask.Group31
                }
            }
        });

        SceneRendererCollection collection = new()
        {
            new SceneCameraRenderer
            {
                Child = forwardRenderer,
                Camera = cameraSlot,
                RenderMask = nonUiGroups
            }
        };

        if (compositor.Game is SceneRendererCollection existing)
        {
            foreach (SceneRendererBase child in existing.Children)
            {
                if (child is SceneCameraRenderer { Child: var viewed } &&
                    ReferenceEquals(viewed, forwardRenderer))
                    continue;

                collection.Children.Add(child);
            }
        }

        collection.Children.Add(new SceneCameraRenderer
        {
            Camera = cameraSlot,
            Child = new SingleStageRenderer { RenderStage = uiStage },
            RenderMask = RenderGroupMask.Group31
        });

        compositor.Game = collection;
    }

    private static void AddRendererBanner(Game game, Scene scene)
    {
        SpriteFont font = game.Content.Load<SpriteFont>("/Stride.Engine/StrideDefaultFont");

        Canvas panel = new()
        {
            Width = 760,
            Height = 104,
            BackgroundColor = new Color(8, 18, 30, 235),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        panel.Children.Add(new TextBlock
        {
            Text = "STRIDE RENDERER ACTIVE — REAL RIMCLONE WORLD\nSurface Nets  |  0.1 m storage  |  0.4 m render sampling",
            TextColor = new Color(95, 255, 225),
            OutlineColor = Color.Black,
            OutlineThickness = 1.5f,
            Font = font,
            TextSize = 22,
            Margin = new Thickness(16, 12, 16, 0),
            Width = 728,
            Height = 88,
            WrapText = false
        });

        Entity banner = new("Stride renderer identity")
        {
            new UIComponent
            {
                IsFullScreen = true,
                Page = new UIPage { RootElement = panel },
                RenderGroup = RenderGroup.Group31
            }
        };

        scene.Entities.Add(banner);
    }
}
