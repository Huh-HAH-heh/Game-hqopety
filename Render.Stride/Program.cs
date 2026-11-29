using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Graphics;
using Stride.Graphics.Font;
using Stride.Rendering.Fonts;
using Stride.UI;
using Stride.UI.Controls;

internal static class Program
{
    private static void Main()
    {
        using Game game = new();
        game.Script.AddTask(() => Start(game));
        game.Run();
    }

    private static Task Start(Game game)
    {
        game.Window.Title = "RimClone — Stride terrain renderer";

        Scene scene = game.SceneSystem.SceneInstance.RootScene;
        GraphicsCompositor compositor = GraphicsCompositorHelper.CreateDefault(
            enablePostEffects: true,
            clearColor: new Color(31, 35, 43));
        game.SceneSystem.GraphicsCompositor = compositor;

        Entity camera = new("Terrain Camera")
        {
            new CameraComponent { Slot = compositor.Cameras[0].ToSlotId() },
            new TerrainFlyCamera()
        };
        camera.Transform.Position = new Vector3(4.0f, 5.0f, -5.0f);
        camera.Transform.Rotation = Quaternion.RotationYawPitchRoll(
            0f, MathUtil.DegreesToRadians(-12f), 0f);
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

        SparseVoxelFieldFactory.Create(scene, game, terrainMaterial);
        AddRendererBanner(game, scene);
        Console.WriteLine("[RENDERER] STRIDE VOXEL TERRAIN RENDERER ACTIVE | Surface Nets | 0.1 m step | Stride 4.4.3");

        return Task.CompletedTask;
    }

    private static void AddRendererBanner(Game game, Scene scene)
    {
        GameFontSystem gameFontSystem = game.Services.GetService<GameFontSystem>()
            ?? throw new InvalidOperationException("Stride GameFontSystem service is unavailable.");

        string fontsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string fontPath = Path.Combine(fontsDirectory, "arial.ttf");
        if (!File.Exists(fontPath))
            fontPath = Path.Combine(fontsDirectory, "segoeui.ttf");
        if (!File.Exists(fontPath))
            throw new FileNotFoundException("Could not find Arial or Segoe UI in the Windows Fonts folder.", fontPath);

        FontSystem fontSystem = gameFontSystem.FontSystem;
        fontSystem.RuntimeFonts.RegisterFont("RimCloneRendererBanner", fontPath);
        SpriteFont font = fontSystem.LoadRuntimeFont("RimCloneRendererBanner", 22f)
            ?? throw new InvalidOperationException("Could not load the Stride renderer banner font.");

        Entity banner = new("Stride renderer banner")
        {
            new UIComponent
            {
                IsFullScreen = true,
                Page = new UIPage
                {
                    RootElement = new TextBlock
                    {
                        Text = "STRIDE VOXEL TERRAIN RENDERER ACTIVE\\nSurface Nets  |  native 0.1 m step  |  Stride 4.4.3",
                        Font = font,
                        TextSize = 22f,
                        TextColor = new Color(95, 255, 225),
                        OutlineColor = new Color(0, 0, 0),
                        OutlineThickness = 1.5f,
                        BackgroundColor = new Color(10, 20, 34),
                        Width = 650,
                        Height = 82,
                        Margin = new Thickness(16, 16, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        WrapText = false
                    }
                }
            }
        };

        scene.Entities.Add(banner);
    }
}
