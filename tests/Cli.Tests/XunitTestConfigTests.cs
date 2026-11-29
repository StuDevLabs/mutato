using Mutato;
using Xunit.Runner.Common;
using Xunit.Sdk;

namespace Cli.Tests;

/// <summary>
/// #679: on Microsoft.Testing.Platform an xUnit v3 suite keeps its runner settings in the <c>"xUnit"</c> section of
/// <c>testconfig.json</c>, which the build copies beside the test assembly as <c>&lt;assembly&gt;.testconfig.json</c>.
/// The in-process xUnit hosts load it as xUnit's own MTP entry point does: xunit.runner.json first, then each key the
/// section sets on top of it.
/// </summary>
public class XunitTestConfigTests
{
    readonly string root = Directory.CreateTempSubdirectory("mutato-xunit-testconfig-test").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(root, recursive: true);

    string TestDll => Path.Combine(root, "Suite.Tests.dll");

    void Write(string name, string text) => File.WriteAllText(Path.Combine(root, name), text);

    TestAssemblyConfiguration Load()
    {
        var config = new TestAssemblyConfiguration();
        XunitTestConfig.Load(config, TestDll);
        return config;
    }

    [Test]
    public async Task The_xunit_section_of_the_suites_testconfig_is_read()
    {
        // As Humanizer has it: a byte order mark, and settings only here.
        Write("Suite.Tests.testconfig.json", "﻿" + """
            {
              "xUnit": {
                "diagnosticMessages": true,
                "methodDisplay": "method",
                "parallelizeAssembly": true,
                "parallelizeTestCollections": false,
                "showLiveOutput": true
              },
              "codeCoverage": { "Configuration": { "Format": "cobertura" } }
            }
            """);

        var config = Load();

        await Assert.That(config.ParallelizeTestCollections).IsFalse();
        await Assert.That(config.MethodDisplay).IsEqualTo(TestMethodDisplay.Method);
        await Assert.That(config.DiagnosticMessages).IsTrue();
        await Assert.That(config.ShowLiveOutput).IsTrue();
        // xUnit's MTP reader has no parallelizeAssembly key: only xunit.runner.json sets it.
        await Assert.That(config.ParallelizeAssembly).IsNull();
    }

    [Test]
    public async Task Testconfig_wins_over_xunit_runner_json_key_by_key()
    {
        Write("xunit.runner.json", """
            { "parallelizeTestCollections": true, "maxParallelThreads": 3, "parallelizeAssembly": true }
            """);
        Write("Suite.Tests.testconfig.json", """
            { "xUnit": { "parallelizeTestCollections": false } }
            """);

        var config = Load();

        await Assert.That(config.ParallelizeTestCollections).IsFalse();
        // What the section leaves alone keeps xunit.runner.json's value.
        await Assert.That(config.MaxParallelThreads).IsEqualTo(3);
        await Assert.That(config.ParallelizeAssembly).IsTrue();
    }

    [Test]
    public async Task Values_are_read_as_xunits_mtp_reader_reads_them()
    {
        // MTP's configuration is case-insensitive and keeps comments and trailing commas; every value is a string to
        // xUnit, so "off" and "1" are booleans and a quoted number is a number.
        Write("Suite.Tests.testconfig.json", """
            {
              // the suite's comment
              "XUNIT": {
                "ParallelizeTestCollections": "off",
                "stopOnFail": "1",
                "maxParallelThreads": "2x",
                "longRunningTestSeconds": "7",
                "culture": "invariant",
                "explicit": "on",
                "methodDisplayOptions": "all",
              },
            }
            """);

        var config = Load();

        await Assert.That(config.ParallelizeTestCollections).IsFalse();
        await Assert.That(config.StopOnFail).IsTrue();
        await Assert.That(config.MaxParallelThreads).IsEqualTo(2 * Environment.ProcessorCount);
        await Assert.That(config.LongRunningTestSeconds).IsEqualTo(7);
        await Assert.That(config.Culture).IsEqualTo("");
        await Assert.That(config.ExplicitOption).IsEqualTo(ExplicitOption.On);
        await Assert.That(config.MethodDisplayOptions).IsEqualTo(TestMethodDisplayOptions.All);
    }

    [Test]
    public async Task A_value_xunit_would_not_parse_leaves_the_setting_alone()
    {
        Write("xunit.runner.json", """{ "parallelizeTestCollections": false }""");
        Write("Suite.Tests.testconfig.json", """
            { "xUnit": { "parallelizeTestCollections": "sometimes", "maxParallelThreads": -2 } }
            """);

        var config = Load();

        await Assert.That(config.ParallelizeTestCollections).IsFalse();
        await Assert.That(config.MaxParallelThreads).IsNull();
    }

    [Test]
    public async Task Only_the_suites_own_testconfig_counts()
    {
        // MTP reads <assembly>.testconfig.json beside the test app, not the project's testconfig.json by that name.
        Write("testconfig.json", """{ "xUnit": { "parallelizeTestCollections": false } }""");
        Write("Other.Tests.testconfig.json", """{ "xUnit": { "parallelizeTestCollections": false } }""");

        var config = Load();

        await Assert.That(config.ParallelizeTestCollections).IsNull();
    }

    [Test]
    [Arguments("""{ "xUnit": { "parallelizeTestCollections": false """)]
    // MTP refuses a key that appears twice in any case, a section as well as a value, before it reads either.
    [Arguments("""{ "xUnit": { "parallelizeTestCollections": false }, "XUNIT": { "maxParallelThreads": 1 } }""")]
    [Arguments("""{ "xUnit": { "stopOnFail": true, "StopOnFail": false } }""")]
    public async Task A_testconfig_mtp_could_not_read_stops_the_run_with_its_path(string json)
    {
        Write("Suite.Tests.testconfig.json", json);

        var e = Assert.Throws<InvalidOperationException>(() => Load());

        await Assert.That(e.Message).Contains("Suite.Tests.testconfig.json");
    }
}
