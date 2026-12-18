namespace Engine.Tests;

/// <summary>
/// Must-zero sentinels for the selection surface. Selection inputs combine
/// conjunctively — operator gating × <c>--filter</c> × <c>--files</c> × <c>--since</c> ×
/// coverage — so an input that never reaches the engine is invisible in a normal run: the
/// output just looks like the other filters did the work.
///
/// <para>Zero is the one value that can't be faked. Each input gets a case passing the value
/// that MUST produce no mutants, and a positive companion that must produce a known
/// non-empty subset — the pair pins both directions, because an unbound input reports too
/// many and an over-eager one reports none, and either alone is satisfiable by a broken
/// engine. Every case asserts on the JSON report, never on console text. A selector that
/// names nothing in the code stops the run instead (ADR 0005): its refusal, which quotes the
/// entry and where it came from, is the receipt that the value was carried.</para>
///
/// <para>The <c>SelectionScope</c> fixture is built for this: two files, two types, and one
/// operator each side, so a single leaked row names which side leaked. <c>--since</c>'s own
/// pair lives in <see cref="SinceScopeTests"/>, where the scratch git repo it needs already
/// stands up.</para>
///
/// <para>Every run works on its own copy of the fixture rather than under a fixture lock: locked,
/// the class's ~2 min of runs formed one serial chain that outlasted the rest of the suite.</para>
/// </summary>
public class SelectionSentinelTests
{
    const string Fixture = "SelectionScope";
    const string Target = "SelectionScope/SelectionScope.csproj";
    const string Tests = "SelectionScope.Tests/SelectionScope.Tests.csproj";

    // What each side of the fixture contributes to an unscoped run, by file. Asserting on
    // these rather than on counts is what makes a leak legible: "Beta.cs is in the report"
    // is the failure, not "4 != 3".
    static readonly string[] AlphaRows = ["Alpha.cs:11 Arithmetic", "Alpha.cs:20 Comparison"];

    // The two must-zero values, shared by the flag cases and their config-key mirrors so the
    // pair can't drift apart into testing two different things.
    const string NoType = "SelectionScope.NoSuchType";
    const string NoFile = "**/NoSuchFile.cs";

    /// <summary>A run, its rows, and the report path it was ASKED for. The path is carried
    /// rather than dropped because "no report at all" and "a report holding no mutants" are
    /// precisely the two outcomes a must-zero sentinel exists to tell apart — folding a
    /// missing file into an empty list would rebuild, inside the test, the bug the test is
    /// here to catch.</summary>
    sealed record Selection(ProcResult Mutate, List<ReportMutant> Rows, string Report);

    static int runs;

    static Selection Run(params string[] extraArgs)
    {
        var key = "selection-sentinel-" + Interlocked.Increment(ref runs);
        var dir = Harness.CopyFixture(Fixture, key + "-fixture");
        var report = Path.Combine(Harness.ScratchDir(key), "report.json");
        var args = new List<string>
        {
            "--project",
            Path.Combine(dir, Target),
            "--test-project",
            Path.Combine(dir, Tests),
            "--json",
            report,
            "--no-html",
            "--workers",
            "2",
        };
        args.AddRange(extraArgs);
        var mutate = Harness.MutateIn(dir, args.ToArray());
        return new Selection(mutate, File.Exists(report) ? Harness.ParseReport(report) : [], report);
    }

    /// <summary>A run that selected nothing is a RESULT, not a failure — and it has to be
    /// visibly one, or a build-shaped error message sends the reader hunting stale obj
    /// state. The report must still be a well-formed empty artifact for CI parsers.</summary>
    static async Task AssertSelectedNothing(Selection sel, string scopeLabel)
    {
        var mutate = sel.Mutate;
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(
            "an empty selection is a clean run, not an error:\n" + mutate.Merged);
        // Before the rows: an ABSENT report also reads as "no mutants", and a sentinel that
        // accepts it would pass through the very regression it is watching for.
        await Assert.That(File.Exists(sel.Report)).IsTrue().Because(
            "no report was written at all — an empty selection still owes CI parsers a "
            + "well-formed empty artifact:\n" + mutate.Merged);
        await Assert.That(sel.Rows).IsEmpty().Because("selected: " + string.Join("; ", sel.Rows));
        // The scope the CLI echoes is the receipt that the value was carried, not dropped —
        // "no mutants" alone is also what a target with nothing to mutate prints. An empty catalog stops the run
        // before the baseline.
        await Assert.That(mutate.StdOut).Contains($"no mutants in {scopeLabel} — nothing to mutate");
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
        await Assert.That(mutate.Merged).DoesNotContain("no mutant catalog").Because(
            "an out-of-scope compile writes an EMPTY catalog; a MISSING one means the compile "
            + "never ran, and conflating them misdiagnoses over-narrow selection as stale obj state");
    }

    static async Task AssertScopedToAlpha(Selection sel)
    {
        var (mutate, rows) = (sel.Mutate, sel.Rows);
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(mutate.Merged);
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

    /// <summary>A selector that names nothing stops the run before the baseline with exit 1, naming the entry and
    /// where it came from: never a report that reads as a clean, empty run.</summary>
    static async Task AssertNamedNothing(Selection sel, string said)
    {
        var mutate = sel.Mutate;
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        await Assert.That(mutate.ExitCode).IsEqualTo(1).Because(
            "a selector that names nothing is a mistake, not an empty scope:\n" + mutate.Merged);
        await Assert.That(mutate.Merged).Contains(said);
        await Assert.That(sel.Rows).IsEmpty().Because("selected: " + string.Join("; ", sel.Rows));
        await Assert.That(mutate.Merged).DoesNotContain("baseline green");
    }

    [Test]
    public async Task Filter_matching_no_symbol_stops_the_run()
    {
        await AssertNamedNothing(Run("--filter", NoType), $"--filter entry '{NoType}' names no");
    }

    [Test]
    public async Task Filter_matching_one_type_excludes_the_other()
    {
        await AssertScopedToAlpha(Run("--filter", "SelectionScope.Alpha"));
    }

    /// <summary>A member selector takes its member's mutants and none of its neighbours': the front-end compiles the
    /// whole type in, so a member part that never bound reports Add's rows too.</summary>
    [Test]
    [Arguments("SelectionScope.Alpha.Clamp", "Alpha.cs:20 Comparison", 17, 29)]
    [Arguments("SelectionScope.Alpha.Add(int, int)", "Alpha.cs:11 Arithmetic", 9, 12)]
    public async Task Filter_naming_a_member_excludes_its_neighbours(string member, string expected, int from, int to)
    {
        var sel = Run("--filter", member);

        await Assert.That(sel.Mutate.ExitCode).IsEqualTo(0).Because(sel.Mutate.Merged);
        await Assert.That(sel.Rows).Contains(r => $"{r.File}:{r.Line} {r.Mutato}" == expected)
            .Because("over-filtered: " + string.Join("; ", sel.Rows));
        await Assert.That(sel.Rows.All(r => r.File == "Alpha.cs" && r.Line >= from && r.Line <= to)).IsTrue()
            .Because("rows outside the member leaked: " + string.Join("; ", sel.Rows));
    }

    [Test]
    public async Task Filter_naming_no_member_stops_the_run_and_suggests_the_nearest()
    {
        await AssertNamedNothing(Run("--filter", "SelectionScope.Alpha.Clmap"),
            "names no type, namespace or member in SelectionScope. Did you mean SelectionScope.Alpha.Clamp?");
    }

    [Test]
    public async Task Files_matching_no_file_stops_the_run()
    {
        // Not under "single-pass build produced no mutant catalog — the target's compile was skipped as up-to-date":
        // the wrapper writes an empty catalog for any empty scope, and that message's advice (rerun, or pass --tests)
        // can't fix a glob that matches nothing.
        await AssertNamedNothing(Run("--files", NoFile), $"--files entry '{NoFile}' matches no source file");
    }

    [Test]
    public async Task A_line_range_with_no_mutant_on_it_selects_nothing()
    {
        // The range names lines that exist, so it is an empty scope, not a miss.
        await AssertSelectedNothing(Run("--files", "**/Alpha.cs:1"), "**/Alpha.cs:1");
    }

    [Test]
    public async Task Files_matching_one_file_excludes_the_other()
    {
        await AssertScopedToAlpha(Run("--files", "**/Alpha.cs"));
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
        var control = Run();
        await Assert.That(control.Mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + control.Mutate.Merged);
        await Assert.That(control.Rows).IsNotEmpty().Because("the unscoped run is the control");
        await Assert.That(control.Rows)
            .DoesNotContain(r => r.Mutato is "GuardRemoval" or "AssignmentRemoval" or "CallRemoval"
                or "ForcedConditional" or "Math" or "DateTime" or "Update" or "NullHandling")
            .Because("opt-in operators in a default run: " + string.Join("; ", control.Rows));

        await AssertOpensOnly(Run("--guard-removal"), "guard-removal", "GuardRemoval", "AssignmentRemoval",
            "CallRemoval");
        await AssertOpensOnly(Run("--assignment-removal"), "assignment-removal", "AssignmentRemoval", "GuardRemoval",
            "CallRemoval");
        await AssertOpensOnly(Run("--call-removal"), "call-removal", "CallRemoval", "GuardRemoval",
            "AssignmentRemoval");
        // Clamp's guard is forced TRUE only: forced false it is guard removal.
        await AssertOpensOnly(Run("--force-conditionals"), "force-conditionals", "ForcedConditional", "GuardRemoval",
            "CallRemoval");
        await AssertOpensOnly(Run("--math-methods"), "math-methods", "Math", "DateTime", "GuardRemoval",
            "AssignmentRemoval", "CallRemoval");
        await AssertOpensOnly(Run("--date-time-units"), "date-time-units", "DateTime", "Math", "GuardRemoval",
            "AssignmentRemoval", "CallRemoval");
        await AssertOpensOnly(Run("--for-increments"), "for-increments", "Update", "GuardRemoval",
            "AssignmentRemoval", "CallRemoval", "Math", "DateTime");
        await AssertOpensOnly(Run("--null-handling"), "null-handling", "NullHandling", "GuardRemoval",
            "AssignmentRemoval", "CallRemoval", "Math", "DateTime", "Update");
    }

    /// <summary>One gate open, the others shut. <c>Alpha</c> is built with exactly ONE site of
    /// each shape, so the count is pinned rather than merely non-zero: a duplicated row is its
    /// own emission bug, and "at least one" would wave it through.</summary>
    static async Task AssertOpensOnly(Selection sel, string asked, string opened, params string[] shut)
    {
        await Assert.That(sel.Mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + sel.Mutate.Merged);
        await Assert.That(sel.Rows.Count(r => r.Mutato == opened)).IsEqualTo(1)
            .Because($"{asked} should bind the one {opened} site in Alpha, got: "
                + string.Join("; ", sel.Rows));
        await Assert.That(sel.Rows).DoesNotContain(r => shut.Contains(r.Mutato))
            .Because($"{asked} opened another gate too: " + string.Join("; ", sel.Rows));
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
            Path.Combine(dir, ".mutato", "config.json"),
            $$"""
             { "projects": ["{{Target}}"], "test-projects": ["{{Tests}}"], {{body}} }
             """);

        // Project/tests come from the config too, so these runs pass no selection ARGS at
        // all — anything that scopes the report came through the file.
        Config("""  "files": ["**/Alpha.cs"] """);
        await AssertScopedToAlpha(RunConfigured(dir));

        Config($"""  "files": ["{NoFile}"] """);
        await AssertNamedNothing(RunConfigured(dir), $"the config's files entry '{NoFile}' matches no source file");

        Config("""  "filter": "SelectionScope.Alpha" """);
        await AssertScopedToAlpha(RunConfigured(dir));

        Config($"""  "filter": "{NoType}" """);
        await AssertNamedNothing(RunConfigured(dir), $"the config's filter entry '{NoType}' names no");

        Config("\"operators\": [\"guard-removal\"]");
        await AssertOpensOnly(RunConfigured(dir), "the guard-removal operator", "GuardRemoval", "AssignmentRemoval",
            "CallRemoval");

        Config("\"operators\": [\"call-removal\"]");
        await AssertOpensOnly(RunConfigured(dir), "the call-removal operator", "CallRemoval", "GuardRemoval",
            "AssignmentRemoval");

        Config("\"operators\": [\"math-methods\"]");
        await AssertOpensOnly(RunConfigured(dir), "the math-methods operator", "Math", "DateTime", "CallRemoval");

        Config("\"operators\": [\"date-time-units\"]");
        await AssertOpensOnly(RunConfigured(dir), "the date-time-units operator", "DateTime", "Math", "CallRemoval");

        Config("\"operators\": [\"for-increments\"]");
        await AssertOpensOnly(RunConfigured(dir), "the for-increments operator", "Update", "CallRemoval");

        Config("\"operators\": [\"null-handling\"]");
        await AssertOpensOnly(RunConfigured(dir), "the null-handling operator", "NullHandling", "CallRemoval");
    }

    static Selection RunConfigured(string dir)
    {
        var report = Path.Combine(Harness.ScratchDir("selection-config-report"), "report.json");
        var mutate = Harness.MutateIn(dir, "--json", report, "--no-html", "--workers", "2");
        return new Selection(mutate, File.Exists(report) ? Harness.ParseReport(report) : [], report);
    }
}
