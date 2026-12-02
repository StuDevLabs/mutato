using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Table-driven pins on the TFM negotiation policy. TFM lists are written
/// semicolon-joined, exactly as a csproj TargetFrameworks value reads. The host runtime
/// major is passed explicitly everywhere so no row's verdict moves when the test host
/// itself upgrades.
/// </summary>
public class TfmPolicyTests
{
    const int Host = 10;

    static string[] Tfms(string joined) => joined.Split(';');

    readonly List<string> _dirs = [];

    [After(Test)]
    public void DeleteTempDirs()
    {
        foreach (var dir in _dirs)
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Resolve with an explicit --tf ----------------------------------------------

    [Test]
    [Arguments("net8.0;net9.0", "net9.0", "net9.0")] // target produces it → honoured
    [Arguments("netstandard2.0;net8.0;net9.0", "net10.0", "net9.0")] // request above target max → nearest (Nerdbank.MessagePack)
    [Arguments("netstandard2.0;net8.0;net10.0", "net9.0", "net8.0")] // never a newer major than requested
    [Arguments("net11.0", "net10.0", "net11.0")] // nothing <= requested → newest modern (single entry short-circuits nothing: Resolve, not Pick)
    [Arguments("netstandard2.0;net472", "net10.0", "netstandard2.0")] // no modern TFM at all → first entry
    [Arguments("net10.0", "NET10.0", "net10.0")] // TFMs are case-insensitive: Stryker's target-framework "NET10.0" (fennecs)
    [Arguments("net8.0;net10.0;net11.0", "NET10.0", "net10.0")] // …not misread as unparseable, which falls to the newest
    [Arguments("netstandard2.0;netcoreapp3.1;net6.0", "net5.0", "netcoreapp3.1")] // netcoreappX.Y is .NET Core X.Y (#681)
    [Arguments("netstandard2.0;net40;net45;net461", "netcoreapp3.1", "netstandard2.0")] // CommandLineParser's --tf: no .NET Core build → first entry
    [Arguments("net461;netstandard2.0", "netcoreapp3.1", "netstandard2.0")] // …that isn't .NET Framework
    [Arguments("netcoreapp2.0;netcoreapp2.2", "netcoreapp2.1", "netcoreapp2.0")] // full versions: 2.2 is newer than 2.1
    [Arguments("netstandard2.0;netcoreapp3.1", "netcoreapp2.1", "netstandard2.0")] // a .NET Standard the request implements beats a newer Core
    [Arguments("netstandard2.1;netstandard2.0;netcoreapp3.1", "netcoreapp2.1", "netstandard2.0")] // netstandard2.1 needs Core 3.0
    public async Task Explicit_tf_clamps_to_what_the_target_really_builds(
        string targets,
        string requested,
        string expected)
    {
        await Assert.That(TfmPolicy.Resolve(Tfms(targets), requested, testsDll: null, hostMajor: Host)).IsEqualTo(
            expected);
    }

    // ---- Resolve without --tf: the pinned TFM (#78) ---------------------------------

    [Test]
    public async Task Pinned_tfm_wins_over_the_targets_max()
    {
        // A multi-target lib whose test ProjectReference pins the LOWER TFM must be
        // instrumented as that TFM, or the derived obj path is a phantom (#78).
        var tf = TfmPolicy.Resolve(
            Tfms("netstandard2.0;net8.0;net9.0"),
            requested: null,
            testsDll: null,
            pinned: "net8.0",
            hostMajor: Host);
        await Assert.That(tf).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pinned_tfm_the_target_does_not_produce_is_ignored()
    {
        var tf = TfmPolicy.Resolve(
            Tfms("net8.0;net9.0"),
            requested: null,
            testsDll: null,
            pinned: "net7.0",
            hostMajor: Host);
        await Assert.That(tf).IsEqualTo("net9.0");
    }

    // ---- Pick -----------------------------------------------------------------------

    [Test]
    [Arguments("netstandard2.0", "netstandard2.0")] // single TFM: returned as-is, even non-modern
    [Arguments("netstandard2.0;net8.0;net9.0", "net9.0")] // newest modern wins
    [Arguments("net8.0;net9.0;net10.0;net11.0", "net10.0")] // host-runtime cap: net11 unloadable on a net10 host (Splat)
    [Arguments("net11.0;net12.0", "net12.0")] // nothing loadable → the cap yields, newest modern
    [Arguments("netstandard2.0;net472", "netstandard2.0")] // no modern TFM → first entry
    [Arguments("net461;netcoreapp3.1", "netcoreapp3.1")] // CommandLineParser's tests: netcoreappX.Y is .NET Core (#681)
    [Arguments("netcoreapp3.1;net6.0", "net6.0")] // …ordered below net5+
    [Arguments("netcoreapp2.1;netcoreapp3.1", "netcoreapp3.1")] // …and among themselves
    [Arguments("net461;netstandard2.0", "netstandard2.0")] // never .NET Framework while something else is listed
    [Arguments("net461;net48", "net461")] // only .NET Framework: the first entry, which FrameworkOnlyTests refuses
    [Arguments("net8.0-windows;netcoreapp3.1", "netcoreapp3.1")] // a plain .NET TFM builds and loads on any OS: preferred
    [Arguments("net8.0;net8.0-windows", "net8.0")]
    [Arguments("net48;net8.0-windows", "net8.0-windows")] // …but never .NET Framework over a platform TFM
    public async Task Pick_prefers_the_newest_tfm_the_host_can_load(string tfms, string expected)
    {
        await Assert.That(TfmPolicy.Pick(Tfms(tfms), testsDll: null, hostMajor: Host)).IsEqualTo(expected);
    }

    // ---- The "newer than the host" note: once per run (#574) ------------------------

    [Test]
    public async Task Newer_tfms_are_named_once_when_the_tests_and_the_target_both_have_them()
    {
        // Stateless: both projects multi-target up to net11.0, and the line used to print once per Pick.
        var note = TfmPolicy.NewerThanHostNote(
            Host,
            Tfms("net462;net8.0;net9.0;net10.0;net11.0"),
            Tfms("netstandard2.0;net462;net8.0;net9.0;net10.0;net11.0"));
        await Assert.That(note).IsEqualTo("  ! skipping TFM(s) newer than the net10 host runtime: net11.0");
    }

    [Test]
    public async Task Newer_tfms_of_either_project_are_merged_in_version_order()
    {
        var note = TfmPolicy.NewerThanHostNote(Host, Tfms("net10.0;net12.0"), Tfms("net9.0;net11.0;net12.0"));
        await Assert.That(note).IsEqualTo("  ! skipping TFM(s) newer than the net10 host runtime: net11.0, net12.0");
    }

    [Test]
    public async Task A_netcoreapp_tfm_is_loadable_so_newer_ones_are_named()
    {
        var note = TfmPolicy.NewerThanHostNote(Host, Tfms("netcoreapp3.1;net11.0"));
        await Assert.That(note).IsEqualTo("  ! skipping TFM(s) newer than the net10 host runtime: net11.0");
    }

    [Test]
    [Arguments("net8.0;net9.0;net10.0")] // nothing newer than the host
    [Arguments("net11.0")] // a single TFM is built as-is: nothing skipped
    [Arguments("net11.0;net12.0")] // nothing loadable: the cap yields, nothing skipped
    public async Task Nothing_skipped_means_no_note(string tfms)
    {
        await Assert.That(TfmPolicy.NewerThanHostNote(Host, Tfms(tfms))).IsNull();
    }

    [Test]
    public async Task Pick_matches_the_test_assemblys_runtime_major()
    {
        // lunr-core / Shouldly shape: the tests run net8 while the lib maxes higher —
        // the instrumented TFM must match what the tests actually load.
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pick_reads_the_frameworks_array_form_too()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"9.0.0"}]}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0;net10.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_compares_the_runtimes_minor_version_too()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"2.1.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("netcoreapp2.1;netcoreapp2.2"), dll, hostMajor: Host)).IsEqualTo(
            "netcoreapp2.1");
    }

    [Test]
    public async Task Pick_falls_back_to_newest_when_the_runtime_major_has_no_matching_tfm()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"7.0.5"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_survives_a_malformed_runtimeconfig()
    {
        var dll = TestsDllWithRuntimeConfig("not json {");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    // ---- The first single-pass run: no test build yet --------------------------------

    [Test]
    [Arguments("net8.0;net9.0;net10.0", "net8.0", "net8.0")] // Html2Markdown: tests net8, lib maxes net10
    [Arguments("netstandard2.0;net8.0;net10.0", "net9.0", "net8.0")] // nearest the tests can consume, never newer
    [Arguments("net8.0;net9.0", "net7.0", "net9.0")] // nothing the tests can consume → newest, as before
    [Arguments("net8.0;net9.0", "netstandard2.1", "net9.0")] // a non-modern tests TFM says nothing → newest, as before
    [Arguments("netstandard2.0;netcoreapp3.1;net6.0", "netcoreapp3.1", "netcoreapp3.1")] // tests on netcoreapp3.1 (#681)
    [Arguments("netcoreapp2.1;netcoreapp2.2", "netcoreapp2.1", "netcoreapp2.1")] // full versions: never newer than the tests
    [Arguments("netcoreapp2.1;netcoreapp2.2", "netcoreapp2.2", "netcoreapp2.2")]
    [Arguments("netstandard2.0;netcoreapp3.1", "netcoreapp2.1", "netstandard2.0")] // the .NET Standard build they reference
    public async Task Without_a_built_tests_dll_the_tests_tfm_stands_in_for_its_runtime(
        string targets,
        string testsTf,
        string expected)
    {
        // Single-pass resolves the target TFM BEFORE anything is built, so on a clean checkout
        // the tests' runtimeconfig.json does not exist yet. The tests project's own TFM is
        // known by then and names the same runtime; without it the first run instrumented the
        // newest TFM and keyed its cache and obj path to that, while MSBuild built another.
        var dll = Path.Combine(
            Path.GetTempPath(),
            "cli-tests",
            "tfm-policy",
            Guid.NewGuid().ToString("N"),
            "Tests.dll");
        await Assert.That(
            TfmPolicy.Resolve(Tfms(targets), requested: null, dll, testsTf: testsTf, hostMajor: Host)).IsEqualTo(
            expected);
    }

    [Test]
    public async Task A_built_tests_dll_still_wins_over_the_tests_tfm()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"9.0.0"}}}""");
        await Assert.That(
            TfmPolicy.Pick(Tfms("net8.0;net9.0;net10.0"), dll, testsTf: "net8.0", hostMajor: Host)).IsEqualTo("net9.0");
    }

    // ---- Tests that target only .NET Framework (#681) ---------------------------------

    [Test]
    [Arguments("net461;net48")]
    [Arguments("net472")]
    [Arguments("NET48")]
    public async Task Tests_on_only_dotnet_framework_are_refused_plainly(string tfms)
    {
        var message = TfmPolicy.FrameworkOnlyTests(Tfms(tfms), "Tests.csproj", Host);
        await Assert.That(message).IsNotNull();
        await Assert.That(message!).StartsWith($"Tests.csproj targets only .NET Framework ({tfms})");
    }

    [Test]
    [Arguments("net461;netcoreapp3.1")] // CommandLineParser: a .NET Core TFM to build
    [Arguments("net48;net8.0")]
    [Arguments("netstandard2.0")] // not .NET Framework: left to the build
    [Arguments("net8.0-windows")]
    public async Task Tests_with_anything_but_dotnet_framework_go_on(string tfms)
    {
        await Assert.That(TfmPolicy.FrameworkOnlyTests(Tfms(tfms), "Tests.csproj", Host)).IsNull();
    }

    // ---- netstandard1.x targets: no AppDomain for the injected runtime (#767) ---------

    [Test]
    [Arguments("netstandard1.3")] // KaosCombinatorics at a80bd11
    [Arguments("netstandard1.0")]
    [Arguments("NETSTANDARD1.6")]
    public async Task A_netstandard1_target_is_refused_before_the_build(string tf)
    {
        var message = TfmPolicy.UnsupportedTarget(tf, "Combinatorics.csproj");
        await Assert.That(message).IsNotNull();
        await Assert.That(message!).StartsWith($"Combinatorics.csproj builds for {tf}");
        await Assert.That(message!).Contains("netstandard2.0");
        await Assert.That(message!).DoesNotContain("mutato bug");
    }

    [Test]
    [Arguments("netstandard2.0")]
    [Arguments("netstandard2.1")]
    [Arguments("net8.0")]
    [Arguments("netcoreapp3.1")]
    [Arguments("net8.0-windows")]
    public async Task Targets_with_an_AppDomain_go_on(string tf)
    {
        await Assert.That(TfmPolicy.UnsupportedTarget(tf, "Lib.csproj")).IsNull();
    }

    [Test]
    [Arguments("netstandard1.3;netstandard2.0", null, "netstandard2.0")] // the first entry was netstandard1.3
    [Arguments("netstandard1.6;net461", null, "netstandard1.6")] // nothing else a .NET test loads: refused by the caller
    [Arguments("netstandard1.3", null, "netstandard1.3")] // a lone TFM is returned as-is, then refused
    [Arguments("netstandard1.3;netstandard2.0", "net461", "netstandard2.0")] // a --tf with no .NET Core version
    [Arguments("netstandard1.3;netstandard2.0", "net10.0", "netstandard2.0")] // nearest already skips it
    [Arguments("netstandard1.3;net8.0", "net10.0", "net8.0")]
    public async Task A_multi_target_netstandard1_library_builds_another_tfm(
        string targets,
        string? requested,
        string expected)
    {
        await Assert.That(TfmPolicy.Resolve(Tfms(targets), requested, testsDll: null, hostMajor: Host)).IsEqualTo(
            expected);
    }

    /// <summary>A fake tests dll path whose sibling runtimeconfig.json has the given
    /// content — Pick never opens the dll itself, only the runtimeconfig.</summary>
    string TestsDllWithRuntimeConfig(string json)
    {
        var dir = Directory.CreateTempSubdirectory("mutato-tfm-policy-").FullName;
        _dirs.Add(dir);
        var dll = Path.Combine(dir, "Tests.dll");
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), json);
        return dll;
    }
}
