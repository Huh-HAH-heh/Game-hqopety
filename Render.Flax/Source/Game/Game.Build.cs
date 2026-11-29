using System;
using System.IO;
using Flax.Build;
using Flax.Build.NativeCpp;

public class Game : GameModule
{
    public override void Init()
    {
        base.Init();
        BuildNativeCode = false;
    }

    public override void Setup(BuildOptions options)
    {
        base.Setup(options);
        options.ScriptingAPI.IgnoreMissingDocumentationWarnings = true;

        // Core is built by scripts/build-flax.ps1 before Flax compiles its scripts.
        string assembliesPath = Path.GetFullPath(
            Path.Combine(FolderPath, "..", "..", "Content", "Assemblies"));

        if (!Directory.Exists(assembliesPath))
            throw new InvalidOperationException(
                $"RimClone Core assemblies are missing: {assembliesPath}. " +
                "Run scripts/build-flax.ps1 to build Core before Flax.");

        foreach (string assemblyPath in Directory.GetFiles(assembliesPath, "*.dll"))
        {
            options.ScriptingAPI.FileReferences.Add(assemblyPath);
            options.ExternalModules.Add(
                new BuildOptions.ExternalModule(
                    BuildOptions.ExternalModule.Types.CSharp,
                    assemblyPath));
        }
    }
}
