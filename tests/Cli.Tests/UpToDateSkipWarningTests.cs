using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Orchestrator.UpToDateSkipPlausible gates the "target obj assembly not found" warning:
/// MSBuild can only skip the target's Csc as up to date when a previous build left outputs
/// in the output tree, so absence of the derived obj assembly is only suspicious once a
/// configuration dir exists there. Before the gate, every first-ever run — where the
/// assembly CANNOT exist yet — opened with a `!` warning about a perfectly normal state.
/// </summary>
public class UpToDateSkipWarningTests
{
    [Test]
    public async Task Never_built_tree_is_not_suspicious()
    {
        // First run: obj/mutato exists (mutato.build.props, stamp) but no configuration
        // dir — nothing MSBuild could deem up to date, so no warning.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato"));
            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll)).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("Debug/net8.0", "Debug/net10.0")]
    [Arguments("debug_net8.0", "debug_net10.0")]
    public async Task Forcing_the_compile_reaches_the_assembly_of_every_tfm(string asked, string built)
    {
        // #522: the tests' build compiles the target TFM they reference, not necessarily the one --tf names.
        var objDll = Path.Combine("/r", "obj", "mutato", asked, "SampleLib.dll");
        var all = Orchestrator.ObjAssembliesOfEveryTfm(objDll, "net8.0", ["net8.0", "net10.0", "netstandard2.0"])
            .Select(p => p.Replace('\\', '/')).ToList();
        await Assert.That(all).Contains($"/r/obj/mutato/{built}/SampleLib.dll");
        await Assert.That(all).Contains($"/r/obj/mutato/{asked}/SampleLib.dll");
        await Assert.That(all.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments("net8.0", ".NETCoreApp,Version=v10.0", ".NETCoreApp,Version=v10.0")]
    [Arguments("net10.0", ".NETCoreApp,Version=v10.0", null)]
    [Arguments("net48", ".NETFramework,Version=v4.8", null)]
    [Arguments("netstandard2.0", ".NETCoreApp,Version=v10.0", null)]
    [Arguments("net8.0", "", null)]
    public async Task A_tf_the_tests_dont_load_is_named(string tf, string loaded, string? said)
    {
        await Assert.That(Orchestrator.TfMismatch(tf, loaded)).IsEqualTo(said);
    }

    [Test]
    public async Task Sibling_tfm_outputs_keep_the_warning_armed()
    {
        // The genuine hazard (#78's shape): a previous build produced net9.0 outputs, the
        // derived path says net10.0 — the delete misses, the real assembly stays up to
        // date, and the run must warn that instrumentation may be skipped.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato", "Debug", "net9.0"));
            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
