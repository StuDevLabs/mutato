using Microsoft.Extensions.Time.Testing;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// One mutant in full, and the recheck by handle: the diff against the source as it is now, the refusals that
/// name what's wrong, the scope a recheck replaces, and what its status says for each handle it was for.
/// </summary>
public class MutantRecheckTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-recheck-").FullName;
    readonly FakeTimeProvider time = new(DateTimeOffset.Now);

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    const string Source = """
        namespace Shop;

        public static class Prices
        {
            public static decimal Discount(decimal price, int qty)
            {
                if (qty > 10)
                {
                    return price * 0.9m;
                }

                return price;
            }
        }
        """;

    ResultMutant Mutant(string handle = "f43b3da04765", string status = "survived") => new()
    {
        Handle = handle,
        File = "src/Prices.cs",
        Line = 7,
        Column = 13,
        EndLine = 7,
        EndColumn = 21,
        Operator = "Comparison",
        Description = ">  ->  >=",
        Original = "qty > 10",
        Replacement = "qty >= 10",
        Member = "Shop.Prices.Discount",
        Status = status,
        Tests = [0],
        TestCount = 1,
    };

    string WriteSource(string text = Source)
    {
        var path = Path.Combine(dir, "src", "Prices.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    string Run(string id, string phase, RunResults? results, RecheckTarget? recheck = null,
        IReadOnlyList<string>? args = null)
    {
        var runDir = RunStore.Create(dir, id);
        RunStore.Write(runDir, new RunStatus
        {
            Id = id,
            Phase = phase,
            Directory = dir,
            Scope = "all types",
            Args = args ?? ["run"],
            StartedAt = time.GetLocalNow(),
            Recheck = recheck,
        }, time);
        results?.Write(runDir);
        return runDir;
    }

    static RunResults Results(params ResultMutant[] mutants) => new()
    {
        Totals = new ResultTotals { Survived = mutants.Length },
        Tests = [new ResultTest { Name = "Shop.Tests.PriceTests.Discount_returns_a_price", BaselineMs = 6.5 }],
        Mutants = mutants,
    };

    [Test]
    public async Task A_mutant_shows_its_change_with_context_and_its_tests_with_their_baselines()
    {
        WriteSource();
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant()));

        var (detail, error) = MutantQueries.Mutant(dir, "F43B3DA04765", null);

        await Assert.That(error).IsNull();
        await Assert.That(detail!.Diff).Contains("-        if (qty > 10)");
        await Assert.That(detail.Diff).Contains("+        if (qty >= 10)");
        await Assert.That(detail.Diff).Contains("     public static decimal Discount(decimal price, int qty)");
        await Assert.That(detail.Diff.Count(l => l.StartsWith(' '))).IsEqualTo(6);
        await Assert.That(detail.DiffNote).IsNull();
        // The flat list keeps its shape for existing clients; the groups are beside it.
        await Assert.That(detail.Tests.Single()).IsEqualTo(
            new ResultTest { Name = "Shop.Tests.PriceTests.Discount_returns_a_price", BaselineMs = 6.5 });
        var group = detail.TestGroups.Single();
        await Assert.That(group.Class).IsEqualTo("Shop.Tests.PriceTests");
        await Assert.That(group.Tests.Single().Name).IsEqualTo("Discount_returns_a_price");
        await Assert.That(group.Tests.Single().BaselineMs).IsEqualTo(6.5);
    }

    // Every test printed as `<suite>: <fully qualified name>` repeats one namespace over and over. Grouped by suite and class, each test is its short name, and a long list ends "N more".
    [Test]
    public async Task Covering_tests_are_grouped_by_suite_and_class_and_capped()
    {
        WriteSource();
        const string Unit = "Shop.Tests.Unit.PriceTests", Rules = "Shop.Tests.Unit.RuleTests";
        var names = Enumerable.Range(0, 30).Select(i => $"Unit: {Unit}.Discount({i})")
            .Prepend($"Unit: {Rules}.Bulk_rule").Append("Props: Shop.Props.DiscountProps.Never_negative").ToList();
        var results = new RunResults
        {
            Totals = new ResultTotals { Survived = 1 },
            Tests =
            [
                .. names.Select((n, i) => new ResultTest
                {
                    Name = n,
                    BaselineMs = i == 1 ? 0.4 : null,
                    Suite = n[..n.IndexOf(':')],
                    Class = TestSelection.ClassOfQualifiedName(n[(n.IndexOf(':') + 2)..]),
                }),
            ],
            Mutants = [Mutant() with { Tests = [.. Enumerable.Range(0, names.Count)], TestCount = names.Count }],
        };
        Run("20261101-000000-0000", RunPhase.Done, results);

        var detail = MutantQueries.Mutant(dir, "f43b3da04765", null).Detail!;
        await Assert.That(detail.TestGroups.Select(g => CoveringTests.Heading(g)))
            .IsEquivalentTo([$"Unit: {Rules}", $"Unit: {Unit}"]);
        await Assert.That(detail.TestGroups.Sum(g => g.Tests.Count)).IsEqualTo(MutantQueries.TestsShown);
        await Assert.That(detail.Tests.Select(t => t.Name)).IsEquivalentTo(names.Take(MutantQueries.TestsShown));
        using (var json = System.Text.Json.JsonDocument.Parse(
                   System.Text.Json.JsonSerializer.Serialize(detail, MutantQueriesJsonContext.Default.MutantDetail)))
        {
            var first = json.RootElement.GetProperty("tests")[0];
            await Assert.That(first.GetProperty("name").GetString()).IsEqualTo(names[0]);
            await Assert.That(first.TryGetProperty("class", out _)).IsFalse();
            await Assert.That(json.RootElement.GetProperty("testGroups").GetArrayLength()).IsEqualTo(2);
        }
        var lines = MutantQueries.Describe(detail).SkipWhile(l => !l.StartsWith("  covering tests")).ToList();
        await Assert.That(lines.Take(5)).IsEquivalentTo(
        [
            "  covering tests (32):",
            $"    Unit: {Rules}",
            "      Bulk_rule",
            $"    Unit: {Unit}",
            "      Discount(0)  (0.4 ms)",
        ]);
        await Assert.That(lines[^1]).IsEqualTo("    … 12 more");

        var item = RunQueries.Survivors(dir, null, time).Page!.Groups.Single(g => g.Name == RunQueries.Groups.Survived)
            .Items.Single();
        var survivorLines = RunQueries.Describe(RunQueries.Survivors(dir, null, time).Page!).ToList();
        await Assert.That(item.TestGroups!.Sum(g => g.Tests.Count)).IsEqualTo(5);
        await Assert.That(item.Tests!).IsEquivalentTo(names.Take(5));
        await Assert.That(survivorLines).Contains(
            "      tests: RuleTests (Unit): Bulk_rule; PriceTests (Unit): Discount(0), Discount(1), Discount(2), Discount(3) (+27 more)");
    }

    // A results.json from before tests carried suite and class: the suite is read back off "<suite>: <name>", so two
    // suites' same-named classes stay apart. And two classes with one bare name keep their namespaces.
    [Test]
    public async Task Legacy_names_and_colliding_bare_names_stay_apart()
    {
        WriteSource();
        string[] names =
        [
            "Unit: Shop.Tests.PriceTests.A", "Props: Shop.Tests.PriceTests.A",
            "Unit: North.PriceTests.B", "Unit: South.PriceTests.B",
        ];
        Run("20261101-000000-0000", RunPhase.Done, new RunResults
        {
            Totals = new ResultTotals { Survived = 1 },
            Tests = [.. names.Select(n => new ResultTest { Name = n })],
            Mutants = [Mutant() with { Tests = [0, 1, 2, 3], TestCount = 4 }],
        });

        var groups = MutantQueries.Mutant(dir, "f43b3da04765", null).Detail!.TestGroups;
        await Assert.That(groups.Select(g => (g.Suite!, g.Class!, g.Tests.Single().Name))).IsEquivalentTo(
        [
            ("Unit", "Shop.Tests.PriceTests", "A"), ("Props", "Shop.Tests.PriceTests", "A"),
            ("Unit", "North.PriceTests", "B"), ("Unit", "South.PriceTests", "B"),
        ]);
        await Assert.That(RunQueries.Describe(RunQueries.Survivors(dir, null, time).Page!).ToList()).Contains(
            "      tests: Shop.Tests.PriceTests (Unit): A; PriceTests (Props): A; North.PriceTests (Unit): B; "
            + "South.PriceTests (Unit): B");
    }

    [Test]
    public async Task A_mutant_whose_source_moved_shows_the_change_alone_and_says_so()
    {
        WriteSource(Source.Replace("qty > 10", "qty > 12"));
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant()));

        var (detail, _) = MutantQueries.Mutant(dir, "f43b3da04765", null);

        await Assert.That(detail!.DiffNote!).Contains("changed since the run");
        await Assert.That(detail.Diff).IsEquivalentTo(["@@ src/Prices.cs:7 @@", "-qty > 10", "+qty >= 10"]);
    }

    [Test]
    public async Task A_handle_no_run_has_or_that_isnt_one_is_refused_by_name()
    {
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant()));

        await Assert.That(MutantQueries.Mutant(dir, "000000000000", null).Error!).Contains("no run here has");
        await Assert.That(MutantQueries.Mutant(dir, "qty", null).Error!).Contains("isn't a mutant handle");
        await Assert.That((await MutantQueries.RecheckAsync(dir, [], null, time)).Error!).Contains("no handles");
        await Assert.That(
                (await MutantQueries.RecheckAsync(
                    dir,
                    ["f43b3da04765", "000000000000", "111111111111"],
                    null,
                    time)).Error!)
            .Contains("000000000000, 111111111111");
        await Assert.That((await MutantQueries.RecheckAsync(dir, ["nope"], null, time)).Error!).Contains(
            "not mutant handles: nope");
    }

    [Test]
    public async Task A_recheck_keeps_the_runs_setup_and_scope_but_narrows_its_files()
    {
        // --since and --filter stay, so the recheck scores only what the run did in those files; --files is replaced.
        await Assert.That(MutantQueries.WithoutScope(
                [
                    "run",
                    "--project",
                    "A.csproj",
                    "--since",
                    "main",
                    "--files",
                    "x.cs",
                    "--filter",
                    "Shop",
                    "--all",
                    "-w",
                    "4",
                    "--html",
                    "/elsewhere/report.html",
                    "--json=/elsewhere/report.json",
                    "--sarif",
                    "/elsewhere/mutation.sarif",
                    "--shared-output",
                    "true",
                    "--detach=true",
                    "--no-html"
                ]))
            .IsEquivalentTo([
                "run",
                "--project",
                "A.csproj",
                "--since",
                "main",
                "--filter",
                "Shop",
                "-w",
                "4",
                "--no-html"
            ]);
    }

    // NotInParallel: a reporter is the process's one RunReporter.Current.
    [Test, NotInParallel("run-reporter")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_recheck_leaves_the_reports_the_config_names_to_whole_runs(bool recheck)
    {
        Directory.CreateDirectory(Path.Combine(dir, ".mutato"));
        await File.WriteAllTextAsync(Path.Combine(dir, ".mutato", "config.json"),
            """{ "sarif-report": "r.sarif", "json-report": "r.json", "html-report": "r.html", "workers": 3 }""");
        var run = Run("20261102-000000-0000", RunPhase.Starting, null,
            recheck ? new RecheckTarget { OfRun = "20261101-000000-0000", Mutants = [] } : null);
        using var reporter = RunReporter.Start(run, time);

        var config = RunPlan.ReadConfig(null, dir, reporter, out _);

        string?[] reports = [config.SarifReport, config.JsonReport, config.HtmlReport];
        await Assert.That(reports.Count(r => r is not null)).IsEqualTo(recheck ? 0 : 3);
        await Assert.That(config.Workers).IsEqualTo(3);
    }

    [Test]
    public async Task A_rechecks_status_gives_each_handle_its_verdict_before_and_now()
    {
        var target = new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants =
            [
                new RecheckedMutant { Handle = "aaaaaaaaaaaa", Where = "src/Prices.cs:7", Was = "survived" },
                // Found somewhere else now: an identical mutant added above it in its member took over its handle.
                new RecheckedMutant { Handle = "bbbbbbbbbbbb", Where = "src/Prices.cs:4", Was = "survived" },
                new RecheckedMutant
                {
                    Handle = "cccccccccccc",
                    Where = "src/Prices.cs:9",
                    Was = "survived",
                    Span = new RecheckedSpan("src/Prices.cs", 9, 13, 9, 21, "qty < 99"),
                },
            ],
        };
        var running = Run("20261102-000000-0000", RunPhase.Scoring, null, target);
        await Assert.That(MutantQueries.RecheckItems(running, RunStore.Read(running)!)!.All(i => i.Now == "pending"))
            .IsTrue();

        var done = Run("20261103-000000-0000", RunPhase.Done,
            Results(Mutant("aaaaaaaaaaaa", "killed") with { KilledBy = 0 }, Mutant("bbbbbbbbbbbb")), target);
        var items = RunStatusView.Of(done, RunStore.Read(done)!, time).Recheck!;

        await Assert.That(items.Single(i => i.Handle == "aaaaaaaaaaaa").Now).IsEqualTo("killed");
        await Assert.That(items.Single(i => i.Handle == "aaaaaaaaaaaa").Note).Contains("Discount_returns_a_price");
        await Assert.That(items.Single(i => i.Handle == "bbbbbbbbbbbb").Now).IsEqualTo("survived");
        await Assert.That(items.Single(i => i.Handle == "cccccccccccc").Now).IsEqualTo("gone");
        await Assert.That(MutantQueries.RecheckSummary(done, RunStore.Read(done)!))
            .IsEqualTo("; recheck of 3: 1 now killed, 1 still survives, 1 gone (code changed)");
        // Where each one is now shows beside where it was, when the two differ.
        await Assert.That(items.Single(i => i.Handle == "cccccccccccc").NowWhere).IsNull();
        var text = RunCommands.Describe(
            RunStatusView.Of(done, RunStore.Read(done)!, time),
            dir,
            time.GetLocalNow()).ToList();
        await Assert.That(text.Single(l => l.Contains("aaaaaaaaaaaa"))).DoesNotContain("(now");
        await Assert.That(text.Single(l => l.Contains("bbbbbbbbbbbb"))).Contains(
            "src/Prices.cs:4 (now src/Prices.cs:7)");

        // A run that isn't a recheck says nothing of the kind.
        var plain = Run("20261104-000000-0000", RunPhase.Done, Results(Mutant()));
        await Assert.That(RunStatusView.Of(plain, RunStore.Read(plain)!, time).Recheck).IsNull();
        await Assert.That(MutantQueries.RecheckSummary(plain, RunStore.Read(plain)!)).IsEqualTo("");
    }

    [Test]
    public async Task Handles_from_two_runs_are_not_rechecked_as_one()
    {
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant("aaaaaaaaaaaa")));
        time.Advance(TimeSpan.FromSeconds(1));
        Run("20261102-000000-0000", RunPhase.Done, Results(Mutant("bbbbbbbbbbbb")));

        var (_, error) = await MutantQueries.RecheckAsync(dir, ["aaaaaaaaaaaa", "bbbbbbbbbbbb"], null, time);

        await Assert.That(error!).Contains("different runs");
    }

    [Test]
    public async Task A_handle_missing_from_the_recheck_with_its_code_unchanged_is_out_of_scope_not_gone()
    {
        WriteSource();
        var source = Run("20261101-000000-0000", RunPhase.Done, Results(Mutant("aaaaaaaaaaaa")));
        var m = Mutant("aaaaaaaaaaaa");
        var target = new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants =
            [
                new RecheckedMutant
                {
                    Handle = m.Handle,
                    Where = "src/Prices.cs:7",
                    Was = "survived",
                    Span = new RecheckedSpan(m.File, m.Line, m.Column, m.EndLine, m.EndColumn, m.Original,
                        Lines: File.ReadAllLines(Path.Combine(dir, m.File))[m.Line - 1]),
                },
            ],
        };
        var recheck = Run("20261102-000000-0000", RunPhase.Done, Results(), target);
        // The run the handle came from pruned since: the recheck kept the mutant's span itself.
        Directory.Delete(source, recursive: true);

        var item = MutantQueries.RecheckItems(recheck, RunStore.Read(recheck)!)!.Single();
        await Assert.That(item.Now).IsEqualTo("outOfScope");

        // Its own line rewritten since: that one is gone.
        WriteSource(Source.Replace("qty > 10", "qty > 12"));
        await Assert.That(MutantQueries.RecheckItems(recheck, RunStore.Read(recheck)!)!.Single().Now).IsEqualTo("gone");

        // So is one whose line changed outside its span: the handle's key reads the whole line.
        WriteSource(Source.Replace("if (qty > 10)", "if (qty > 10) // bulk"));
        await Assert.That(MutantQueries.RecheckItems(recheck, RunStore.Read(recheck)!)!.Single().Now).IsEqualTo("gone");

        // A recheck that kept no span can't tell, and says so rather than guess.
        var bare = Run("20261103-000000-0000", RunPhase.Done, Results(), target with
        {
            Mutants = [target.Mutants[0] with { Span = null }],
        });
        await Assert.That(MutantQueries.RecheckItems(bare, RunStore.Read(bare)!)!.Single().Now).IsEqualTo("unknown");
    }

    [Test]
    public async Task A_line_edited_beside_the_span_before_the_recheck_starts_reads_as_gone()
    {
        WriteSource();
        var line = File.ReadAllLines(Path.Combine(dir, "src", "Prices.cs"))[6];
        var m = Mutant("aaaaaaaaaaaa") with { Lines = RunResults.LinesHash(line) };
        await Assert.That(MutantQueries.SpanOf(dir, m)!.Lines).IsEqualTo(line);

        // Original is capped for display, so a long span's never matches the file: the lines' hash is what tells.
        var capped = m with { Original = "qty …" };
        var kept = MutantQueries.SpanOf(dir, capped)!;
        await Assert.That(kept.Lines).IsEqualTo(line);
        var longRecheck = Run("20261104-000000-0000", RunPhase.Done, Results(), new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants = [
                new RecheckedMutant { Handle = m.Handle, Where = "src/Prices.cs:7", Was = "survived", Span = kept }
            ],
        });
        await Assert.That(MutantQueries.RecheckItems(longRecheck, RunStore.Read(longRecheck)!)!.Single().Now)
            .IsEqualTo("outOfScope");
        await Assert.That(MutantQueries.Diff(dir, capped).Note).IsNull();

        // Edited before the recheck starts: the lines it would keep are not the ones the run saw.
        WriteSource(Source.Replace("if (qty > 10)", "if (qty > 10) // bulk"));
        var span = MutantQueries.SpanOf(dir, m);
        await Assert.That(span!.Lines).IsNull();
        var recheck = Run("20261102-000000-0000", RunPhase.Done, Results(), new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants = [
                new RecheckedMutant { Handle = m.Handle, Where = "src/Prices.cs:7", Was = "survived", Span = span }
            ],
        });
        await Assert.That(MutantQueries.RecheckItems(recheck, RunStore.Read(recheck)!)!.Single().Now).IsEqualTo("gone");

        // A run that recorded no lines gives no evidence either way: the handle reads as unknown, not gone.
        WriteSource();
        var none = MutantQueries.SpanOf(dir, m with { Lines = null });
        await Assert.That(none).IsNull();
        var unknown = Run("20261103-000000-0000", RunPhase.Done, Results(), new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants = [
                new RecheckedMutant { Handle = m.Handle, Where = "src/Prices.cs:7", Was = "survived", Span = none }
            ],
        });
        await Assert.That(MutantQueries.RecheckItems(unknown, RunStore.Read(unknown)!)!.Single().Now)
            .IsEqualTo("unknown");
    }

    [Test]
    public async Task An_ended_recheck_keeps_what_it_found_when_the_source_changes_after()
    {
        WriteSource();
        var m = Mutant("aaaaaaaaaaaa");
        var target = new RecheckTarget
        {
            OfRun = "20261101-000000-0000",
            Mutants =
            [
                new RecheckedMutant
                {
                    Handle = m.Handle,
                    Where = "src/Prices.cs:7",
                    Was = "survived",
                    Span = new RecheckedSpan(m.File, m.Line, m.Column, m.EndLine, m.EndColumn, m.Original,
                        Lines: File.ReadAllLines(Path.Combine(dir, m.File))[m.Line - 1]),
                },
            ],
        };
        var recheck = Run("20261102-000000-0000", RunPhase.Scoring, Results(), target);

        DetachedRun.Finish(recheck, 0, cancelRequested: false, time);
        WriteSource(Source.Replace("qty > 10", "qty > 12"));

        var status = RunStore.Read(recheck)!;
        await Assert.That(MutantQueries.RecheckItems(recheck, status)!.Single().Now).IsEqualTo("outOfScope");
        await Assert.That(status.Outcome!).Contains("1 out of scope");
    }

    [Test]
    public async Task A_mutants_text_carries_the_runs_trust_notes()
    {
        WriteSource();
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant()) with { Trust = ["2 warm workers recycled"] });

        var lines = MutantQueries.Describe(MutantQueries.Mutant(dir, "f43b3da04765", null).Detail!).ToList();

        await Assert.That(lines).Contains("  ! run: 2 warm workers recycled");
    }

    [Test]
    public async Task The_newest_run_with_the_handle_is_the_one_read()
    {
        WriteSource();
        Run("20261101-000000-0000", RunPhase.Done, Results(Mutant()));
        time.Advance(TimeSpan.FromSeconds(1));
        Run("20261102-000000-0000", RunPhase.Done, Results(Mutant(status: "killed")));

        await Assert.That(MutantQueries.Mutant(dir, "f43b3da04765", null).Detail!.Status).IsEqualTo("killed");
        await Assert.That(MutantQueries.Mutant(dir, "f43b3da04765", "20261101-000000-0000").Detail!.Status)
            .IsEqualTo("survived");
    }
}
