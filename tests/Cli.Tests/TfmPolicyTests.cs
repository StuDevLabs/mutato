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

    // ---- Resolve with an explicit --tf ----------------------------------------------

    [Test]
    [Arguments("net8.0;net9.0", "net9.0", "net9.0")]                       // target produces it → honoured
    [Arguments("netstandard2.0;net8.0;net9.0", "net10.0", "net9.0")]       // request above target max → nearest (Nerdbank.MessagePack)
    [Arguments("netstandard2.0;net8.0;net10.0", "net9.0", "net8.0")]       // never a newer major than requested
    [Arguments("net11.0", "net10.0", "net11.0")]                           // nothing <= requested → newest modern (single entry short-circuits nothing: Resolve, not Pick)
    [Arguments("netstandard2.0;net472", "net10.0", "netstandard2.0")]      // no modern TFM at all → first entry
    public async Task Explicit_tf_clamps_to_what_the_target_really_builds(string targets, string requested, string expected)
    {
        await Assert.That(TfmPolicy.Resolve(Tfms(targets), requested, testsDll: null, hostMajor: Host)).IsEqualTo(expected);
    }

    // ---- Resolve without --tf: the pinned TFM (#78) ---------------------------------

    [Test]
    public async Task Pinned_tfm_wins_over_the_targets_max()
    {
        // A multi-target lib whose test ProjectReference pins the LOWER TFM must be
        // instrumented as that TFM, or the derived obj path is a phantom (#78).
        var tf = TfmPolicy.Resolve(Tfms("netstandard2.0;net8.0;net9.0"), requested: null, testsDll: null, pinned: "net8.0", hostMajor: Host);
        await Assert.That(tf).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pinned_tfm_the_target_does_not_produce_is_ignored()
    {
        var tf = TfmPolicy.Resolve(Tfms("net8.0;net9.0"), requested: null, testsDll: null, pinned: "net7.0", hostMajor: Host);
        await Assert.That(tf).IsEqualTo("net9.0");
    }

    // ---- Pick -----------------------------------------------------------------------

    [Test]
    [Arguments("netstandard2.0", "netstandard2.0")]                        // single TFM: returned as-is, even non-modern
    [Arguments("netstandard2.0;net8.0;net9.0", "net9.0")]                  // newest modern wins
    [Arguments("net8.0;net9.0;net10.0;net11.0", "net10.0")]                // host-runtime cap: net11 unloadable on a net10 host (Splat)
    [Arguments("net11.0;net12.0", "net12.0")]                              // nothing loadable → the cap yields, newest modern
    [Arguments("netstandard2.0;net472", "netstandard2.0")]                 // no modern TFM → first entry
    public async Task Pick_prefers_the_newest_tfm_the_host_can_load(string tfms, string expected)
    {
        await Assert.That(TfmPolicy.Pick(Tfms(tfms), testsDll: null, hostMajor: Host)).IsEqualTo(expected);
    }

    [Test]
    public async Task Pick_matches_the_test_assemblys_runtime_major()
    {
        // lunr-core / Shouldly shape: the tests run net8 while the lib maxes higher —
        // the instrumented TFM must match what the tests actually load.
        var dll = TestsDllWithRuntimeConfig("""{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net8.0");
    }

    [Test]
    public async Task Pick_reads_the_frameworks_array_form_too()
    {
        var dll = TestsDllWithRuntimeConfig("""{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"9.0.0"}]}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0;net10.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_falls_back_to_newest_when_the_runtime_major_has_no_matching_tfm()
    {
        var dll = TestsDllWithRuntimeConfig("""{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"7.0.5"}}}""");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    [Test]
    public async Task Pick_survives_a_malformed_runtimeconfig()
    {
        var dll = TestsDllWithRuntimeConfig("not json {");
        await Assert.That(TfmPolicy.Pick(Tfms("net8.0;net9.0"), dll, hostMajor: Host)).IsEqualTo("net9.0");
    }

    /// <summary>A fake tests dll path whose sibling runtimeconfig.json has the given
    /// content — Pick never opens the dll itself, only the runtimeconfig.</summary>
    static string TestsDllWithRuntimeConfig(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "tfm-policy", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "Tests.dll");
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), json);
        return dll;
    }
}
