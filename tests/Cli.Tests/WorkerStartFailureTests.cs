using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #614: a suite whose discovery comes back empty used to end on the adapter's stack and "worker
/// failed to start" (semver: xunit.runner.visualstudio has no asset for its TFMs, so NuGet picks
/// the net462 adapter, which throws TypeLoadException in discovery on .NET). The last line says
/// plainly that the suite discovers no tests and points at plain <c>dotnet test</c>.
/// </summary>
public class WorkerStartFailureTests
{
    const string SemverStderr =
        "[vstest Warning] [xUnit.net 00:00:00.02] Exception discovering tests: System.TypeLoadException: "
        + "Could not load type 'System.Runtime.Remoting.Channels.IChannel' from assembly 'mscorlib'\n"
        + "VSTest host: [xunit.runner.visualstudio.testadapter.dll] discovered 0 tests in Semver.Test.dll\n";

    static readonly string Root = Path.Combine(Path.GetTempPath(), "semver");

    [Test]
    public async Task An_empty_discovery_says_so_and_names_the_dotnet_test_to_try()
    {
        var message = WorkerPool.StartFailure(SemverStderr,
            Path.Combine(Root, "Semver.Test", "Semver.Test.csproj"), selection: null, Root);

        await Assert.That(message).StartsWith("the suite discovers no tests");
        await Assert.That(message).Contains(
            "check plain `dotnet test " + Path.Combine("Semver.Test", "Semver.Test.csproj") + "`");
        await Assert.That(message).DoesNotContain("worker failed to start");
    }

    [Test]
    public async Task A_project_path_with_spaces_is_quoted()
    {
        var message = WorkerPool.StartFailure(SemverStderr,
            Path.Combine(Root, "My Tests", "My Tests.csproj"), selection: null, Root);

        await Assert.That(message).Contains(
            "`dotnet test \"" + Path.Combine("My Tests", "My Tests.csproj") + "\"`");
    }

    [Test]
    public async Task Without_a_project_it_suggests_a_bare_dotnet_test()
    {
        await Assert.That(WorkerPool.StartFailure(SemverStderr, testsProject: null, selection: null, Root))
            .Contains("check plain `dotnet test`:");
    }

    [Test]
    public async Task A_selection_that_leaves_nothing_points_at_the_flags_instead()
    {
        var message = WorkerPool.StartFailure(SemverStderr, Path.Combine(Root, "T.csproj"),
            TestSelection.From("NoSuchClass", null), Root);

        await Assert.That(message).Contains("for --test-class NoSuchClass");
        await Assert.That(message).Contains("leave a class with tests");
        await Assert.That(message).DoesNotContain("dotnet test");
    }

    [Test]
    public async Task Any_other_startup_death_keeps_the_plain_failure()
    {
        await Assert.That(
                WorkerPool.StartFailure("Unhandled exception. System.IO.FileNotFoundException", null, null, Root))
            .IsEqualTo("worker failed to start");
        await Assert.That(WorkerPool.StartFailure(null, null, null, Root)).IsEqualTo("worker failed to start");
    }
}
