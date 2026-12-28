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

    [Test]
    public async Task Build_properties_override_defaults_omit_nulls_escape_semicolons_and_merge_cli_over_config()
    {
        var config = new Dictionary<string, string?>
        {
            ["EnableSourceLink"] = null, // let the project's own MSBuild settings decide
            ["EmbedUntrackedSources"] = "true",
            ["DefineConstants"] = "TRACE;MY_MODE",
            ["NoWarn"] = "CS1591,CS0618",
            ["CustomFlag"] = "from-config",
        };
        var merged = BuildTooling.ResolveBuildProperties(
            ["customflag=from-cli", "Extra=a=b"],
            config);

        var buildArgs = BuildTooling.BuildPropertyArgs(merged);
        await Assert.That(buildArgs).DoesNotContain("/p:EnableSourceLink=false");
        await Assert.That(buildArgs).DoesNotContain("/p:EnableSourceLink=true");
        await Assert.That(buildArgs).Contains("/p:EmbedUntrackedSources=true");
        await Assert.That(buildArgs).DoesNotContain("/p:EmbedUntrackedSources=false");
        await Assert.That(buildArgs).Contains("/p:RunAnalyzers=false");
        await Assert.That(buildArgs).Contains("/p:DefineConstants=TRACE%3BMY_MODE");
        await Assert.That(buildArgs).Contains("/p:NoWarn=CS1591%2CCS0618");
        await Assert.That(buildArgs).Contains("/p:CustomFlag=from-cli");
        await Assert.That(buildArgs).Contains("/p:Extra=a=b");

        var evalArgs = BuildTooling.EvalPropertyArgs(merged);
        await Assert.That(evalArgs).Contains("-p:EmbedUntrackedSources=true");
        await Assert.That(evalArgs).Contains("-p:DefineConstants=TRACE%3BMY_MODE");
        await Assert.That(evalArgs).Contains("-p:NoWarn=CS1591%2CCS0618");
        await Assert.That(evalArgs).Contains("-p:CustomFlag=from-cli");
        await Assert.That(evalArgs).Contains("-p:Extra=a=b");
        await Assert.That(evalArgs.Any(a => a.StartsWith("-p:EnableSourceLink=", StringComparison.OrdinalIgnoreCase)))
            .IsFalse();
    }

    [Test]
    public async Task The_restore_gets_every_build_property_but_the_warning_defaults_nuget_hashes()
    {
        string[] withheld = ["/p:TreatWarningsAsErrors=false", "/p:WarningsAsErrors="];
        await Assert.That(BuildTooling.RestorePropertyArgs(null))
            .IsEquivalentTo(BuildTooling.BuildPropertyArgs(null).Except(withheld));

        // One the user gave mutato is theirs, and their own restore was given it too.
        var theirs = BuildTooling.ResolveBuildProperties(["TreatWarningsAsErrors=false", "CustomFlag=on"], null);
        await Assert.That(BuildTooling.RestorePropertyArgs(theirs))
            .IsEquivalentTo(BuildTooling.BuildPropertyArgs(theirs).Except(["/p:WarningsAsErrors="]));
    }

    [Test]
    public async Task Build_properties_reject_malformed_invalid_and_managed_names()
    {
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["NoEquals"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["123Bad=1"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["Configuration=Release"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["TargetFramework=net10.0"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["BaseOutputPath=/tmp/out"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["OutDir=/tmp/out"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["OutputPath=/tmp/out"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["IntermediateOutputPath=/tmp/obj"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(["_MutatoCustom=1"], null))
            .Throws<ExitException>();
        await Assert.That(() => BuildTooling.ResolveBuildProperties(
                null, new Dictionary<string, string?> { ["CscToolPath"] = "/tmp" }))
            .Throws<ExitException>();
    }

    [Test]
    public async Task The_cache_key_and_history_setup_move_with_custom_msbuild_properties()
    {
        var plain = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug", Request());
        var withSourceLink = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug",
            Request(), msbuildProperties: new Dictionary<string, string?> { ["EnableSourceLink"] = "true" });
        var withLowerCaseKey = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug",
            Request(), msbuildProperties: new Dictionary<string, string?> { ["enablesourcelink"] = "true" });
        var withUnset = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug",
            Request(), msbuildProperties: new Dictionary<string, string?> { ["EnableSourceLink"] = null });
        var withLiteralNull = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug",
            Request(), msbuildProperties: new Dictionary<string, string?> { ["EnableSourceLink"] = "null" });
        var withLiteralUnset = BuildTooling.Stamp("engine", "/sdk/csc.dll", "/repo/Lib/Lib.csproj", "net10.0", "Debug",
            Request(), msbuildProperties: new Dictionary<string, string?> { ["EnableSourceLink"] = "<unset>" });

        await Assert.That(plain).DoesNotContain("msbuild:");
        await Assert.That(withSourceLink).Contains("msbuild: enablesourcelink=\"true\"");
        await Assert.That(withLowerCaseKey).IsEqualTo(withSourceLink);
        await Assert.That(withUnset).Contains("msbuild: enablesourcelink=null");
        await Assert.That(withSourceLink).IsNotEqualTo(plain);
        await Assert.That(withUnset).IsNotEqualTo(plain);
        await Assert.That(withUnset).IsNotEqualTo(withSourceLink);
        await Assert.That(withUnset).IsNotEqualTo(withLiteralNull);
        await Assert.That(withUnset).IsNotEqualTo(withLiteralUnset);

        var plainSetup = RunHistory.SetupOf("Tests.csproj", "net10.0", "Debug");
        var customSetup = RunHistory.SetupOf("Tests.csproj", "net10.0", "Debug", msbuildProperties: "abcd1234");
        await Assert.That(plainSetup).DoesNotContain(";msbuild=");
        await Assert.That(customSetup).EndsWith(";msbuild=abcd1234");
    }

    [Test]
    public async Task Cli_parses_msbuild_property_flags_including_short_colon_form()
    {
        var parse = CliApp.BuildRoot().Parse(["-p:EnableSourceLink=true", "--msbuild-property", "MyFlag=1"]);
        await Assert.That(parse.Errors).IsEmpty();
    }
}
