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
