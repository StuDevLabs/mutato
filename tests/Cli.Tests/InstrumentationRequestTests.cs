using Mutato;

namespace Cli.Tests;

/// <summary>
/// The CLI↔wrapper instrumentation contract (arch #2). Three properties carry the whole
/// design: the env payload round-trips losslessly (so both wrappers see exactly what the
/// CLI meant), the cache key moves when — and only when — a mutant-set-shaping field
/// moves (the test that would have caught a knob added to the env but not the stamp), and
/// a field the target front-end cannot act on is declared, not silently dropped.
/// </summary>
public class InstrumentationRequestTests
{
    // Writing the payload materializes the since list beside the catalog, so every test
    // owns a real catalog dir (one per test instance) and takes it away again.
    readonly string catalogDir = Directory.CreateTempSubdirectory("mutato-request-test").FullName;

    [After(Test)]
    public void DeleteCatalogDir() => Directory.Delete(catalogDir, recursive: true);

    InstrumentationRequest Full() => new()
    {
        CatalogPath = Path.Combine(catalogDir, "mutants.json"),
        OnlyAssembly = "Lib.dll",
        OnlyTargetFramework = ".NETCoreApp,Version=v10.0",
        TypeFilter = "Lib.Ns.Type",
        FileGlobs = "Window*.cs,**/Retry/*.cs",
        ExcludeFileGlobs = "**/*DbGen.fs",
        SinceFiles = ["/repo/src/B.cs", "/repo/src/A.cs"],
        NumericLiterals = true,
        DataDetail = true,
        Gated = new HashSet<GatedOperator>
        {
            GatedOperator.CollectionLiterals,
            GatedOperator.BlankPredicates,
            GatedOperator.GuardRemoval,
            GatedOperator.AssignmentRemoval,
            GatedOperator.CallRemoval,
            GatedOperator.LinqUnwrap,
            GatedOperator.PatternConstants,
            GatedOperator.MathMethods,
            GatedOperator.DateTimeUnits,
            GatedOperator.NumericUnary,
            GatedOperator.ForIncrements,
            GatedOperator.PatternBounds,
            GatedOperator.BareIfConditions,
            GatedOperator.NullHandling
        },
        IncludeGenerated = true,
        IgnoreMethods = ["*Exception.ctor", "Lib.*.Throw*"],
        ExcludeOperators = ["BlockRemoval", "Return"],
        // Default-on: the full payload is the one that carries the opt-outs.
        AwaitGuard = false,
        Optimize = false,
    };

    static InstrumentationRequest RoundTrip(InstrumentationRequest req)
    {
        var env = req.ToEnvironment();
        return InstrumentationRequest.FromEnvironment(k => env.GetValueOrDefault(k));
    }

    [Test]
    public async Task Every_field_round_trips_through_the_environment()
    {
        var req = Full();
        var back = RoundTrip(req);

        await Assert.That(back.CatalogPath).IsEqualTo(req.CatalogPath);
        await Assert.That(back.OnlyAssembly).IsEqualTo(req.OnlyAssembly);
        await Assert.That(back.OnlyTargetFramework).IsEqualTo(req.OnlyTargetFramework);
        await Assert.That(back.TypeFilter).IsEqualTo(req.TypeFilter);
        await Assert.That(back.FileGlobs).IsEqualTo(req.FileGlobs);
        await Assert.That(back.ExcludeFileGlobs).IsEqualTo(req.ExcludeFileGlobs);
        // The set travels as an exact-path list file the writer materializes; the reader
        // loads it back, so consumers never see the temp path.
        await Assert.That(back.SinceFiles!.SequenceEqual(req.SinceFiles!)).IsTrue();
        await Assert.That(back.NumericLiterals).IsEqualTo(req.NumericLiterals);
        await Assert.That(back.DataDetail).IsEqualTo(req.DataDetail);
        await Assert.That(back.Gated.SetEquals(req.Gated)).IsTrue();
        await Assert.That(back.IncludeGenerated).IsEqualTo(req.IncludeGenerated);
        await Assert.That(back.IgnoreMethods.SequenceEqual(req.IgnoreMethods)).IsTrue();
        await Assert.That(back.ExcludeOperators.SequenceEqual(req.ExcludeOperators)).IsTrue();
        await Assert.That(back.AwaitGuard).IsEqualTo(req.AwaitGuard);
        await Assert.That(back.Optimize).IsEqualTo(req.Optimize);
    }

    [Test]
    public async Task An_empty_request_writes_no_keys_and_round_trips()
    {
        var req = new InstrumentationRequest { CatalogPath = "", OnlyAssembly = "" };
        var env = req.ToEnvironment();
        var back = RoundTrip(req);

        await Assert.That(env).IsEmpty();
        await Assert.That(back.CatalogPath).IsEqualTo("");
        await Assert.That(back.OnlyAssembly).IsEqualTo("");
        await Assert.That(back.TypeFilter).IsNull();
        await Assert.That(back.FileGlobs).IsNull();
        await Assert.That(back.ExcludeFileGlobs).IsNull();
        await Assert.That(back.SinceFiles).IsNull();
        await Assert.That(back.NumericLiterals).IsFalse();
        await Assert.That(back.DataDetail).IsFalse();
        await Assert.That(back.Gated).IsEmpty();
        await Assert.That(back.IncludeGenerated).IsFalse();
        await Assert.That(back.IgnoreMethods).IsEmpty();
        await Assert.That(back.ExcludeOperators).IsEmpty();
        // The await guard and optimization are on by default, so an empty request (a bare wrapper run) has both.
        await Assert.That(back.AwaitGuard).IsTrue();
        await Assert.That(back.Optimize).IsTrue();
    }

    [Test]
    public async Task The_payload_is_exactly_the_fifteen_documented_keys()
    {
        var keys = Full().ToEnvironment().Keys.ToHashSet();

        await Assert.That(keys.SetEquals(
        [
            EnvKnobs.Catalog.Name,
            EnvKnobs.Only.Name,
            EnvKnobs.OnlyTf.Name,
            EnvKnobs.Filter.Name,
            EnvKnobs.Files.Name,
            EnvKnobs.ExcludeFiles.Name,
            EnvKnobs.SinceFiles.Name,
            EnvKnobs.Numeric.Name,
            EnvKnobs.DataDetail.Name,
            EnvKnobs.Gated.Name,
            EnvKnobs.IncludeGenerated.Name,
            EnvKnobs.IgnoreMethods.Name,
            EnvKnobs.ExcludeOperators.Name,
            EnvKnobs.NoAwaitGuard.Name,
            EnvKnobs.NoOptimize.Name,
        ])).IsTrue().Because($"got: {string.Join(", ", keys)}");
    }

    /// <summary>A build clears <see cref="InstrumentationRequest.Keys"/> before applying a request, so every key a
    /// payload can carry, the target list's included, has to be among them.</summary>
    [Test]
    public async Task The_keys_a_build_clears_are_every_key_the_payload_carries()
    {
        var listed = Full() with
        {
            Targets = [new("/repo/A/A.csproj", "A.dll", "", Path.Combine(catalogDir, "mutants.json"))],
        };
        var carried = Full().ToEnvironment().Keys.Concat(listed.ToEnvironment().Keys).ToHashSet();

        await Assert.That(carried.SetEquals(InstrumentationRequest.Keys.Select(k => k.Name))).IsTrue()
            .Because($"carried: {string.Join(", ", carried)}");
    }

    /// <summary>The since list is this run's own artifact beside the catalog, overwritten in
    /// place — not one more file left in the temp dir every run.</summary>
    [Test]
    public async Task The_since_list_rides_beside_the_catalog()
    {
        var req = Full();
        var first = req.ToEnvironment()[EnvKnobs.SinceFiles.Name];
        var again = req.ToEnvironment()[EnvKnobs.SinceFiles.Name];

        await Assert.That(again).IsEqualTo(first);
        await Assert.That(Path.GetDirectoryName(first)).IsEqualTo(catalogDir);
        await Assert.That(File.ReadAllLines(first).SequenceEqual(req.SinceFiles!)).IsTrue();
    }

    /// <summary>A run that names its targets in a list (ADR 0002): one key instead of the single-target three, each
    /// compile resolved to its own entry, a compile the list doesn't name passing through.</summary>
    [Test]
    public async Task A_target_list_travels_as_one_key_and_each_compile_finds_its_entry()
    {
        var b = Path.Combine(catalogDir, "b", "mutants.json");
        var req = Full() with
        {
            CatalogPath = "",
            OnlyAssembly = "",
            OnlyTargetFramework = "",
            Targets =
            [
                new("/repo/A/A.csproj", "A.dll", ".NETCoreApp,Version=v10.0", Path.Combine(catalogDir, "mutants.json")),
                new("/repo/B/B.csproj", "B.dll", "", b),
            ],
        };
        var env = req.ToEnvironment();
        var back = RoundTrip(req);

        await Assert.That(env.ContainsKey(EnvKnobs.Only.Name)).IsFalse();
        await Assert.That(env.ContainsKey(EnvKnobs.Catalog.Name)).IsFalse();
        // Both sidecars beside the first target's catalog, where a single target's since list always went.
        await Assert.That(env[EnvKnobs.Targets.Name])
            .IsEqualTo(Path.Combine(catalogDir, "mutants.json.targets"));
        await Assert.That(env[EnvKnobs.SinceFiles.Name])
            .IsEqualTo(Path.Combine(catalogDir, "mutants.json.since"));
        await Assert.That(back.Targets!.SequenceEqual(req.Targets!)).IsTrue();

        var scoped = back.ForCompile("b.dll")!;
        await Assert.That(scoped.Targets).IsNull();
        await Assert.That((scoped.OnlyAssembly, scoped.OnlyTargetFramework, scoped.CatalogPath))
            .IsEqualTo(("B.dll", "", b));
        await Assert.That(scoped.TypeFilter).IsEqualTo(req.TypeFilter);
        await Assert.That(back.ForCompile("Other.dll")).IsNull();
        await Assert.That(back.ForCompile(null)).IsNull();
    }

    [Test]
    public async Task A_target_list_that_cannot_be_read_names_no_target()
    {
        var bad = Path.Combine(catalogDir, "broken.targets");
        File.WriteAllText(bad, "{ not json");
        var env = new Dictionary<string, string> { [EnvKnobs.Targets.Name] = bad };

        await Assert.That(InstrumentationRequest.FromEnvironment(k => env.GetValueOrDefault(k)).ForCompile("A.dll"))
            .IsNull();
    }

    /// <summary>A target stamps its instrument cache with its own entry, the same whether it is a run's only target
    /// or one of several, so a catalog cached by a single-target run is reused by a run that adds a target.</summary>
    [Test]
    public async Task A_targets_stamp_is_what_a_single_target_request_stamps()
    {
        var single = Full();
        var listed = (Full() with { CatalogPath = "", OnlyAssembly = "", OnlyTargetFramework = "", Targets = [] })
            .ForTarget(new("/repo/Lib/Lib.csproj", single.OnlyAssembly, single.OnlyTargetFramework, single.CatalogPath));

        await Assert.That(listed.CacheKey()).IsEqualTo(single.CacheKey());
        await Assert.That(listed.Targets).IsNull();
    }

    /// <summary>One case per mutant-set-shaping field — the drift test the hand-written
    /// stamp substring never had: a knob added to the env but not the stamp would silently
    /// reuse a stale catalog.</summary>
    [Test]
    public async Task Cache_key_moves_when_any_mutant_shaping_field_moves()
    {
        var baseline = Full();
        (string Field, InstrumentationRequest Variant)[] variants =
        [
            ("OnlyAssembly", baseline with { OnlyAssembly = "Other.dll" }),
            // Another framework's compile numbers its mutants differently.
            ("OnlyTargetFramework", baseline with { OnlyTargetFramework = ".NETStandard,Version=v2.0" }),
            ("TypeFilter", baseline with { TypeFilter = "Other.Ns" }),
            ("FileGlobs", baseline with { FileGlobs = "*.cs" }),
            ("ExcludeFileGlobs", baseline with { ExcludeFileGlobs = "*.cs" }),
            ("SinceFiles", baseline with { SinceFiles = ["/repo/src/A.cs"] }),
            ("NumericLiterals", baseline with { NumericLiterals = false }),
            ("DataDetail", baseline with { DataDetail = false }),
            ("Gated", baseline with { Gated = new HashSet<GatedOperator> { GatedOperator.CollectionLiterals } }),
            ("IncludeGenerated", baseline with { IncludeGenerated = false }),
            ("IgnoreMethods", baseline with { IgnoreMethods = ["*Exception.ctor"] }),
            ("ExcludeOperators", baseline with { ExcludeOperators = ["Return"] }),
            // Adds no mutant, but changes the woven code: a cached build woven without the
            // guard must not be reused for a run that wants it.
            ("AwaitGuard", baseline with { AwaitGuard = true }),
            // Adds no mutant either, but compiles the woven assembly another way.
            ("Optimize", baseline with { Optimize = true }),
        ];

        foreach (var (field, variant) in variants)
        {
            await Assert.That(variant.CacheKey()).IsNotEqualTo(baseline.CacheKey())
                .Because($"changing {field} must bust the instrument cache");
        }
    }

    [Test]
    public async Task Cache_key_ignores_where_the_catalog_lands()
    {
        // The catalog path is where OUTPUT goes (derived from the cache location itself),
        // not an input that shapes the mutant set.
        var baseline = Full();

        await Assert.That((baseline with { CatalogPath = "/elsewhere/cat.json" }).CacheKey())
            .IsEqualTo(baseline.CacheKey());
    }

    [Test]
    public async Task Cache_key_digests_the_since_SET_not_its_order_or_transport()
    {
        // Same worktree diffed against a different ref changes the set with no source
        // mtime moving; but re-running with the same set must hit the cache — the key
        // digests the SET, not the list file the set travels in.
        var baseline = Full();
        var reordered = baseline with { SinceFiles = baseline.SinceFiles!.Reverse().ToList() };

        await Assert.That(reordered.CacheKey()).IsEqualTo(baseline.CacheKey());
    }

    [Test]
    public async Task Flags_the_front_end_cannot_act_on_are_declared_not_dropped()
    {
        // --force-conditionals is honoured by BOTH front-ends, so it is set here and
        // must appear in neither list below.
        var req = Full() with
        {
            Gated = new HashSet<GatedOperator>(Full().Gated) { GatedOperator.ForceConditionals },
        };

        // fsc-mutato reads ONLY/CATALOG/FILTER/FILES/EXCLUDE_FILES/GATED/INCLUDE_GENERATED; the C#-only knobs must surface,
        // and config-only ignore-methods and exclude-operators by their keys, as they have no flag.
        // --since is deliberately absent: the CLI re-filters line-level after
        // instrumentation, so on F# it is wasted work, not a wrong answer.
        // --guard-removal, --assignment-removal, --call-removal, --linq-unwrap, --math-methods,
        // --date-time-units, --numeric-unary and --for-increments ride along because they are csc rows:
        // on an F# target they buy nothing, exactly as an fsc row buys nothing on a C# one. --pattern-constants is on neither list: both front-ends honour it.
        // --no-await-guard and --no-optimize (both set in Full) are on neither: fsc-mutato weaves no
        // await guard and doesn't optimize, so off is what it already does; optimize, on by default, is
        // not reported either, or every F# run would warn about a switch nobody set.
        await Assert.That(req.UnhonouredBy(InstrumentationFrontEnd.Fsc).SequenceEqual(
            [
                "--numeric-literals",
                "--data-detail",
                "ignore-methods",
                "exclude-operators",
                "--guard-removal",
                "--assignment-removal",
                "--call-removal",
                "--linq-unwrap",
                "--math-methods",
                "--date-time-units",
                "--numeric-unary",
                "--for-increments",
                "--pattern-bounds",
                "--bare-if-conditions",
                "--null-handling"
            ])).IsTrue()
            .Because(string.Join(" ", req.UnhonouredBy(InstrumentationFrontEnd.Fsc)));

        // csc-mutato honours everything except the F#-only gated rows. The SAME request
        // reports a different set per front-end, and --guard-removal swaps sides between
        // the two lists — the property that broke when this was one blanket "csc honours no
        // gated row" and the reason GatedOperators.HonouredBy answers it per operator.
        await Assert.That(req.UnhonouredBy(InstrumentationFrontEnd.Csc).SequenceEqual(
            ["--collection-literals", "--blank-predicates"])).IsTrue();

        var plain = new InstrumentationRequest { CatalogPath = "c", OnlyAssembly = "o", SinceFiles = ["/a.cs"] };
        await Assert.That(plain.UnhonouredBy(InstrumentationFrontEnd.Fsc)).IsEmpty();
        await Assert.That(plain.UnhonouredBy(InstrumentationFrontEnd.Csc)).IsEmpty();
    }

    [Test]
    public async Task Front_end_selection_follows_the_project_extension()
    {
        await Assert.That(InstrumentationRequest.FrontEndFor("/x/Lib.fsproj")).IsEqualTo(InstrumentationFrontEnd.Fsc);
        await Assert.That(InstrumentationRequest.FrontEndFor("/x/Lib.FSPROJ")).IsEqualTo(InstrumentationFrontEnd.Fsc);
        await Assert.That(InstrumentationRequest.FrontEndFor("/x/Lib.csproj")).IsEqualTo(InstrumentationFrontEnd.Csc);
    }

    [Test]
    public async Task Gated_csv_is_canonical_order_and_parse_is_its_inverse()
    {
        // Whatever order the flags arrive in, the wire form is declaration order — the
        // order the CLI has always emitted, so existing cache stamps stay byte-stable.
        // Each csc row is appended LAST in the enum, so adding one can't shift any existing name's
        // position in the CSV and every cache stamp written before it still matches.
        var parsed = GatedOperators.Parse(
            "null-handling,bare-if-conditions,pattern-bounds,for-increments,numeric-unary,date-time-units,math-methods,linq-unwrap,call-removal,assignment-removal,guard-removal,blank-predicates , COLLECTION-LITERALS,not-a-real-op");

        await Assert.That(GatedOperators.Csv(parsed)).IsEqualTo(
            "collection-literals,blank-predicates,guard-removal,assignment-removal,call-removal,linq-unwrap,math-methods,date-time-units,numeric-unary,for-increments,pattern-bounds,bare-if-conditions,null-handling");
        await Assert.That(GatedOperators.Csv(GatedOperators.Parse(null))).IsEqualTo("");
    }
}
