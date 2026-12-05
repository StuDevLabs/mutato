using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// WorkerPool.WorkerRuntimeConfig: the runtimeconfig every process that runs the suite starts under (#803). The worker
/// is `dotnet exec Mutato.Cli.dll`, so without it the suite runs on mutato's runtime with mutato's settings: net11 tests
/// can't load on net10, and a suite built for invariant globalization runs under ICU.
/// </summary>
public class WorkerRuntimeConfigTests
{
    // Mutato.Cli.runtimeconfig.json as the net10 SDK writes it.
    private const string Self = """
        {
          "runtimeOptions": {
            "tfm": "net10.0",
            "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
            "configProperties": {
              "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,
              "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": false
            }
          }
        }
        """;

    private static JsonObject Synthesize(string tests) =>
        WorkerPool.WorkerRuntimeConfig(JsonNode.Parse(Self)!.AsObject(), JsonNode.Parse(tests)!.AsObject())!;

    private static JsonObject Options(JsonObject config) => config["runtimeOptions"]!.AsObject();

    private static string[] Frameworks(JsonObject config) =>
        Options(config)["frameworks"]!.AsArray().Select(f => $"{f!["name"]} {f["version"]}").ToArray();

    [Test]
    public async Task Tests_on_a_newer_runtime_run_on_it()
    {
        var config = Synthesize("""
            { "runtimeOptions": { "tfm": "net11.0",
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" } } }
            """);

        await Assert.That(Frameworks(config)).IsEquivalentTo(["Microsoft.NETCore.App 11.0.0"]);
        await Assert.That(Options(config)["framework"]).IsNull();
    }

    [Test]
    public async Task A_prerelease_of_a_newer_major_is_newer()
    {
        var config = Synthesize("""
            { "runtimeOptions": {
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0-rc.3.26522.148" } } }
            """);

        await Assert.That(Frameworks(config)).IsEquivalentTo(["Microsoft.NETCore.App 11.0.0-rc.3.26522.148"]);
    }

    [Test]
    public async Task Older_tests_stay_on_mutatos_runtime_and_ignore_their_roll_forward()
    {
        // mutato's runtime hosts net8 tests by roll-forward, as it always has; the tests' rollForward is about theirs.
        var config = Synthesize("""
            { "runtimeOptions": { "rollForward": "Disable",
              "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0" } } }
            """);

        await Assert.That(Frameworks(config)).IsEquivalentTo(["Microsoft.NETCore.App 10.0.0"]);
        await Assert.That(Options(config)["rollForward"]).IsNull();
    }

    [Test]
    public async Task Newer_tests_bring_their_roll_forward()
    {
        var config = Synthesize("""
            { "runtimeOptions": { "rollForward": "LatestMajor",
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" } } }
            """);

        await Assert.That((string?)Options(config)["rollForward"]).IsEqualTo("LatestMajor");
    }

    [Test]
    public async Task Newer_tests_bring_the_roll_forward_on_their_runtime_entry()
    {
        // The host prefers a framework entry's own rollForward to the config-wide one: with 11 asked for under
        // LatestMajor and only 10 and 12 installed, the tests start on 12, and so must the worker.
        var config = Synthesize("""
            { "runtimeOptions": { "rollForward": "Minor",
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0", "rollForward": "LatestMajor" } } }
            """);

        var core = Options(config)["frameworks"]![0]!;
        await Assert.That((string?)core["rollForward"]).IsEqualTo("LatestMajor");
        await Assert.That((string?)Options(config)["rollForward"]).IsEqualTo("Minor");
    }

    [Test]
    public async Task Older_tests_leave_their_runtime_entrys_roll_forward()
    {
        var config = Synthesize("""
            { "runtimeOptions": {
              "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForward": "Disable" } } }
            """);

        await Assert.That(Options(config)["frameworks"]![0]!["rollForward"]).IsNull();
    }

    [Test]
    public async Task Both_framework_forms_are_read_with_the_single_one_first()
    {
        // The SDK writes one form per file, but the host reads both: "framework" first, then the array.
        var config = Synthesize("""
            { "runtimeOptions": {
              "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" },
              "frameworks": [ { "name": "Microsoft.AspNetCore.App", "version": "11.0.0" }, "junk" ] } }
            """);

        await Assert.That(Frameworks(config))
            .IsEquivalentTo(["Microsoft.NETCore.App 11.0.0", "Microsoft.AspNetCore.App 11.0.0"]);
    }

    [Test]
    public async Task Extra_shared_frameworks_are_added_on_the_workers_runtime_version()
    {
        var older = Synthesize("""
            { "runtimeOptions": { "frameworks": [
              { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
              { "name": "Microsoft.AspNetCore.App", "version": "8.0.0" } ] } }
            """);
        var newer = Synthesize("""
            { "runtimeOptions": { "frameworks": [
              { "name": "Microsoft.NETCore.App", "version": "11.0.0" },
              { "name": "Microsoft.AspNetCore.App", "version": "11.0.0" } ] } }
            """);

        await Assert.That(Frameworks(older))
            .IsEquivalentTo(["Microsoft.NETCore.App 10.0.0", "Microsoft.AspNetCore.App 10.0.0"]);
        await Assert.That(Frameworks(newer))
            .IsEquivalentTo(["Microsoft.NETCore.App 11.0.0", "Microsoft.AspNetCore.App 11.0.0"]);
    }

    [Test]
    public async Task Config_properties_are_the_tests()
    {
        // What <InvariantGlobalization>, <ServerGarbageCollector> and a RuntimeHostConfigurationOption write (Starling's
        // shape): the suite runs under them, and mutato's own two SDK defaults make way.
        var config = Synthesize("""
            { "runtimeOptions": {
              "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
              "configProperties": {
                "System.Globalization.Invariant": true,
                "System.Globalization.PredefinedCulturesOnly": true,
                "System.GC.Server": true,
                "System.Runtime.TieredPGO": true,
                "Starling.Knob": "on"
              } } }
            """);

        var properties = Options(config)["configProperties"]!.AsObject();
        await Assert.That(properties.Select(p => p.Key)).IsEquivalentTo([
            "System.Globalization.Invariant", "System.Globalization.PredefinedCulturesOnly", "System.GC.Server",
            "System.Runtime.TieredPGO", "Starling.Knob",
        ]);
        await Assert.That((bool)properties["System.Globalization.Invariant"]!).IsTrue();
        await Assert.That((string?)properties["Starling.Knob"]).IsEqualTo("on");
    }

    [Test]
    public async Task Tests_without_config_properties_leave_none()
    {
        var config = Synthesize("""
            { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }
            """);

        await Assert.That(Options(config)["configProperties"]).IsNull();
        await Assert.That((string?)Options(config)["tfm"]).IsEqualTo("net10.0");
    }

    [Test]
    public async Task Self_contained_tests_keep_mutatos_runtime_and_bring_their_properties()
    {
        var config = Synthesize("""
            { "runtimeOptions": {
              "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "10.0.3" } ],
              "configProperties": { "System.Globalization.Invariant": true } } }
            """);

        await Assert.That(Frameworks(config)).IsEquivalentTo(["Microsoft.NETCore.App 10.0.0"]);
        await Assert.That(Options(config)["configProperties"]!["System.Globalization.Invariant"]).IsNotNull();
    }

    [Test]
    public async Task No_runtime_options_means_mutatos_own_config()
    {
        var none = WorkerPool.WorkerRuntimeConfig(JsonNode.Parse(Self)!.AsObject(), new JsonObject());

        await Assert.That(none).IsNull();
    }

    private const string InvariantTests = """
        { "runtimeOptions": {
          "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
          "configProperties": { "System.Globalization.Invariant": true, "System.GC.Server": false } } }
        """;

    [Test]
    public async Task The_history_key_names_the_runtime_and_moves_with_a_config_property()
    {
        var invariant = WorkerPool.RuntimeKey(Synthesize(InvariantTests));
        var icu = WorkerPool.RuntimeKey(Synthesize(InvariantTests.Replace(
            "\"System.Globalization.Invariant\": true", "\"System.Globalization.Invariant\": false")));
        var reordered = WorkerPool.RuntimeKey(Synthesize("""
            { "runtimeOptions": {
              "configProperties": { "System.GC.Server": false, "System.Globalization.Invariant": true },
              "framework": { "version": "10.0.0", "name": "Microsoft.NETCore.App" } } }
            """));
        var newer = WorkerPool.RuntimeKey(Synthesize(InvariantTests.Replace("10.0.0", "11.0.0")));

        await Assert.That(invariant).StartsWith("10.0.0:");
        await Assert.That(icu).IsNotEqualTo(invariant);
        await Assert.That(reordered).IsEqualTo(invariant);
        await Assert.That(newer).StartsWith("11.0.0:");
    }

    [Test]
    public async Task The_history_key_moves_with_a_tests_runtime_change_the_worker_config_hides()
    {
        // Both stay on mutato's net10 runtime in the worker, but the cold phase's bare exec runs on what the tests ask for.
        const string Net8 = """
            { "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0" } } }
            """;
        var net9 = Net8.Replace("8.0.0", "9.0.0");
        var key8 = WorkerPool.RuntimeKey(Synthesize(Net8), JsonNode.Parse(Net8)!.AsObject());
        var key9 = WorkerPool.RuntimeKey(Synthesize(net9), JsonNode.Parse(net9)!.AsObject());

        await Assert.That(Synthesize(net9).ToJsonString()).IsEqualTo(Synthesize(Net8).ToJsonString());
        await Assert.That(key9).IsNotEqualTo(key8);
        await Assert.That(key8).StartsWith("10.0.0:");
    }

    [Test]
    public async Task A_newer_suites_extra_frameworks_keep_their_own_roll_forward()
    {
        var config = Synthesize("""
            { "runtimeOptions": { "rollForward": "Minor", "frameworks": [
              { "name": "Microsoft.NETCore.App", "version": "11.0.0", "rollForward": "LatestMajor" },
              { "name": "Microsoft.AspNetCore.App", "version": "11.0.0", "rollForward": "LatestMajor" },
              { "name": "Microsoft.WindowsDesktop.App", "version": "11.0.0" } ] } }
            """);
        var fx = Options(config)["frameworks"]!.AsArray();

        await Assert.That((string?)fx[1]!["rollForward"]).IsEqualTo("LatestMajor");
        await Assert.That(fx[2]!["rollForward"]).IsNull();
        await Assert.That((string?)Options(config)["rollForward"]).IsEqualTo("Minor");
    }

    [Test]
    public async Task A_newer_suites_extra_framework_keeps_its_own_version()
    {
        var config = Synthesize("""
            { "runtimeOptions": { "frameworks": [
              { "name": "Microsoft.NETCore.App", "version": "11.0.0" },
              { "name": "Microsoft.AspNetCore.App", "version": "11.0.1", "rollForward": "Disable" } ] } }
            """);

        await Assert.That(Frameworks(config))
            .IsEquivalentTo(["Microsoft.NETCore.App 11.0.0", "Microsoft.AspNetCore.App 11.0.1"]);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "worker-runtime-config", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A pool over a suite whose runtimeconfig is <paramref name="tests"/> (none when null), started by a
    /// mutato whose own is <see cref="Self"/>: its history key, and the worker runtimeconfig it wrote.</summary>
    private static (string Setup, string? Written) Pool(string dir, string? tests)
    {
        File.WriteAllText(Path.Combine(dir, "Mutato.Cli.runtimeconfig.json"), Self);
        var testsRc = Path.Combine(dir, "Suite.Tests.runtimeconfig.json");
        File.Delete(testsRc);
        if (tests is not null)
        {
            File.WriteAllText(testsRc, tests);
        }
        using var pool = new WorkerPool(Path.Combine(dir, "Suite.Tests.dll"), Path.Combine(dir, "Mutato.Cli.dll"),
            null, null);
        return (pool.RuntimeSetup, pool.RuntimeConfigPath);
    }

    [Test]
    public async Task Editing_only_the_tests_runtimeconfig_changes_the_history_setup()
    {
        var dir = TempDir();
        var invariant = Pool(dir, InvariantTests);
        var icu = Pool(dir, InvariantTests.Replace("\"System.Globalization.Invariant\": true",
            "\"System.Globalization.Invariant\": false"));
        var again = Pool(dir, InvariantTests);

        await Assert.That(invariant.Setup).IsNotEqualTo(icu.Setup);
        await Assert.That(again.Setup).IsEqualTo(invariant.Setup);
        await Assert.That(RunHistory.SetupOf("Suite.Tests.csproj", ".NETCoreApp,Version=v10.0", "Debug",
                runtime: invariant.Setup))
            .IsNotEqualTo(RunHistory.SetupOf("Suite.Tests.csproj", ".NETCoreApp,Version=v10.0", "Debug",
                runtime: icu.Setup));
    }

    [Test]
    public async Task The_worker_runtimeconfig_is_written_to_the_run_directory_for_the_user_alone()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "Mutato.Cli.runtimeconfig.json"), Self);
        File.WriteAllText(Path.Combine(dir, "Suite.Tests.runtimeconfig.json"), InvariantTests);
        using var pool = new WorkerPool(Path.Combine(dir, "Suite.Tests.dll"), Path.Combine(dir, "Mutato.Cli.dll"),
            null, null);
        var written = pool.RuntimeConfigPath!;

        await Assert.That(Path.GetDirectoryName(written)).IsEqualTo(RunTemp.Current.Dir);
        await Assert.That(File.ReadAllText(written)).Contains("System.Globalization.Invariant");
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That(File.GetUnixFileMode(written)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    public async Task A_pool_deletes_its_worker_runtimeconfig_when_disposed()
    {
        var (_, written) = Pool(TempDir(), InvariantTests);

        await Assert.That(written).IsNotNull();
        await Assert.That(File.Exists(written)).IsFalse();
    }

    [Test]
    public async Task Tests_without_a_runtimeconfig_keep_the_setup_as_it_was()
    {
        var (setup, written) = Pool(TempDir(), null);

        await Assert.That(setup).IsEqualTo("");
        await Assert.That(written).IsNull();
    }

    [Test]
    public async Task A_runtimeconfig_that_cant_be_carried_over_is_never_reused()
    {
        // The workers fall back to mutato's own config: its verdicts must not pass for the suite's, nor take theirs.
        var dir = TempDir();
        var first = Pool(dir, "{ not json");
        var second = Pool(dir, "{ not json");
        var good = Pool(dir, InvariantTests);

        await Assert.That(first.Setup).IsNotEqualTo("");
        await Assert.That(first.Setup).IsNotEqualTo(second.Setup);
        await Assert.That(first.Setup).IsNotEqualTo(good.Setup);
    }

    // The .NET host's own message when the worker's runtime isn't installed, as a net10 muxer prints it.
    private const string HostMissing = """
        You must install or update .NET to run this application.

        App: /home/u/.dotnet/tools/.store/dotnet-mutato/0.9.0/Mutato.Cli.dll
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
