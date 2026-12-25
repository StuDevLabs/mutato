using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// --configuration. Debug stays the default; the
/// rest pins what makes a second configuration safe to add: CLI over config file, a catalog
/// valid only for the configuration that built it (a Release run must never reuse a Debug
/// catalog), and the two configurations' caches coexisting rather than clobbering each other
/// on every switch.
/// </summary>
public class ConfigurationTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-configuration-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    [Test]
    public async Task Default_is_Debug()
    {
        await Assert.That(BuildTooling.ResolveConfiguration(null, null)).IsEqualTo("Debug");
    }

    [Test]
    public async Task Cli_wins_over_the_config_file_and_blank_counts_as_unset()
    {
        await Assert.That(BuildTooling.ResolveConfiguration("Release", "Debug")).IsEqualTo("Release");
        await Assert.That(BuildTooling.ResolveConfiguration(null, "Release")).IsEqualTo("Release");
        // `-c ""` must not hand MSBuild an empty configuration, nor shadow the file's value.
        await Assert.That(BuildTooling.ResolveConfiguration("  ", "Release")).IsEqualTo("Release");
        await Assert.That(BuildTooling.ResolveConfiguration("", null)).IsEqualTo("Debug");
    }

    static InstrumentationRequest Request() => new() { CatalogPath = "", OnlyAssembly = "Lib.dll" };

    static string StampFor(string configuration) =>
        BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", configuration, Request());

    [Test]
    public async Task The_cache_key_moves_with_the_configuration()
    {
        await Assert.That(StampFor("Release")).IsNotEqualTo(StampFor("Debug"));
        await Assert.That(StampFor("Debug")).IsEqualTo(StampFor("Debug"));
        await Assert.That(StampFor("Release")).Contains("configuration: Release");
    }

    static string StampWith(params (string Name, string Value)[] env) =>
        BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug", Request(),
            name => env.FirstOrDefault(e => e.Name == name).Value);

    [Test]
    public async Task The_cache_key_moves_with_a_wrapper_knob_the_build_inherits()
    {
        // fsc-mutato reads MUTATO_FSHARP_TYPES from the environment, not from the request: a second run that switches
        // the typed tier must rebuild, not reuse the first run's instrumented assembly and catalog.
        var plain = StampWith();
        var typed = StampWith((EnvKnobs.FSharpTypes.Name, "1"));

        await Assert.That(typed).IsNotEqualTo(plain);
        await Assert.That(typed).Contains("env: MUTATO_FSHARP_TYPES=1");
        await Assert.That(StampWith((EnvKnobs.NoGuards.Name, "1"))).IsNotEqualTo(plain);
        // A knob that only bounds how long recovery may take is no build input.
        await Assert.That(StampWith((EnvKnobs.FSharpProbeBoundMs.Name, "100"))).IsEqualTo(plain);
        // With none set the stamp keeps its old text, so an upgrade doesn't re-instrument every target.
        await Assert.That(plain).DoesNotContain("env:");
        await Assert.That(plain).EndsWith(Request().CacheKey() + "\n");
    }

    [Test]
    public async Task Debug_keeps_the_historical_cache_file_names()
    {
        var cache = new InstrumentCache(dir, StampFor("Debug"), "Debug");

        await Assert.That(cache.CatalogPath).IsEqualTo(Path.Combine(dir, "mutants.json"));
    }

    [Test]
    public async Task Debug_and_Release_catalogs_coexist_and_never_cross()
    {
        // Debug instruments and commits.
        var debug = new InstrumentCache(dir, StampFor("Debug"), "Debug");
        File.WriteAllText(debug.CatalogPath, "[{\"Id\":1}]");
        debug.Commit();

        // Release must not see it: a different catalog, nothing to reuse.
        var release = new InstrumentCache(dir, StampFor("Release"), "Release");
        await Assert.That(release.CatalogPath).IsNotEqualTo(debug.CatalogPath);
        await Assert.That(release.CanReuse).IsFalse();

        // Release's own miss invalidates and commits ITS pair — the Debug pair is untouched,
        // so switching back is a cache hit rather than a re-instrumentation.
        release.Invalidate();
        File.WriteAllText(release.CatalogPath, "[{\"Id\":2}]");
        release.Commit();

        await Assert.That(new InstrumentCache(dir, StampFor("Debug"), "Debug").CanReuse).IsTrue();
        await Assert.That(new InstrumentCache(dir, StampFor("Release"), "Release").CanReuse).IsTrue();
    }

    [Test]
    public async Task A_red_baseline_suggests_Release_only_under_the_default()
    {
        await Assert.That(SuiteBuild.ConfigurationHint("Debug", optimized: false)).Contains(
            "--configuration Release");
        await Assert.That(SuiteBuild.ConfigurationHint("Debug", optimized: false)).DoesNotContain("--no-optimize");
        await Assert.That(SuiteBuild.ConfigurationHint("Release", optimized: false)).IsNull();
        await Assert.That(SuiteBuild.ConfigurationHint("Release", optimized: true)).IsNull();
    }

    [Test]
    public async Task A_red_baseline_of_optimized_Debug_code_also_suggests_no_optimize()
    {
        // Optimize is on by default: a test only green unoptimized (a debugger-length lifetime, an exact stack depth)
        // goes red under mutato alone, and --no-optimize is the way back. Release stays the other candidate.
        var hint = SuiteBuild.ConfigurationHint("Debug", optimized: true);
        await Assert.That(hint).Contains("--no-optimize");
        await Assert.That(hint).Contains("--configuration Release");
    }

    [Test]
    public async Task Non_authoritative_builds_disable_source_link_and_untracked_source_embedding()
    {
        await Assert.That(BuildTooling.NonAuthoritative).Contains("/p:EnableSourceLink=false");
        await Assert.That(BuildTooling.NonAuthoritative).Contains("/p:EmbedUntrackedSources=false");
    }
}
