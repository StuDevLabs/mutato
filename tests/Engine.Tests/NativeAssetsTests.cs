namespace Engine.Tests;

/// <summary>
/// A suite whose dependency ships a native library only under runtimes/&lt;rid&gt;/native
/// (Microsoft.Data.Sqlite's e_sqlite3) runs green under `dotnet test`, which starts the runtime
/// with the test's deps.json. The in-process worker is `dotnet exec Mutato.Cli.dll`, so its native
/// search path was mutato's, and the suite's DllImport failed on every in-process host
/// (thomhurst/Kevlar's EF Core tests: baseline NOT green, "The type initializer for
/// 'Microsoft.Data.Sqlite.SqliteConnection' threw"). Each host loads the suite in a different
/// load context, so each one is run: tunit-runner and mtp the test-rooted context, tunit-direct and
/// xunit the Default context, vstest its adapter context.
/// </summary>
[NotInParallel("fixture:NativeAssets")]
public class NativeAssetsTests
{
    [Test]
    [Arguments("tunit-runner", "NativeAssets.Tests")]
    [Arguments("tunit-direct", "NativeAssets.Tests")]
    [Arguments("mtp", "NativeAssets.Tests")]
    [Arguments("xunit", "NativeAssets.XunitTests")]
    [Arguments("vstest", "NativeAssets.VsTests")]
    public async Task A_native_library_from_the_tests_deps_json_loads(string host, string testsProject)
    {
        Harness.CleanFixture("NativeAssets");
        var fx = Harness.Fixture("NativeAssets");
        var r = Harness.Mutate("NativeAssets",
            "--project", Path.Combine(fx, "NativeAssets", "NativeAssets.csproj"),
            "--tests-project", Path.Combine(fx, testsProject, testsProject + ".csproj"),
            "--host", host,
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
    }
}
