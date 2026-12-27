using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The runtime a worker runs on is the one the tests' own runtimeconfig asks for, because a worker is the suite's own
/// app (<c>dotnet exec tests.dll</c> with the agent as a startup hook): what the run history keys verdicts by, the
/// suites the agent can't run in, and the one-line failure when that runtime isn't installed.
/// </summary>
public class WorkerRuntimeTests
{
    private const string InvariantTests = """
        { "runtimeOptions": {
          "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
          "configProperties": { "System.Globalization.Invariant": true, "System.GC.Server": false } } }
        """;

    private static string Key(string config) => WorkerPool.RuntimeKey(JsonNode.Parse(config)!.AsObject());

    [Test]
    public async Task The_history_key_names_the_runtime_and_moves_with_a_config_property()
    {
        var invariant = Key(InvariantTests);
        var icu = Key(InvariantTests.Replace(
            "\"System.Globalization.Invariant\": true", "\"System.Globalization.Invariant\": false"));
        var reordered = Key("""
            { "runtimeOptions": {
              "configProperties": { "System.GC.Server": false, "System.Globalization.Invariant": true },
              "framework": { "version": "10.0.0", "name": "Microsoft.NETCore.App" } } }
            """);
        var net8 = Key(InvariantTests.Replace("10.0.0", "8.0.0"));

        await Assert.That(invariant).StartsWith("10.0.0:");
        await Assert.That(icu).IsNotEqualTo(invariant);
        await Assert.That(reordered).IsEqualTo(invariant);
        await Assert.That(net8).StartsWith("8.0.0:");
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "worker-runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>The suite's test assembly in <paramref name="dir"/>, with <paramref name="config"/> as its runtimeconfig
    /// (none when null).</summary>
    private static string Suite(string dir, string? config)
    {
        var testsRc = Path.Combine(dir, "Suite.Tests.runtimeconfig.json");
        File.Delete(testsRc);
        if (config is not null)
        {
            File.WriteAllText(testsRc, config);
        }
        return Path.Combine(dir, "Suite.Tests.dll");
    }

    private static string Setup(string dir, string? config)
    {
        using var pool = new WorkerPool(
            Suite(dir, config),
            Path.Combine(dir, "Mutato.Cli.dll"),
            null,
            null,
            TimeProvider.System);
        return pool.RuntimeSetup;
    }

    [Test]
    public async Task Editing_only_the_tests_runtimeconfig_changes_the_history_setup()
    {
        var dir = TempDir();
        var invariant = Setup(dir, InvariantTests);
        var icu = Setup(dir, InvariantTests.Replace("\"System.Globalization.Invariant\": true",
            "\"System.Globalization.Invariant\": false"));
        var again = Setup(dir, InvariantTests);

        await Assert.That(invariant).IsNotEqualTo(icu);
        await Assert.That(again).IsEqualTo(invariant);
        await Assert.That(RunHistory.SetupOf("Suite.Tests.csproj", ".NETCoreApp,Version=v10.0", "Debug",
                runtime: invariant))
            .IsNotEqualTo(RunHistory.SetupOf("Suite.Tests.csproj", ".NETCoreApp,Version=v10.0", "Debug",
                runtime: icu));
    }

    /// <summary>A net6.0 suite's app can't load the net8.0 agent on net6 (System.Runtime 8.0 is not
    /// there), so it starts on the newest .NET installed, and its verdicts key apart from a run as written.</summary>
    [Test]
    [Arguments("6.0.0", true)]
    [Arguments("3.1.0", true)]
    [Arguments("8.0.0", false)]
    [Arguments("10.0.0", false)]
    public async Task Tests_older_than_the_agent_start_rolled_forward_to_the_latest_major(string version, bool rolls)
    {
        var dir = TempDir();
        var config = InvariantTests.Replace("10.0.0", version);
        var tests = Suite(dir, config);
        using var pool = new WorkerPool(tests, Path.Combine(dir, "Mutato.Cli.dll"), null, null, TimeProvider.System);
        using var slot = TestSlot.Take();
        var args = pool.ColdRunPsi(pool.Folder.Original, slot).ArgumentList.ToList();

        await Assert.That(WorkerPool.OlderThanAgent(JsonNode.Parse(config)!.AsObject())).IsEqualTo(rolls);
        await Assert.That(string.Join(' ', args.Take(args.IndexOf(tests) + 1)))
            .IsEqualTo(rolls ? $"exec --roll-forward LatestMajor {tests}" : $"exec {tests}");
        await Assert.That(pool.RuntimeSetup.StartsWith("latest-major:", StringComparison.Ordinal)).IsEqualTo(rolls);
    }

    [Test]
    public async Task Tests_without_a_runtimeconfig_have_an_empty_setup()
    {
        await Assert.That(Setup(TempDir(), null)).IsEqualTo("");
    }

    [Test]
    public async Task An_unreadable_runtimeconfig_is_never_reused()
    {
        var dir = TempDir();
        var first = Setup(dir, "{ not json");
        var second = Setup(dir, "{ not json");
        var good = Setup(dir, InvariantTests);

        await Assert.That(first).IsNotEqualTo("");
        await Assert.That(first).IsNotEqualTo(second);
        await Assert.That(first).IsNotEqualTo(good);
    }

    /// <summary>Where `--roll-forward LatestMajor` lands: the newest release, a preview only when nothing else is
    /// installed. The run history keys a rolled-forward suite on it, so installing a new major stops reuse.</summary>
    [Test]
    public async Task The_newest_installed_release_major_is_what_a_rolled_forward_suite_runs_on()
    {
        var shared = TempDir();
        foreach (var version in new[] { "8.0.31", "10.0.15", "11.0.0-rc.3.26522.148" })
        {
            Directory.CreateDirectory(Path.Combine(shared, version));
        }
        var previewsOnly = TempDir();
        Directory.CreateDirectory(Path.Combine(previewsOnly, "12.0.0-preview.1"));

        await Assert.That(WorkerPool.NewestReleaseMajor(shared)).IsEqualTo(10);
        await Assert.That(WorkerPool.NewestReleaseMajor(previewsOnly)).IsEqualTo(12);
        await Assert.That(WorkerPool.NewestReleaseMajor(Path.Combine(shared, "missing"))).IsNull();
    }

    private static readonly string HooksOffTests = InvariantTests.Replace("\"System.GC.Server\": false",
        "\"System.GC.Server\": false, \"System.StartupHookProvider.IsSupported\": false");

    [Test]
    public async Task Only_tests_without_a_runtimeconfig_are_refused()
    {
        var dir = TempDir();

        await Assert.That(WorkerPool.CannotHost(Suite(dir, InvariantTests))).IsNull();
        await Assert.That(WorkerPool.CannotHost(Suite(dir, HooksOffTests))).IsNull();
        await Assert.That(WorkerPool.CannotHost(Suite(dir, null))).Contains("no runtimeconfig.json");
        // Unreadable: the .NET host's own error says more than a guess.
        await Assert.That(WorkerPool.CannotHost(Suite(dir, "{ not json"))).IsNull();
    }

    /// <summary>PublishAot and PublishTrimmed turn startup hooks off in the build's runtimeconfig. A Debug build's
    /// dev file turns them back on, so its tests start as built; a Release build's start from a copy with only that
    /// switch on, which goes when the pool does.</summary>
    [Test]
    public async Task Tests_that_turn_startup_hooks_off_start_from_a_copy_with_only_hooks_on()
    {
        var dir = TempDir();
        var tests = Suite(dir, HooksOffTests);
        var dev = Path.ChangeExtension(tests, ".runtimeconfig.dev.json");
        File.WriteAllText(
            dev,
            """{ "runtimeOptions": { "configProperties": { "System.StartupHookProvider.IsSupported": true } } }""");
        await Assert.That(WorkerPool.HooksOff(tests)).IsFalse();
        using var slot = TestSlot.Take();
        using (var debug = new WorkerPool(tests, Path.Combine(dir, "Mutato.Cli.dll"), null, null, TimeProvider.System))
        {
            await Assert.That(debug.ColdRunPsi(debug.Folder.Original, slot).ArgumentList).DoesNotContain(
                "--runtimeconfig");
        }

        File.Delete(dev);
        await Assert.That(WorkerPool.HooksOff(tests)).IsTrue();
        string copy;
        using (var release = new WorkerPool(
            tests,
            Path.Combine(dir, "Mutato.Cli.dll"),
            null,
            null,
            TimeProvider.System))
        {
            var args = release.ColdRunPsi(release.Folder.Original, slot).ArgumentList.ToList();
            copy = args[args.IndexOf("--runtimeconfig") + 1];
            await Assert.That(args.IndexOf("--runtimeconfig")).IsLessThan(args.IndexOf(tests));
            await Assert.That(Path.GetFileName(copy)).IsEqualTo(
                Path.GetFileName(Path.ChangeExtension(tests, ".runtimeconfig.json")));
            var props = JsonNode.Parse(File.ReadAllText(copy))!["runtimeOptions"]!["configProperties"]!;
            await Assert.That(props["System.StartupHookProvider.IsSupported"]!.GetValue<bool>()).IsTrue();
            await Assert.That(props["System.Globalization.Invariant"]!.GetValue<bool>()).IsTrue();
            // The history keys the suite's own file, not the copy.
            await Assert.That(release.RuntimeSetup).IsEqualTo(Key(HooksOffTests));
        }
        await Assert.That(File.Exists(copy)).IsFalse();
    }

    // The .NET host's own message when the worker's runtime isn't installed, as a net10 muxer prints it.
    private const string HostMissing = """
        You must install or update .NET to run this application.

        App: /home/u/.dotnet/tools/.store/mutato/0.9.0/Mutato.Cli.dll
        Architecture: x64
        Framework: 'Microsoft.NETCore.App', version '12.0.0' (x64)
        .NET location: /usr/share/dotnet/

        The following frameworks were found:
          10.0.15 at [/usr/share/dotnet/shared/Microsoft.NETCore.App]
          11.0.0 at [/usr/share/dotnet/shared/Microsoft.NETCore.App]

        Learn more:
        https://aka.ms/dotnet/app-launch-failed
        """;

    [Test]
    public async Task A_missing_runtime_is_read_from_the_host_message()
    {
        await Assert.That(WorkerPool.MissingFramework(HostMissing))
            .IsEqualTo(("Microsoft.NETCore.App", "12.0.0", (string?)"/usr/share/dotnet/"));
        await Assert.That(WorkerPool.MissingFramework("Unhandled exception. System.Exception: boom")).IsNull();
        await Assert.That(WorkerPool.MissingFramework(null)).IsNull();
    }

    [Test]
    public async Task A_missing_runtime_fails_in_one_line()
    {
        var line = WorkerPool.StartFailure(HostMissing.ReplaceLineEndings("\r\n"), null, null, "/");

        await Assert.That(line).Contains("Microsoft.NETCore.App 12.0.0 isn't installed in /usr/share/dotnet");
        await Assert.That(line).DoesNotContain("\n");
    }
}
