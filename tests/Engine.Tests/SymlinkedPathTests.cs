namespace Engine.Tests;

[NotInParallel("fixture:SymlinkedPath")]
public class SymlinkedPathTests
{
    [Test]
    public async Task Symlinked_entry_path_keeps_transitive_package_refs_flowing()
    {
        // NuGet keys the restore graph by project full path. Invoke mutato with --project /
        // --tests-project paths whose directory chain contains a symlink — exactly what a repo
        // cloned under macOS /tmp (-> /private/tmp) gets — and restore splits identity: the
        // entry project keeps the symlinked path while the ProjectReference walk registers the
        // target under its RESOLVED path. The closure join misses, the target's
        // PackageReferences stop flowing transitively, and the test compile fails with a
        // phantom CS0234/CS0246 on ILogger/NullLogger (which only arrive through the target's
        // Microsoft.Extensions.Logging.Abstractions dep) while the direct Dekaf.dll-style P2P
        // reference still works (the Dekaf Producer failure, issue #23). The CLI canonicalizes
        // user-supplied project paths, so this run must reach a green baseline. Deterministic:
        // the identity split fails EVERY build, not intermittently — the apparent flakiness in
        // the field was absolute-symlinked vs cd-relative command shapes.
        Harness.CleanFixture("SymlinkedPath");
        var link = Path.Combine(Harness.ScratchDir("SymlinkedPathTests"), "via-symlink");
        try
        {
            Directory.CreateSymbolicLink(link, Harness.Fixture("SymlinkedPath"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Skip.Test($"cannot create symlinks here: {e.Message}");   // e.g. Windows without dev mode
        }

        var mutate = Harness.Mutate("SymlinkedPath",
            "--project", Path.Combine(link, "SymlinkedPath/SymlinkedPath.csproj"),
            "--tests-project", Path.Combine(link, "SymlinkedPath.Tests/SymlinkedPath.Tests.csproj"),
            "--baseline-only");

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode == 0).IsTrue().Because(
            $"--baseline-only exited {mutate.ExitCode} (0 = green); a symlinked entry path dropped the "
            + "transitive Microsoft.Extensions.Logging.Abstractions flow (phantom CS0234):\n" + mutate.Merged);
        await Assert.That(mutate.StdOut).Contains("baseline green");
    }
}
