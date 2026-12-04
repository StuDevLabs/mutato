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
