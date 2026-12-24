using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The survivors query: mutant handles that survive edits to tests and to other code, the results file a
/// detached run writes, and the bounded, grouped page read from it. A survivor is never listed beside a verdict mutato
/// doesn't stand behind.
/// </summary>
public class SurvivorsQueryTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-survivors-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    string Source(string text)
    {
        var path = Path.Combine(dir, "src", "Calc.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    const string Calc = """
        public static class Calc
        {
            public static int Add(int a, int b) => a + b;
            public static bool Big(int x) => x > 10;
        }
        """;

    static Mutant M(int id, string file, int line, string op, string method, string original, string replacement,
        string lineText, string? disabled = null) => new()
    {
        Id = id,
        Disabled = disabled,
        DeclaringType = "Calc",
        MethodName = method,
        Owner = method == "Add" ? "M:Calc.Add(System.Int32,System.Int32)" : null,
        Operator = op,
        Symbol = $"{original}  ->  {replacement}",
        Replacement = replacement,
        Source = new SourceInfo(file, line, lineText.IndexOf(original, StringComparison.Ordinal) + 1, line,
            lineText.IndexOf(original, StringComparison.Ordinal) + 1 + original.Length, lineText),
    };

    List<Mutant> Catalog(string file)
    {
        var lines = File.ReadAllLines(file);

        int LineOf(string s) => Array.FindIndex(lines, l => l.Contains(s)) + 1;

        var add = LineOf("a + b");
        var big = LineOf("x > 10");
        return
        [
            M(1, file, add, "Arithmetic", "Add", "a + b", "a - b", lines[add - 1]),
            M(2, file, big, "Comparison", "Big", "x > 10", "x >= 10", lines[big - 1]),
            M(3, file, big, "Comparison", "Big", "x > 10", "x <= 10", lines[big - 1]),
        ];
    }

    [Test]
    public async Task A_handle_stays_put_when_other_lines_move_and_changes_with_its_own_lines()
    {
        var file = Source(Calc);
        var before = MutantHandles.For(Catalog(file), dir, _ => "Calc.dll");

        // A line added above: every mutant moves down a line, and keeps its handle.
        File.WriteAllText(file, "// a comment\n\n" + Calc);
        var moved = MutantHandles.For(Catalog(file), dir, _ => "Calc.dll");
        await Assert.That(moved[1]).IsEqualTo(before[1]);
        await Assert.That(moved[2]).IsEqualTo(before[2]);

        // Its own line rewritten: a different mutant.
        File.WriteAllText(file, Calc.Replace("x > 10", "x > 10 && x < 99"));
        var rewritten = MutantHandles.For(Catalog(file), dir, _ => "Calc.dll");
        await Assert.That(rewritten[2]).IsNotEqualTo(before[2]);
        await Assert.That(rewritten[1]).IsEqualTo(before[1]);

        // Two mutants at one site are two handles, each shaped as one.
        await Assert.That(before[2]).IsNotEqualTo(before[3]);
        await Assert.That(before.Values.All(MutantHandles.IsHandle)).IsTrue();
    }

    [Test]
    public async Task Handles_keys_and_line_hashes_keep_their_persisted_values()
    {
        // Pinned: handles, history keys and line hashes are persisted, so a change to ShortHash or to what a
        // call site hashes would orphan every saved one.
        var file = Source(Calc);
        await Assert.That(MutantKeys.Readable(Catalog(file), dir)[1]).IsEqualTo(
            "src/Calc.cs|Calc.Add|Arithmetic|981a391d25e7#0");
        await Assert.That(MutantHandles.For(Catalog(file), dir, _ => "Calc.dll")[1]).IsEqualTo("f213b9c18c7a");
        await Assert.That(RunResults.LinesHash("a + b")).IsEqualTo("cb23f6635a581786");
    }

    [Test]
    public async Task A_linked_file_compiled_into_two_targets_gives_each_its_own_handle()
    {
        var file = Source(Calc);
        var one = Catalog(file)[0];
        var other = one.WithId(101);

        Func<Mutant, string> targetOf = m => m.Id > 100 ? "B.dll" : "A.dll";

        var handles = MutantHandles.For([one, other], dir, targetOf);

        await Assert.That(handles[1]).IsNotEqualTo(handles[101]);
        // Keyed per target, neither takes an ordinal from the other, so the catalog's order doesn't move them.
        var reordered = MutantHandles.For([other.WithId(1), one.WithId(101)], dir, m => m.Id > 100 ? "A.dll" : "B.dll");
        await Assert.That(reordered[101]).IsEqualTo(handles[1]);
        await Assert.That(reordered[1]).IsEqualTo(handles[101]);
        // Nor which other targets the run had: B alone gives its mutant the handle B has beside A.
        var alone = MutantHandles.For([other], dir, _ => "B.dll");
        await Assert.That(alone[101]).IsEqualTo(handles[101]);
    }

    [Test]
    public async Task A_kill_a_deadline_guard_ended_is_untrusted()
    {
        var note = RunResults.TrustNoteOf(new Verdict(MutantStatus.Killed, 5, null, DeadlineEnded: true), false, false);

        await Assert.That(note!).Contains("deadline guard");
        await Assert.That(RunResults.TrustNoteOf(new Verdict(MutantStatus.Killed, 5, null), false, false)).IsNull();
        // Survived in the sweep, killed when the audit re-decided it: not a survivor to write a test for.
        await Assert.That(RunResults.TrustNoteOf(new Verdict(MutantStatus.Survived, 5, null), false, false,
            auditDivergent: true)!).Contains("isolation audit");
    }

    [Test]
    public async Task The_results_keep_the_text_the_build_saw_when_the_file_changed_during_the_run()
    {
        var file = Source(Calc);
        var catalog = Catalog(file);
        // Lines inserted above while the run went on: the recorded line now holds other code.
        File.WriteAllText(file, "// one\n// two\n" + Calc);
        var ledger = new VerdictLedger();
        ledger.Record(catalog[0].Id, MutantStatus.Survived);

        var results = RunResults.From(ledger.Snapshot(catalog), catalog, dir, new Dictionary<int, string[]>(),
            new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0, aborted: false);

        await Assert.That(results.Mutants.Single(m => m.Member == "Calc.Add").Original).IsEqualTo("a + b");
    }

    const string Spread = """
        public static class Calc
        {
            public static int Sum(int a, int b) =>
                a
                + b;
        }
        """;

    /// <summary>A mutant whose span is the expression over the method's last two lines.</summary>
    static Mutant SpreadMutant(string file)
    {
        var lines = File.ReadAllLines(file);
        var first = Array.FindIndex(lines, l => l.Trim() == "a") + 1;
        var col = lines[first - 1].IndexOf('a') + 1;
        return new Mutant
        {
            Id = 1,
            DeclaringType = "Calc",
            MethodName = "Sum",
            Operator = "Arithmetic",
            Symbol = "+  ->  -",
            Replacement = "a - b",
            Source = new SourceInfo(file, first, col, first + 1, lines[first].IndexOf('b') + 2, lines[first - 1]),
        };
    }

    RunResults SpreadResults(Mutant m)
    {
        var ledger = new VerdictLedger();
        ledger.Record(m.Id, MutantStatus.Survived);
        return RunResults.From(ledger.Snapshot([m]), [m], dir, new Dictionary<int, string[]>(),
            new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0, aborted: false,
            sourcesFrom: DateTime.UtcNow.AddMinutes(-1));
    }

    [Test]
    public async Task A_span_over_several_lines_is_read_whole_from_a_file_the_run_did_not_see_change()
    {
        var file = Source(Spread);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));

        var original = SpreadResults(SpreadMutant(file)).Mutants.Single().Original;

        await Assert.That(original).IsEqualTo("a\n        + b");
    }

    [Test]
    public async Task A_span_over_several_lines_in_a_file_changed_during_the_run_keeps_only_its_first_line()
    {
        var file = Source(Spread);
        var m = SpreadMutant(file);
        // Its first line as it was, a later one edited while the run went on.
        File.WriteAllText(file, Spread.Replace("+ b;", "+ b * 2;"));

        var original = SpreadResults(m).Mutants.Single().Original;

        await Assert.That(original).IsEqualTo("a …");
    }

    RunResults Results(params (MutantStatus Status, string? Inferred)[] verdicts)
    {
        var file = Source(Calc);
        var catalog = Catalog(file);
        var ledger = new VerdictLedger();
        for (var i = 0; i < verdicts.Length; i++)
        {
            ledger.Record(catalog[i].Id, verdicts[i].Status, inferredReason: verdicts[i].Inferred);
        }
        var cov = catalog.ToDictionary(
            m => m.Id,
            m => new[] { $"Tests.CalcTests.Test{m.Id}", "Tests.CalcTests.Shared" });
        return RunResults.From(ledger.Snapshot(catalog), catalog, dir, cov,
            new Dictionary<string, double> { ["Tests.CalcTests.Shared"] = 12.34 }, ReportTests.None,
            ["a trust note"], null,
            "Calc.dll", 0, aborted: false);
    }

    [Test]
    public async Task The_results_keep_each_mutant_with_its_change_member_and_tests()
    {
        var results = Results(
            (MutantStatus.Survived, null),
            (MutantStatus.Killed, null),
            (MutantStatus.NoCoverage, null));

        var add = results.Mutants.Single(m => m.Member == "Calc.Add");
        await Assert.That(add.File).IsEqualTo("src/Calc.cs");
        // Its member pastes back into --filter, and its signature names the overload.
        await Assert.That(add.Signature).IsEqualTo("M:Calc.Add(System.Int32,System.Int32)");
        // A mutant whose catalog names no owner is shown by its type, which a filter takes too.
        await Assert.That(results.Mutants.Where(m => m.Line != add.Line).Select(m => m.Member).Distinct())
            .IsEquivalentTo(new[] { "Calc" });
        await Assert.That(add.Original).IsEqualTo("a + b");
        await Assert.That(add.Replacement).IsEqualTo("a - b");
        await Assert.That(add.Status).IsEqualTo("survived");
        await Assert.That(add.TrustNote).IsNull();
        // The lines it covers, as a hash a recheck checks them against.
        await Assert.That(add.Lines).IsEqualTo(RunResults.LinesHash(
            File.ReadAllLines(Path.Combine(dir, "src", "Calc.cs"))[add.Line - 1]));
        await Assert.That(add.Tests.Select(i => results.Tests[i].Name)).Contains("Tests.CalcTests.Shared");
        await Assert.That(results.Tests.Single(t => t.Name == "Tests.CalcTests.Shared").BaselineMs).IsEqualTo(12.3);
        await Assert.That(results.Trust).Contains("a trust note");
    }

    [Test]
    public async Task Pending_and_timed_out_verdicts_are_kept_apart_from_the_survivors()
    {
        var results = Results((MutantStatus.Survived, null), (MutantStatus.Killed, "cooperative timeout"),
            (MutantStatus.Pending, null));

        await Assert.That(results.Mutants.Count(m => RunQueries.GroupOf(m) == RunQueries.Groups.Survived)).IsEqualTo(1);
        var untrusted = results.Mutants.Where(m => RunQueries.GroupOf(m) == RunQueries.Groups.Untrusted).ToList();
        await Assert.That(untrusted.Count).IsEqualTo(2);
        await Assert.That(untrusted.Single(m => m.Status == "killed").TrustNote!).Contains("timed out");
        await Assert.That(untrusted.Single(m => m.Status == "pending").TrustNote!).Contains("never scored");
    }

    [Test]
    public async Task First_touch_survivors_left_warm_are_untrusted_and_not_in_the_survived_total()
    {
        // The survivors page lists them as untrusted; its totals and score agree with it.
        var file = Source(Calc);
        var catalog = Catalog(file);
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Survived);
        ledger.Record(2, MutantStatus.Survived);
        ledger.Record(3, MutantStatus.Killed);
        var results = RunResults.From(ledger.Snapshot(catalog, new HashSet<int> { 2 }), catalog, dir,
            new Dictionary<int, string[]>(), new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0,
            aborted: false);

        await Assert.That(results.Totals.Survived).IsEqualTo(1);
        await Assert.That(results.Totals.Unverified).IsEqualTo(1);
        await Assert.That(results.Totals.Score).IsEqualTo(50);
        await Assert.That(results.Mutants.Count(m => RunQueries.GroupOf(m) == RunQueries.Groups.Untrusted)).IsEqualTo(
            1);
        FinishedRun(results);
        var (page, error) = RunQueries.Survivors(dir, null, TimeProvider.System);
        await Assert.That(error).IsNull();
        await Assert.That(RunQueries.Describe(page!).First())
            .Contains("1 survived").And.Contains("1 survivor not verified: first touch, over the reroute budget");
        // A C# survivor's signature, to scope a rerun to its overload.
        await Assert.That(RunQueries.Describe(page!)).Contains(
            "      signature: M:Calc.Add(System.Int32,System.Int32)");
    }

    [Test]
    public async Task Mutants_a_disable_comment_took_out_are_listed_and_counted_as_ignored_outside_the_score()
    {
        var file = Source(Calc);
        var catalog = Catalog(file);
        var big = catalog[2].Source!;
        var disabled = M(3, file, big.StartLine, "Comparison", "Big", "x > 10", "x <= 10", big.LineText,
            "comment: equivalent here");
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Survived);
        ledger.Record(2, MutantStatus.Killed);
        var outcome = ledger.Snapshot(catalog[..2]) with { Disabled = [disabled] };
        var results = RunResults.From(outcome, catalog, dir, new Dictionary<int, string[]>(),
            new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0, aborted: false);

        await Assert.That(results.Totals.Ignored).IsEqualTo(1);
        await Assert.That(results.Totals.Score).IsEqualTo(50);
        var ignored = results.Mutants.Single(m => m.Status == RunResults.Ignored);
        // Its handle is the one it has in a run that tests it.
        await Assert.That(ignored.Handle).IsEqualTo(MutantHandles.For(catalog, dir, _ => "Calc.dll")[3]);
        await Assert.That(ignored.Reason).IsEqualTo("comment: equivalent here");
        await Assert.That(ignored.TrustNote).IsNull();
        await Assert.That(RunQueries.GroupOf(ignored)).IsEqualTo(RunQueries.Groups.Ignored);

        FinishedRun(results);
        var (page, error) = RunQueries.Survivors(dir, null, TimeProvider.System);
        await Assert.That(error).IsNull();
        var group = page!.Groups.Single(g => g.Name == RunQueries.Groups.Ignored);
        await Assert.That(group.Total).IsEqualTo(1);
        await Assert.That(group.Items.Single().Reason).IsEqualTo("comment: equivalent here");
        await Assert.That(page.Groups.Single(g => g.Name == RunQueries.Groups.Survived).Total).IsEqualTo(1);
        var text = RunQueries.Describe(page).ToList();
        await Assert.That(text.First()).Contains("; 1 ignored by disable comments, not in the score");
        await Assert.That(text).Contains("      ignored: comment: equivalent here");
    }

    [Test]
    public async Task A_run_left_with_only_unverified_survivors_shows_no_score()
    {
        // A 0% there would read as measured.
        var file = Source(Calc);
        var catalog = Catalog(file);
        var ledger = new VerdictLedger();
        foreach (var m in catalog)
        {
            ledger.Record(m.Id, MutantStatus.Survived);
        }
        var results = RunResults.From(ledger.Snapshot(catalog, new HashSet<int> { 1, 2, 3 }), catalog, dir,
            new Dictionary<int, string[]>(), new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0,
            aborted: false);
        FinishedRun(results);
        var (page, _) = RunQueries.Survivors(dir, null, TimeProvider.System);

        await Assert.That(RunQueries.Describe(page!).First())
            .Contains("no verified score: all 3 survivors are unverified —").And.DoesNotContain("score 0%");
        var counts = new ResultTotals { Killed = 0, Survived = 0, NoCoverage = 0, Unverified = 3, Score = 0 };
        await Assert.That(
                DetachedRun.Outcome(
                    new RunStatus
                    {
                        Id = "x",
                        Phase = RunPhase.Done,
                        Directory = dir,
                        Scope = "all types",
                        Args = [],
                        StartedAt = DateTimeOffset.Now,
                        Totals = counts
                    },
                    ExitCodes.BelowBreak,
                    false))
            .StartsWith("completed, below the break threshold: no verified score: all 3 survivors are unverified (");
    }

    [Test]
    public async Task Legacy_covered_basis_results_recompute_the_unified_score_on_read()
    {
        var runDir = RunStore.Create(dir, "legacy-run");
        File.WriteAllText(
            RunResults.PathIn(runDir),
            """
            {
              "totals": { "killed": 8, "survived": 2, "noCoverage": 10, "score": 80, "basis": "covered" },
              "mutants": []
            }
            """);
        RunStore.Write(runDir, new RunStatus
        {
            Id = "legacy-run",
            Phase = RunPhase.Done,
            Directory = dir,
            Scope = "all types",
            Args = [],
            StartedAt = DateTimeOffset.Now,
            Totals = new ResultTotals { Killed = 8, Survived = 2, NoCoverage = 10, Score = 80 },
        }, TimeProvider.System);

        var loaded = RunResults.Read(runDir);
        await Assert.That(loaded?.Totals.Score).IsEqualTo(40);
        await Assert.That(RunStore.Read(runDir)?.Totals?.Score).IsEqualTo(40);
        var (page, error) = RunQueries.Survivors(dir, "legacy-run", TimeProvider.System);
        await Assert.That(error).IsNull();
        await Assert.That(RunQueries.Describe(page!).First()).Contains("score 40%");
    }

    string FinishedRun(RunResults results, string id = "20261101-000000-0000")
    {
        var runDir = RunStore.Create(dir, id);
        RunStore.Write(runDir, new RunStatus
        {
            Id = id,
            Phase = RunPhase.Done,
            Directory = dir,
            Scope = "all types",
            Args = [],
            StartedAt = DateTimeOffset.Now,
        }, TimeProvider.System);
        results.Write(runDir);
        return runDir;
    }

    [Test]
    public async Task A_page_is_bounded_per_group_and_says_how_many_there_are()
    {
        var file = Source(Calc);
        var template = Results((MutantStatus.Survived, null)).Mutants[0];
        var many = Enumerable.Range(0, 250)
            .Select(
                i => template with
                {
                    Handle = $"{i:x12}",
                    Line = i + 1,
                    File = i % 2 == 0 ? "src/Calc.cs" : "src/Other.cs"
                })
            .ToList();
        FinishedRun(Results((MutantStatus.Survived, null)) with { Mutants = many });

        var (page, error) = RunQueries.Survivors(dir, null, TimeProvider.System);

        await Assert.That(error).IsNull();
        var survived = page!.Groups.Single(g => g.Name == RunQueries.Groups.Survived);
        await Assert.That(survived.Total).IsEqualTo(250);
        await Assert.That(survived.Items.Count).IsEqualTo(RunQueries.DefaultLimit);
        await Assert.That(page.Guidance).Contains("signal, not a hard rule");

        // Asking for more than the cap gets the cap; a group and a file glob narrow it.
        var (big, _) = RunQueries.Survivors(dir, null, TimeProvider.System, limit: 10_000);
        await Assert.That(big!.Groups.Single(g => g.Name == RunQueries.Groups.Survived).Items.Count)
            .IsEqualTo(RunQueries.MaxLimit);
        var (other, _) = RunQueries.Survivors(dir, null, TimeProvider.System, files: "Other.cs", group: RunQueries.Groups.Survived,
            offset: 120);
        await Assert.That(other!.Groups.Count).IsEqualTo(1);
        await Assert.That(other.Groups[0].Total).IsEqualTo(125);
        await Assert.That(other.Groups[0].Items.Count).IsEqualTo(5);
        await Assert.That(other.Groups[0].Items.All(i => i.Where.StartsWith("src/Other.cs:"))).IsTrue();
        _ = file;
    }

    [Test]
    public async Task A_run_with_nothing_to_list_says_why()
    {
        await Assert.That(RunQueries.Survivors(dir, null, TimeProvider.System).Error!).Contains("no detached runs");

        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, new RunStatus
        {
            Id = "20261101-000000-0000",
            Phase = RunPhase.Starting,
            Directory = dir,
            Scope = "all types",
            Args = [],
            StartedAt = DateTimeOffset.Now,
        }, TimeProvider.System);
        await Assert.That(RunQueries.Survivors(dir, null, TimeProvider.System).Error!).Contains("still in starting");
        await Assert.That(RunQueries.Survivors(dir, null, TimeProvider.System, group: "nope").Error!).Contains(
            "unknown group");
    }

    [Test]
    public async Task The_change_reads_on_one_line()
    {
        var m = Results((MutantStatus.Survived, null)).Mutants[0] with
        {
            Original = "if (x)\n    {\n        return;\n    }",
            Replacement = "",
        };

        await Assert.That(RunQueries.Change(m)).IsEqualTo("if (x) { return; } → (removed)");
    }

    [Test]
    public async Task The_setup_names_what_a_run_would_use_without_building()
    {
        var setup = RunQueries.DescribeSetup(dir, TimeProvider.System);
        await Assert.That(setup.Source).IsEqualTo("none");
        await Assert.That(setup.Problem).IsNotNull();
        await Assert.That(setup.Config).IsNull();

        Directory.CreateDirectory(Path.Combine(dir, MutatoDir.Name));
        File.WriteAllText(
            MutatoDir.ConfigPath(dir),
            """{ "projects": ["src/Lib.csproj"], "test-projects": ["test/Lib.Tests.csproj"] }""");
        setup = RunQueries.DescribeSetup(dir, TimeProvider.System);
        await Assert.That(setup.Source).IsEqualTo("config");
        await Assert.That(setup.Targets).IsEquivalentTo(["src/Lib.csproj"]);
        await Assert.That(setup.Suites.Single().Project).IsEqualTo("test/Lib.Tests.csproj");
        // Neither project exists here: a run would refuse them, and the setup says so.
        await Assert.That(setup.Problem!).Contains("src/Lib.csproj doesn't exist");

        // A test project alone, referencing two projects: no single target to derive, which a run refuses.
        Directory.CreateDirectory(Path.Combine(dir, "test"));
        File.WriteAllText(Path.Combine(dir, "test", "Lib.Tests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../src/A/A.csproj" />
                <ProjectReference Include="../src/B/B.csproj" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(MutatoDir.ConfigPath(dir), """{ "test-projects": ["test/Lib.Tests.csproj"] }""");
        setup = RunQueries.DescribeSetup(dir, TimeProvider.System);
        await Assert.That(setup.Targets).IsEmpty();
        await Assert.That(setup.Problem!).Contains("no single target can be derived from test/Lib.Tests.csproj");

        // A prebuilt tests assembly with no project: no target, which a run refuses.
        File.WriteAllText(MutatoDir.ConfigPath(dir), """{ "test-assembly": "bin/Lib.Tests.dll" }""");
        await Assert.That(RunQueries.DescribeSetup(dir, TimeProvider.System).Problem!).Contains("no project");

        // Two targets, one test project that reaches only one of them: a run refuses that too.
        foreach (var name in new[] { "A", "B" })
        {
            Directory.CreateDirectory(Path.Combine(dir, "src", name));
            File.WriteAllText(Path.Combine(dir, "src", name, $"{name}.csproj"),
                """<Project Sdk="Microsoft.NET.Sdk" />""");
        }
        File.WriteAllText(Path.Combine(dir, "test", "Lib.Tests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../src/A/A.csproj" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(MutatoDir.ConfigPath(dir),
            """{ "projects": ["src/A/A.csproj", "src/B/B.csproj"], "test-projects": ["test/Lib.Tests.csproj"] }""");
        await Assert.That(RunQueries.DescribeSetup(dir, TimeProvider.System).Problem!).Contains(
            "doesn't reference B.csproj");

        File.WriteAllText(MutatoDir.ConfigPath(dir), "{ not json");
        await Assert.That(RunQueries.DescribeSetup(dir, TimeProvider.System).ConfigProblem).IsNotNull();

        // A pre-release key name: Load refuses the run, so the setup says so rather than describing discovery's pick.
        File.WriteAllText(MutatoDir.ConfigPath(dir), """{ "project": ["src/A/A.csproj"], "tf": "net8.0" }""");
        var renamed = RunQueries.DescribeSetup(dir, TimeProvider.System).ConfigProblem!;
        await Assert.That(renamed).Contains("'project' was renamed to 'projects'");
        await Assert.That(renamed).Contains("'tf' was renamed to 'target-framework'");

        // Both names: a run refuses to pick one.
        File.WriteAllText(Path.Combine(dir, MutatoDir.Name, MutatoDir.CommentedConfigFileName), "{}");
        await Assert.That(RunQueries.DescribeSetup(dir, TimeProvider.System).ConfigProblem!)
            .Contains(MutatoDir.BothConfigsRefusal);
    }

    [Test]
    public async Task The_group_options_help_names_every_group()
    {
        var help = RunCommands.BuildSurvivorsCommand(TimeProvider.System).Options
            .Single(o => o.Name == "--group").Description!;

        foreach (var group in RunQueries.Groups.All)
        {
            await Assert.That(help).Contains(group);
        }
    }

    [Test]
    [Arguments("Window*.cs", "src/UI/WindowManager.cs", true)]
    [Arguments("**/Retry/*.cs", "src/Polly/Retry/RetryHelper.cs", true)]
    [Arguments("Retry/*.cs", "src/Polly/Retry/RetryHelper.cs", true)]
    [Arguments("src/Calc.cs", "src/Calc.cs", true)]
    [Arguments("alc.cs", "src/Calc.cs", false)]
    [Arguments("*.cs", "src/Calc.fs", false)]
    [Arguments("**/*.cs", "Calc.cs", true)]
    [Arguments("**/*.cs", "src/Calc.cs", true)]
    [Arguments("src/**/Calc.cs", "src/Calc.cs", true)]
    [Arguments("src/**/Calc.cs", "lib/Calc.cs", false)]
    public async Task A_files_glob_means_what_it_means_to_the_files_flag(string glob, string path, bool matches)
    {
        await Assert.That(FileGlob.Matches(glob, path)).IsEqualTo(matches);
    }
}
