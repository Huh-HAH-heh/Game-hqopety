using Flax.Build;
using Flax.Build.NativeCpp;

public class Game : GameModule
{
    public override void Init()
    {
        base.Init();

        // The terrain runtime is C#-only. No custom native game module is required
        // for the initial renderer integration.
        BuildNativeCode = false;
    }

    public override void Setup(BuildOptions options)
    {
        base.Setup(options);
        options.ScriptingAPI.IgnoreMissingDocumentationWarnings = true;
    }
}
