namespace Engine.Tests;

/// <summary>
/// Must-zero sentinels for the selection surface (#352). Selection inputs combine
/// conjunctively — operator gating × <c>--filter</c> × <c>--files</c> × <c>--since</c> ×
/// coverage — so an input that never reaches the engine is invisible in a normal run: the
/// output just looks like the other filters did the work. That is how <c>--files</c> stayed
/// a silent no-op on the F# front end for a whole release (#230).
///
/// <para>Zero is the one value that can't be faked. Each input gets a case passing the value
/// that MUST produce no mutants, and a positive companion that must produce a known
/// non-empty subset — the pair pins both directions, because an unbound input reports too
/// many and an over-eager one reports none, and either alone is satisfiable by a broken
/// engine. Every case asserts on the JSON report, never on console text.</para>
///
/// <para>The <c>SelectionScope</c> fixture is built for this: two files, two types, and one
/// operator each side, so a single leaked row names which side leaked. <c>--since</c>'s own
/// pair lives in <see cref="SinceScopeTests"/>, where the scratch git repo it needs already
/// stands up.</para>
/// </summary>
[NotInParallel("fixture:SelectionScope")]
public class SelectionSentinelTests
{
    const string Fixture = "SelectionScope";
    const string Target = "SelectionScope/SelectionScope.csproj";
    const string Tests = "SelectionScope.Tests/SelectionScope.Tests.csproj";

    // What each side of the fixture contributes to an unscoped run, by file. Asserting on
    // these rather than on counts is what makes a leak legible: "Beta.cs is in the report"
    // is the failure, not "4 != 3".
    static readonly string[] AlphaRows = ["Alpha.cs:11 Arithmetic", "Alpha.cs:20 Comparison"];

    static (ProcResult Mutate, List<ReportMutant> Rows) Run(params string[] extraArgs) =>
        RunIn(Harness.Fixture(Fixture), clean: true, extraArgs);

    static (ProcResult Mutate, List<ReportMutant> Rows) RunIn(string dir, bool clean, params string[] extraArgs)
    {
        if (clean)
        {
            Harness.CleanFixture(Fixture);
        }

        var report = Path.Combine(Harness.ScratchDir("selection-sentinel"), "report.json");
        var args = new List<string>
        {
            "--project", Path.Combine(dir, Target),
            "--tests-project", Path.Combine(dir, Tests),
            "--json", report,
            "--no-html",
            "--workers", "2",
        };
        args.AddRange(extraArgs);
        var mutate = Harness.MutateIn(dir, args.ToArray());
        return (mutate, File.Exists(report) ? Harness.ParseReport(report) : []);
    }

    /// <summary>A run that selected nothing is a RESULT, not a failure — and it has to be
    /// visibly one, or a build-shaped error message sends the reader hunting stale obj
    /// state. The report must still be a well-formed empty artifact for CI parsers.</summary>
    static async Task AssertSelectedNothing(ProcResult mutate, List<ReportMutant> rows, string scopeLabel)
    {
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(
            "an empty selection is a clean run, not an error:\n" + mutate.Merged);
        await Assert.That(rows).IsEmpty().Because("selected: " + string.Join("; ", rows));
        // The scope the CLI echoes is the receipt that the value was carried, not dropped —
        // "0 mutants" alone is also what a target with nothing to mutate prints.
        await Assert.That(mutate.StdOut).Contains($"0 mutants (0 source-mapped) in {scopeLabel}");
        await Assert.That(mutate.Merged).DoesNotContain("no mutant catalog").Because(
            "an out-of-scope compile writes an EMPTY catalog; a MISSING one means the compile "
            + "never ran, and conflating them misdiagnoses over-narrow selection as stale obj state");
    }

    static async Task AssertScopedToAlpha(ProcResult mutate, List<ReportMutant> rows)
    {
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode is 0 or 2).IsTrue().Because(mutate.Merged);
        // Beta is the whole point: an input that parsed but never bound leaves it in.
        await Assert.That(rows.Select(r => r.File).Distinct()).IsEquivalentTo(["Alpha.cs"])
            .Because("out-of-scope rows leaked: " + string.Join("; ", rows.Where(r => r.File != "Alpha.cs")));
        // …and the in-scope side is intact, so the narrowing didn't simply eat everything.
        foreach (var expected in AlphaRows)
        {
            await Assert.That(rows).Contains(r => $"{r.File}:{r.Line} {r.Mutato}" == expected)
                .Because($"{expected} missing — over-filtered. Got: " + string.Join("; ", rows));
        }
    }

    [Test]
    public async Task Filter_matching_no_symbol_selects_nothing()
    {
        var (mutate, rows) = Run("--filter", "SelectionScope.NoSuchType");

        await AssertSelectedNothing(mutate, rows, "SelectionScope.NoSuchType");
    }

    [Test]
    public async Task Filter_matching_one_type_excludes_the_other()
    {
        var (mutate, rows) = Run("--filter", "SelectionScope.Alpha");

        await AssertScopedToAlpha(mutate, rows);
    }

    [Test]
    public async Task Files_matching_no_file_selects_nothing()
    {
        // Regression for #352's first catch: this used to exit 1 under "single-pass build
        // produced no mutant catalog — the target's compile was skipped as up-to-date",
        // because the empty catalog the wrapper writes for an empty scope was gated on
        // --since alone. The advice in that message (rerun, or pass --tests) could never fix
        // it, and the glob — the actual cause — was never mentioned.
        var (mutate, rows) = Run("--files", "**/NoSuchFile.cs");

        await AssertSelectedNothing(mutate, rows, "**/NoSuchFile.cs");
    }

    [Test]
    public async Task Files_matching_one_file_excludes_the_other()
    {
        var (mutate, rows) = Run("--files", "**/Alpha.cs");

        await AssertScopedToAlpha(mutate, rows);
    }

    /// <summary>
    /// The gated operators are the selection input with no "no match" value to pass — the
    /// default set is never empty — so the must-zero runs the other way: OFF must emit none
    /// of the operator, and ON must emit it. A gate that never binds passes either half
    /// alone.
    /// </summary>
    [Test]
    public async Task Gated_operators_emit_nothing_until_they_are_asked_for()
    {
        var (baseRun, baseRows) = Run();
        await Assert.That(baseRun.TimedOut).IsFalse().Because("mutato timed out:\n" + baseRun.Merged);
        await Assert.That(baseRows).IsNotEmpty().Because("the unscoped run is the control");
        await Assert.That(baseRows).DoesNotContain(r => r.Mutato is "GuardRemoval" or "AssignmentRemoval")
            .Because("opt-in operators in a default run: " + string.Join("; ", baseRows));

        // Alpha.Clamp carries one of each shape, so each flag has exactly one site to find.
        var (guard, guardRows) = Run("--guard-removal");
        await Assert.That(guardRows).Contains(r => r.Mutato == "GuardRemoval")
            .Because("--guard-removal bound nothing:\n" + guard.Merged);
        await Assert.That(guardRows).DoesNotContain(r => r.Mutato == "AssignmentRemoval")
            .Because("one flag opened another operator's gate");

        var (assign, assignRows) = Run("--assignment-removal");
        await Assert.That(assignRows).Contains(r => r.Mutato == "AssignmentRemoval")
            .Because("--assignment-removal bound nothing:\n" + assign.Merged);
        await Assert.That(assignRows).DoesNotContain(r => r.Mutato == "GuardRemoval")
            .Because("one flag opened another operator's gate");
    }

    /// <summary>
    /// The config file is a second, independent binding of every selection input, and a key
    /// that parses into a field nobody reads is the same invisible bug as an unbound flag —
    /// so it earns the same pair. Runs on a fixture COPY: the config lives in a
    /// <c>.mutato/</c> directory beside the sources, and a crashed test must not leave one
    /// in the shared tree for the next run to inherit.
    /// </summary>
    [Test]
    public async Task Config_file_keys_bind_the_same_scope_as_the_flags()
    {
        var dir = Harness.CopyFixture(Fixture, "selection-config");
        Directory.CreateDirectory(Path.Combine(dir, ".mutato"));

        void Config(string body) => File.WriteAllText(
            Path.Combine(dir, ".mutato", "config.toml"),
            $"""
             project = "{Target}"
             tests-project = "{Tests}"
             {body}
             """);

        // Project/tests come from the config too, so these runs pass no selection ARGS at
        // all — anything that scopes the report came through the file.
        Config("""files = "**/Alpha.cs" """);
        var (files, filesRows) = RunConfigured(dir);
        await AssertScopedToAlpha(files, filesRows);

        Config("""filter = "SelectionScope.Alpha" """);
        var (filter, filterRows) = RunConfigured(dir);
        await AssertScopedToAlpha(filter, filterRows);

        Config("""files = "**/NoSuchFile.cs" """);
        var (empty, emptyRows) = RunConfigured(dir);
        await AssertSelectedNothing(empty, emptyRows, "**/NoSuchFile.cs");

        Config("guard-removal = true");
        var (guard, guardRows) = RunConfigured(dir);
        await Assert.That(guardRows).Contains(r => r.Mutato == "GuardRemoval")
            .Because("the guard-removal config key bound nothing:\n" + guard.Merged);
    }

    static (ProcResult Mutate, List<ReportMutant> Rows) RunConfigured(string dir)
    {
        var report = Path.Combine(Harness.ScratchDir("selection-config-report"), "report.json");
        var mutate = Harness.MutateIn(dir, "--json", report, "--no-html", "--workers", "2");
        return (mutate, File.Exists(report) ? Harness.ParseReport(report) : []);
    }
}
