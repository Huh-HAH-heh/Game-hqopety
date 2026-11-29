using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Graphics;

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

        return Task.CompletedTask;
    }
}
