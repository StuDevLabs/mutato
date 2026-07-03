using System;
using System.Reflection;

/// <summary>
/// Runtime startup hook (must be in the global namespace, named StartupHook, with a
/// static Initialize) loaded via DOTNET_STARTUP_HOOKS into the cold .cctor test process.
///
/// The mutation runtime (MutantContext) is injected INTO the instrumented target, so there
/// is no shared Mutator.Runtime.dll. If the test project references the opt-in hooks, they
/// were compiled against `Mutator.Runtime` and would otherwise fail to bind (its dll is
/// removed to keep a single copy). This redirects that reference onto the target's injected
/// copy — the same assembly the tests load as the target — so every party shares one
/// MutantContext, exactly as the warm worker's resolver does.
///
/// Uses AppDomain.AssemblyResolve (not AssemblyLoadContext) so the hook stays on
/// netstandard2.0 and loads into any target-TFM test process.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        var target = Environment.GetEnvironmentVariable("MUTATE_TARGET_DLL");
        if (string.IsNullOrEmpty(target))
            return;

        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            new AssemblyName(e.Name).Name == "Mutator.Runtime" ? Assembly.LoadFrom(target) : null;
    }
}
