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

        StrideViewerSettings settings = StrideViewerSettings.Load();
        using Game game = new();
        game.Script.AddTask(() => Start(game, field, settings));
        game.Run();
    }

    private static Task Start(Game game, SparseVoxelField field, StrideViewerSettings settings)
    {
        game.Window.Title = "RimClone";

        Scene scene = game.SceneSystem.SceneInstance.RootScene;
        GraphicsCompositor compositor = GraphicsCompositorHelper.CreateDefault(
            enablePostEffects: true,
            clearColor: new Color(
                (byte)settings.Palette.Background.R,
                (byte)settings.Palette.Background.G,
                (byte)settings.Palette.Background.B));
        ConfigureUiStage(compositor);
        game.SceneSystem.GraphicsCompositor = compositor;

        StrideOrbitCameraController cameraController = new()
        {
            Field = field,
            Settings = settings
        };
        StrideLegacyViewerUi viewerUiController = new()
        {
            Settings = settings,
            Camera = cameraController
        };
        cameraController.Ui = viewerUiController;
        Entity camera = new("Terrain Camera")
        {
            new CameraComponent { Slot = compositor.Cameras[0].ToSlotId() },
            cameraController
        };
        scene.Entities.Add(camera);

        Entity viewerUi = new("Legacy RimClone Viewer UI")
        {
            new UIComponent
            {
                IsFullScreen = true,
                RenderGroup = RenderGroup.Group31
            },
            viewerUiController
        };
        scene.Entities.Add(viewerUi);

        Entity sun = new("Sun")
        {
            new LightComponent
            {
                Intensity = settings.Palette.SunIntensity,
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
            new LightComponent { Intensity = settings.Palette.AmbientLight, Type = new LightAmbient() }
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
            scene, game, field, terrainMaterial, settings.Palette,
            centerPageX: field.Width / 2 / SparseVoxelFieldFactory.PageSpanSamples,
            centerPageZ: field.Depth / 2 / SparseVoxelFieldFactory.PageSpanSamples);

        Console.WriteLine(
            "[RENDERER] STRIDE TERRAIN BACKEND ACTIVE | " +
            "legacy RTS camera, mouse controls and viewer UI enabled");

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


}
