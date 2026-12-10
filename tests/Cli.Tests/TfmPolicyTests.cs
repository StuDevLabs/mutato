using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Table-driven pins on the TFM negotiation policy. TFM lists are written
/// semicolon-joined, exactly as a csproj TargetFrameworks value reads.
/// </summary>
public class TfmPolicyTests
{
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
    [Arguments("netstandard2.0;net8.0;net9.0", "net10.0", "net9.0")] // request above target max → nearest
    [Arguments("netstandard2.0;net8.0;net10.0", "net9.0", "net8.0")] // never a newer major than requested
    [Arguments("net11.0", "net10.0", "net11.0")] // nothing <= requested → newest modern (single entry short-circuits nothing: Resolve, not Pick)
    [Arguments("netstandard2.0;net472", "net10.0", "netstandard2.0")] // no modern TFM at all → first entry
    [Arguments("net10.0", "NET10.0", "net10.0")] // TFMs are case-insensitive: Stryker's target-framework "NET10.0"
    [Arguments("net8.0;net10.0;net11.0", "NET10.0", "net10.0")] // …not misread as unparseable, which falls to the newest
    [Arguments("netstandard2.0;netcoreapp3.1;net6.0", "net5.0", "netcoreapp3.1")] // netcoreappX.Y is .NET Core X.Y
    [Arguments("netstandard2.0;net40;net45;net461", "netcoreapp3.1", "netstandard2.0")] // no .NET Core build → first entry
    [Arguments("net461;netstandard2.0", "netcoreapp3.1", "netstandard2.0")] // …that isn't .NET Framework
    [Arguments("netcoreapp2.0;netcoreapp2.2", "netcoreapp2.1", "netcoreapp2.0")] // full versions: 2.2 is newer than 2.1
    [Arguments("netstandard2.0;netcoreapp3.1", "netcoreapp2.1", "netstandard2.0")] // a .NET Standard the request implements beats a newer Core
    [Arguments("netstandard2.1;netstandard2.0;netcoreapp3.1", "netcoreapp2.1", "netstandard2.0")] // netstandard2.1 needs Core 3.0
    public async Task Explicit_tf_clamps_to_what_the_target_really_builds(
        string targets,
        string requested,
        string expected)
    {
        await Assert.That(TfmPolicy.Resolve(Tfms(targets), requested, testsDll: null)).IsEqualTo(
            expected);
    }

    // ---- Resolve without --tf: the pinned TFM ---------------------------------

    [Test]
    public async Task Pinned_tfm_wins_over_the_targets_max()
    {
        // A multi-target lib whose test ProjectReference pins the LOWER TFM must be
        // instrumented as that TFM, or the derived obj path is a phantom.
        var tf = TfmPolicy.Resolve(
            Tfms("netstandard2.0;net8.0;net9.0"),
            requested: null,
            testsDll: null,
            pinned: "net8.0");
        await Assert.That(tf).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pinned_tfm_the_target_does_not_produce_is_ignored()
    {
        var tf = TfmPolicy.Resolve(
            Tfms("net8.0;net9.0"),
            requested: null,
            testsDll: null,
            pinned: "net7.0");
        await Assert.That(tf).IsEqualTo("net9.0");
    }

    // ---- Pick -----------------------------------------------------------------------

    [Test]
    [Arguments("netstandard2.0", "netstandard2.0")] // single TFM: returned as-is, even non-modern
    [Arguments("netstandard2.0;net8.0;net9.0", "net9.0")] // newest modern wins
    [Arguments("net8.0;net9.0;net10.0;net11.0", "net11.0")] // no cap at mutato's runtime: the tests run on their own
    [Arguments("netstandard2.0;net472", "netstandard2.0")] // no modern TFM → first entry
    [Arguments("net461;netcoreapp3.1", "netcoreapp3.1")] // netcoreappX.Y is .NET Core
    [Arguments("netcoreapp3.1;net6.0", "net6.0")] // …ordered below net5+
    [Arguments("netcoreapp2.1;netcoreapp3.1", "netcoreapp3.1")] // …and among themselves
    [Arguments("net461;netstandard2.0", "netstandard2.0")] // never .NET Framework while something else is listed
    [Arguments("net461;net48", "net461")] // only .NET Framework: the first entry, which FrameworkOnlyTests refuses
    [Arguments("net8.0-windows;netcoreapp3.1", "netcoreapp3.1")] // a plain .NET TFM builds and loads on any OS: preferred
    [Arguments("net8.0;net8.0-windows", "net8.0")]
    [Arguments("net48;net8.0-windows", "net8.0-windows")] // …but never .NET Framework over a platform TFM
    public async Task Pick_prefers_the_newest_tfm(string tfms, string expected)
    {
        await Assert.That(TfmPolicy.Pick(Tfms(tfms), testsDll: null)).IsEqualTo(expected);
    }

    [Test]
    public async Task A_target_newer_than_mutatos_runtime_is_picked_for_tests_on_it()
    {
        // A net10;net11 library tested by net11 tests is instrumented as the net11 build the tests load.
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net10.0;net11.0"), dll)).IsEqualTo("net11.0");
    }

    [Test]
    public async Task Pick_matches_the_test_assemblys_runtime_major()
    {
        // The tests run net8 while the lib maxes higher —
        // the instrumented TFM must match what the tests actually load.
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll)).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pick_reads_the_frameworks_array_form_too()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"9.0.0"}]}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0;net10.0"), dll)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_reads_a_platform_tests_tfm_as_its_framework()
    {
        // net8.0-windows tests reference a net8.0;net10.0 target's net8.0 build, as MSBuild picks it.
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net10.0"), testsDll: null, testsTf: "net8.0-windows"))
            .IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pick_compares_the_runtimes_minor_version_too()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"2.1.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("netcoreapp2.1;netcoreapp2.2"), dll)).IsEqualTo(
            "netcoreapp2.1");
    }

    [Test]
    public async Task Pick_falls_back_to_newest_when_the_runtime_major_has_no_matching_tfm()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"7.0.5"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_survives_a_malformed_runtimeconfig()
    {
        var dll = TestsDllWithRuntimeConfig("not json {");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll)).IsEqualTo("net9.0");
    }

    // ---- The first single-pass run: no test build yet --------------------------------

    [Test]
    [Arguments("net8.0;net9.0;net10.0", "net8.0", "net8.0")] // tests net8, lib maxes net10
    [Arguments("netstandard2.0;net8.0;net10.0", "net9.0", "net8.0")] // nearest the tests can consume, never newer
    [Arguments("net8.0;net9.0", "net7.0", "net9.0")] // nothing the tests can consume → newest
    [Arguments("net8.0;net9.0", "netstandard2.1", "net9.0")] // a non-modern tests TFM says nothing → newest
    [Arguments("netstandard2.0;netcoreapp3.1;net6.0", "netcoreapp3.1", "netcoreapp3.1")] // tests on netcoreapp3.1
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
            TfmPolicy.Resolve(Tfms(targets), requested: null, dll, testsTf: testsTf)).IsEqualTo(
            expected);
    }

    [Test]
    public async Task A_built_tests_dll_still_wins_over_the_tests_tfm()
    {
        var dll = TestsDllWithRuntimeConfig(
            """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"9.0.0"}}}""");
        await Assert.That(
            TfmPolicy.Pick(Tfms("net8.0;net9.0;net10.0"), dll, testsTf: "net8.0")).IsEqualTo("net9.0");
    }

    // ---- Tests that target only .NET Framework ---------------------------------

    [Test]
    [Arguments("net461;net48")]
    [Arguments("net472")]
    [Arguments("NET48")]
    public async Task Tests_on_only_dotnet_framework_are_refused_plainly(string tfms)
    {
        var message = TfmPolicy.FrameworkOnlyTests(Tfms(tfms), "Tests.csproj");
        await Assert.That(message).IsNotNull();
        await Assert.That(message!).StartsWith($"Tests.csproj targets only .NET Framework ({tfms})");
    }

    [Test]
    [Arguments("net461;netcoreapp3.1")] // a .NET Core TFM to build
    [Arguments("net48;net8.0")]
    [Arguments("netstandard2.0")] // not .NET Framework: left to the build
    [Arguments("net8.0-windows")]
    public async Task Tests_with_anything_but_dotnet_framework_go_on(string tfms)
    {
        await Assert.That(TfmPolicy.FrameworkOnlyTests(Tfms(tfms), "Tests.csproj")).IsNull();
    }

    // ---- Several suites: the TFM they share, and what can't run with the rest --

    [Test]
    [Arguments("net10.0;net11.0;net481|net10.0|net10.0|net10.0", "net10.0")] // not each one's newest
    [Arguments("net472;net10.0;net11.0|net10.0;net11.0|net10.0", "net10.0")]
    [Arguments("net8.0;net10.0|net10.0;net8.0", "net10.0")] // the newest of those they share, whatever the order
    [Arguments("NET10.0;net11.0|net10.0", "NET10.0")] // TFMs are case-insensitive
    [Arguments("netcoreapp3.1;net6.0|netcoreapp3.1", "netcoreapp3.1")]
    [Arguments("net8.0|net10.0", null)] // none shared
    [Arguments("net472|net472", null)] // .NET Framework is no TFM a run can share
    [Arguments("net8.0-windows|net8.0-windows", null)] // nor a platform one, which Pick passes over too
    public async Task Several_suites_take_the_newest_tfm_they_all_list(string suites, string? expected)
    {
        await Assert.That(TfmPolicy.SharedTestsTf([.. suites.Split('|').Select(Tfms)])).IsEqualTo(expected);
    }

    [Test]
    [Arguments("net10.0;net11.0|net10.0;net11.0", "net10.0", "net10.0")] // --tf over their newest
    [Arguments("net10.0;net11.0|NET10.0", "Net10.0", "net10.0")] // in the first one's spelling
    [Arguments("net10.0;net11.0|net11.0", "net10.0", "net11.0")] // not all list it: the newest they share
    [Arguments("net8.0-windows|net8.0-windows", "net8.0-windows", "net8.0-windows")] // a platform one, when asked
    [Arguments("net48;net8.0|net48;net8.0", "net48", "net8.0")] // never one mutato can't run
    public async Task Several_suites_take_the_requested_tfm_when_they_all_list_it(string suites, string requested,
        string expected)
    {
        await Assert.That(TfmPolicy.SharedTestsTf([.. suites.Split('|').Select(Tfms)], requested)).IsEqualTo(expected);
    }

    // ---- The test project's own TFM ---------------------------------------------

    [Test]
    [Arguments("net10.0;net11.0", null, null, "net11.0")] // no --tf: the newest
    [Arguments("net10.0;net11.0", "net10.0", null, "net10.0")] // --tf picks the tests' framework too
    [Arguments("NET10.0;net11.0", "net10.0", null, "NET10.0")] // in the project's own spelling
    [Arguments("net10.0;net11.0", "net10.0", "net11.0", "net11.0")] // the run's suites share another: that one
    [Arguments("net10.0;net11.0", "net9.0", null, "net11.0")] // not listed: as without --tf
    [Arguments("net10.0", "net8.0", null, "net10.0")]
    [Arguments("net48;net8.0", "net48", null, "net8.0")] // listed, but a .NET Framework build can't be run
    [Arguments("netstandard2.0;net8.0", "netstandard2.0", null, "net8.0")] // nor a .NET Standard one
    [Arguments("net8.0-windows;net10.0", "net8.0-windows", null, "net8.0-windows")] // a platform one can
    public async Task The_tests_build_for_the_requested_tfm_when_they_list_it(string tfms, string? requested,
        string? shared, string expected)
    {
        await Assert.That(TfmPolicy.TestsTf(Tfms(tfms), requested, shared, "Lib.Tests.csproj").Tf)
            .IsEqualTo(expected);
    }

    [Test]
    public async Task A_requested_tfm_the_tests_do_not_build_for_is_said()
    {
        var notListed = TfmPolicy.TestsTf(Tfms("net10.0;net11.0"), "net9.0", null, "Lib.Tests.csproj").Note;
        var notShared = TfmPolicy.TestsTf(Tfms("net10.0;net11.0"), "net10.0", "net11.0", "Lib.Tests.csproj").Note;

        var notRunnable = TfmPolicy.TestsTf(Tfms("net48;net8.0"), "net48", null, "Lib.Tests.csproj").Note;
        var notRunnableShared = TfmPolicy.TestsTf(Tfms("net48;net8.0"), "net48", "net8.0", "Lib.Tests.csproj").Note;

        await Assert.That(notRunnable).IsEqualTo("  ! Lib.Tests.csproj builds for net8.0, not net48: mutato runs the "
            + "tests on .NET, as their own app, and a net48 build isn't one it can start");
        await Assert.That(notRunnableShared).IsEqualTo(notRunnable);
        await Assert.That(notListed)
            .IsEqualTo("  ! Lib.Tests.csproj doesn't target net9.0 (net10.0;net11.0): building it for net11.0");
        await Assert.That(notShared).IsEqualTo("  ! Lib.Tests.csproj builds for net11.0, not net10.0: the run's test "
            + "projects don't all target net10.0, and net11.0 is the newest framework they share");
    }

    [Test]
    [Arguments("net10.0;net11.0", null, null)] // no --tf
    [Arguments("net10.0;net11.0", "net10.0", null)] // built for it
    [Arguments("net10.0;net11.0", "NET10.0", "net10.0")] // shared because they all list it
    [Arguments("net11.0", "net10.0", null)] // one TFM: no --tf could pick another
    public async Task A_tests_tfm_with_nothing_to_say_says_nothing(string tfms, string? requested, string? shared)
    {
        await Assert.That(TfmPolicy.TestsTf(Tfms(tfms), requested, shared, "Lib.Tests.csproj").Note).IsNull();
    }

    static readonly string Lib = Path.Combine("src", "Lib", "Lib.csproj");
    static readonly string Other = Path.Combine("src", "Other", "Other.csproj");

    static string Suite(string name) => Path.Combine("test", name, name + ".csproj");

    static TfmPolicy.FoundSuites Settle(
        (string Name, string? Tfms, string[] References)[] suites,
        Dictionary<string, string> targetTfms,
        Func<string, string, string?>? pinned = null,
        string? requested = null) =>
        TfmPolicy.SettleFound(
            [.. suites.Select(s => Suite(s.Name))],
            [.. suites.Select(s => s.Tfms is null ? null : Tfms(s.Tfms))],
            [.. suites.Select(s => (IReadOnlyList<string>)s.References)],
            t => targetTfms.TryGetValue(t, out var tfms) ? Tfms(tfms) : null,
            pinned ?? ((_, _) => null),
            requested);

    [Test]
    public async Task Found_suites_that_share_a_tfm_all_run_on_it()
    {
        // The unit suite also lists net11.0, which the integration suites don't.
        var settled = Settle(
            [
                ("Elastic.Transport.Tests", "net10.0;net11.0;net481", [Lib]),
                ("Elastic.Transport.IntegrationTests", "net10.0", [Lib]),
                ("Elastic.Elasticsearch.IntegrationTests", "net10.0", [Lib]),
            ],
            new() { [Lib] = "netstandard2.0;netstandard2.1;net462;net8.0;net10.0;net11.0" });

        await Assert.That(settled.Shared).IsEqualTo("net10.0");
        await Assert.That(settled.Left).IsEmpty();
    }

    [Test]
    public async Task Found_suites_that_all_list_the_requested_tfm_run_on_it()
    {
        var settled = Settle(
            [("Lib.Tests", "net10.0;net11.0", [Lib]), ("Lib.Integration.Tests", "net10.0;net11.0", [Lib])],
            new() { [Lib] = "net10.0;net11.0" },
            requested: "net10.0");

        await Assert.That(settled.Shared).IsEqualTo("net10.0");
        await Assert.That(settled.Left).IsEmpty();
    }

    [Test]
    public async Task Found_suites_are_never_checked_on_a_requested_tfm_they_cannot_run()
    {
        // Both list net48 beside net8.0; on net48 they would load Lib's net48 build, on net8.0 its net8.0 one.
        var settled = Settle(
            [("Lib.Tests", "net48;net8.0", [Lib]), ("Lib.Integration.Tests", "net48;net8.0", [Lib])],
            new() { [Lib] = "net48;net8.0" },
            requested: "net48");

        await Assert.That(settled.Shared).IsEqualTo("net8.0");
        await Assert.That(settled.Left).IsEmpty();
    }

    [Test]
    public async Task A_found_suite_on_the_requested_tfm_is_checked_for_the_build_it_loads_there()
    {
        // They share no TFM. Without --tf, A's newest (net11.0) loads Lib's net11.0 build and B's net10.0 the net8.0
        // one; on --tf net9.0, which A lists, A loads the net8.0 build too.
        Dictionary<string, string> targets = new() { [Lib] = "net8.0;net11.0" };
        (string, string?, string[])[] suites = [("A.Tests", "net9.0;net11.0", [Lib]), ("B.Tests", "net10.0", [Lib])];

        await Assert.That(Settle(suites, targets).Left.Keys).IsEquivalentTo([1]);
        await Assert.That(Settle(suites, targets, requested: "net9.0").Left).IsEmpty();
    }

    [Test]
    public async Task A_found_suite_on_only_dotnet_framework_is_left_out_before_the_build()
    {
        // One suite targets net472 alone; the rest share net8.0.
        var settled = Settle(
            [
                ("DryIoc.UnitTests", "net472;net8.0;net10.0;net11.0", [Lib]),
                ("DryIoc.Owin.UnitTests", "net472", [Lib, Other]),
                ("DryIoc.CommonServiceLocator.UnitTests", "net8.0", [Lib]),
            ],
            new() { [Lib] = "net472;netstandard2.1;net8.0;net10.0;net11.0", [Other] = "net472" });

        await Assert.That(settled.Left.Keys).IsEquivalentTo([1]);
        await Assert.That(settled.Left[1]).IsEqualTo("it targets only .NET Framework (net472)");
        await Assert.That(settled.Shared).IsEqualTo("net8.0");
    }

    [Test]
    public async Task A_found_suite_that_shares_no_tfm_and_would_load_another_build_is_left_out()
    {
        // Each suite's newest TFM would load another build of Lib, and no TFM serves both: the later one goes.
        var settled = Settle(
            [("Lib.Tests", "net10.0", [Lib]), ("Lib.Legacy.Tests", "net8.0", [Lib])],
            new() { [Lib] = "net8.0;net10.0" });

        await Assert.That(settled.Shared).IsNull(); // each on its own newest, as the loads were checked
        await Assert.That(settled.Left.Keys).IsEquivalentTo([1]);
        await Assert.That(settled.Left[1]).IsEqualTo(
            "it would load Lib built for net8.0, and Lib.Tests.csproj loads it built for net10.0: a run scores one "
            + "build of each target");
    }

    [Test]
    public async Task Found_suites_that_share_no_tfm_but_load_one_build_of_each_target_all_stay()
    {
        // One build of a netstandard-only target serves every runtime; suites of different targets never meet; a pin
        // decides which build the suite loads.
        Dictionary<string, string> targets = new() { [Lib] = "netstandard2.0", [Other] = "net8.0;net10.0" };
        var shared = Settle([("A.Tests", "net10.0", [Lib]), ("B.Tests", "net8.0", [Lib])], targets);
        var apart = Settle([("A.Tests", "net10.0", [Other]), ("B.Tests", "net8.0", [Lib])], targets);
        var pinned = Settle(
            [("A.Tests", "net10.0", [Other]), ("B.Tests", "net8.0", [Other])],
            targets,
            (suite, target) => suite == Suite("A.Tests") && target == Other ? "net8.0" : null);

        await Assert.That(shared.Left).IsEmpty();
        await Assert.That(apart.Left).IsEmpty();
        await Assert.That(pinned.Left).IsEmpty();
        await Assert.That(shared.Shared).IsNull();
    }

    [Test]
    public async Task Suites_kept_with_no_shared_tfm_stay_on_the_tfms_their_loads_were_checked_for()
    {
        // B pins Lib to net10.0, which A's newest also loads; C's net9.0 loads net8.0 and goes. A TFM A and B share
        // (net8.0) would move A's load of Lib and not B's, so none is returned.
        var settled = Settle(
            [("A.Tests", "net8.0;net10.0", [Lib]), ("B.Tests", "net8.0;net11.0", [Lib]), ("C.Tests", "net9.0", [Lib])],
            new() { [Lib] = "net8.0;net10.0" },
            (suite, target) => suite == Suite("B.Tests") && target == Lib ? "net10.0" : null);

        await Assert.That(settled.Left.Keys).IsEquivalentTo([2]);
        await Assert.That(settled.Shared).IsNull();
    }

    [Test]
    public async Task Found_suites_on_a_shared_tfm_whose_pins_load_two_builds_keep_the_first()
    {
        // Both run on net10.0, but A pins Lib to net8.0 and B's net10.0 loads Lib's net10.0 build.
        var settled = Settle(
            [("A.Tests", "net10.0", [Lib]), ("B.Tests", "net10.0", [Lib])],
            new() { [Lib] = "net8.0;net10.0" },
            (suite, target) => suite == Suite("A.Tests") && target == Lib ? "net8.0" : null);

        await Assert.That(settled.Shared).IsEqualTo("net10.0");
        await Assert.That(settled.Left.Keys).IsEquivalentTo([1]);
    }

    [Test]
    [Arguments("net8.0", true)] // both load Lib's net8.0 build
    [Arguments("net10.0", false)] // net8.0-windows loads net8.0, net10.0 loads net10.0
    public async Task A_platform_tfm_loads_targets_as_its_framework_does(string other, bool together)
    {
        var settled = Settle(
            [("Win.Tests", "net8.0-windows", [Lib]), ("Other.Tests", other, [Lib])],
            new() { [Lib] = "net8.0;net10.0" });

        await Assert.That(settled.Left.Count == 0).IsEqualTo(together);
    }

    [Test]
    public async Task A_pin_the_target_does_not_list_is_no_load()
    {
        // The suite pins SetTargetFramework="TargetFramework=$(TransportAssetTfm)"
        // under a Condition. Read without MSBuild it names no TFM of the target, so the shared net10.0 decides, as Resolve
        // ignores it too.
        var settled = Settle(
            [
                ("Elastic.Transport.Tests", "net10.0;net11.0;net481", [Lib]),
                ("Elastic.Transport.IntegrationTests", "net10.0", [Lib])
            ],
            new() { [Lib] = "netstandard2.0;net8.0;net10.0;net11.0" },
            (suite, _) => suite == Suite("Elastic.Transport.Tests") ? "$(TransportAssetTfm)" : null);

        await Assert.That(settled.Shared).IsEqualTo("net10.0");
        await Assert.That(settled.Left).IsEmpty();
    }

    [Test]
    public async Task A_target_a_suite_reaches_only_through_another_project_decides_nothing()
    {
        // A.Tests (net10.0) reaches Lib through a net8.0-only adapter, so it loads the net8.0 build B.Tests loads too:
        // its own TFM can't say which build it loads, so only the targets each references itself are compared.
        var settled = Settle(
            [("A.Tests", "net10.0", []), ("B.Tests", "net8.0", [Lib])],
            new() { [Lib] = "net8.0;net10.0" });

        await Assert.That(settled.Left).IsEmpty();
    }

    [Test]
    public async Task A_found_suite_whose_tfms_cannot_be_read_is_left_to_its_build()
    {
        // An evaluation that fails decides nothing here: the build fails soft and leaves the suite out.
        var settled = Settle(
            [
                ("Lib.Tests", "net8.0;net10.0", [Lib]),
                ("Lib.Broken.Tests", null, [Lib]),
                ("Lib.Int.Tests", "net8.0", [Lib])
            ],
            new() { [Lib] = "net8.0;net10.0" });

        await Assert.That(settled.Left).IsEmpty();
        await Assert.That(settled.Shared).IsEqualTo("net8.0");
    }

    // ---- netstandard1.x targets: no AppDomain for the injected runtime ---------

    [Test]
    [Arguments("netstandard1.3")]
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
        await Assert.That(TfmPolicy.Resolve(Tfms(targets), requested, testsDll: null)).IsEqualTo(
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
