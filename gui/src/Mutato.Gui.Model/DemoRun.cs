namespace Mutato.Gui.Model;

/// <summary>
/// A synthetic run, as feed lines: build, catalog, coverage pass, then eight warm lanes and two cold slots working
/// through the mutants with plausible timings and verdicts. It exists to stress the map and to show the window without
/// running mutato; nothing in it is a real verdict.
/// </summary>
public static class DemoRun
{
    private const int Lanes = 8;
    private const int ColdSlots = 2;

    private static readonly string[] Dirs =
    [
        "", "Retry/", "CircuitBreaker/", "CircuitBreaker/Health/", "Hedging/", "Hedging/Controller/", "Timeout/",
        "Fallback/", "Registry/", "Telemetry/", "Utils/", "Utils/Pipeline/", "Simmy/",
    ];

    private static readonly string[] Stems =
    [
        "Strategy", "Controller", "Options", "Helper", "Context", "Pool", "Metrics", "Registry", "Pipeline",
        "Generator", "Arguments", "Validator", "Builder", "Component", "Telemetry",
    ];

    private static readonly string[] Prefixes =
    [
        "Retry", "Circuit", "Hedging", "Timeout", "Fallback", "Resilience", "Outcome", "Execution", "Rolling",
        "Chaos", "Rate", "Health",
    ];

    private static readonly Template[] Templates =
    [
        new("if (count > 0)", ">", "Relational", ">="),
        new("return value && other;", "&&", "Logical", "||"),
        new("_total += delta;", "+=", "Assignment", "-="),
        new("Guard.NotNull(options);", "Guard.NotNull(options);", "Statement", ""),
        new("var ok = !_disposed;", "!_disposed", "Negation", "_disposed"),
        new("return true;", "true", "Boolean", "false"),
        new("_index++;", "++", "Increment", "--"),
        new("var name = string.Empty;", "string.Empty", "String", "\"Stryker was here!\""),
        new("if (state == CircuitState.Open)", "==", "Equality", "!="),
        new("var ratio = failures / (double)total;", "/", "Arithmetic", "*"),
        new("return attempts >= MaxAttempts;", ">=", "Relational", ">"),
        new("return x ?? DefaultValue;", "x ?? DefaultValue", "Null coalescing", "x"),
    ];

    private static readonly string[] Tests =
    [
        "Execute_EnsureOutcome", "ShouldRespectCancellation", "Ctor_Ok", "Dispose_Twice_Ok", "OnHalfOpen_Called",
        "Validate_Throws", "GetOrAdd_Ok", "MaxAttempts_Respected",
    ];

    /// <summary>A line of code, the part of it a mutant changes, its operator and the replacement.</summary>
    private sealed record Template(string Code, string Find, string Op, string Replacement);

    private sealed record Planned(long Id, string Class, MutantStatus Status, bool IsCold);

    /// <summary>The same numbers on every run, so two looks at a demo show the same one.</summary>
    private sealed class Dice
    {
        private ulong _state = 0x5eed_1234_abcd;

        public double Roll()
        {
            _state = unchecked((_state * 6364136223846793005) + 1442695040888963407);
            return (_state >> 11) / (double)(1UL << 53);
        }

        public int Below(int count) => (int)(Roll() * count) % Math.Max(count, 1);

        public T Pick<T>(T[] from) => from[Below(from.Length)];
    }

    /// <summary>The whole run for <paramref name="count"/> mutants, in time order.</summary>
    public static IReadOnlyList<FeedLine> Lines(int count)
    {
        var dice = new Dice();
        var feed = new List<FeedLine>();
        AddSetup(feed, count);
        var planned = AddCatalog(feed, dice, count);
        AddCoverage(feed, planned);
        var end = AddSweep(feed, dice, planned);
        AddReport(feed, planned, end);
        return [.. feed.OrderBy(static l => l.Ms)];
    }

    private static PhaseEvent Phase(string name, PhaseState state, string? detail = null) =>
        new(state, detail) { Name = name };

    private static void AddSetup(List<FeedLine> feed, int count)
    {
        feed.Add(new(0, new HelloEvent(1, "demo", $"demo run · {count} mutants", Lanes, ColdSlots)));
        feed.Add(new(5, Phase("build", PhaseState.Start)));
        string[] projects = ["Polly.Core", "Polly.Testing", "Polly.Core.Tests"];
        for (var done = 0; done <= 7; done++)
        {
            feed.Add(new(200 + (done * 380), new BuildEvent(done, 7, projects[done % 3])));
        }
        feed.Add(new(3000, Phase("build", PhaseState.Done, "7 projects · 3.0s")));
        feed.Add(new(3010, Phase("host", PhaseState.Done, "MTP · xunit v3")));
    }

    private static List<Planned> AddCatalog(List<FeedLine> feed, Dice dice, int count)
    {
        var files = new List<FileEntry>();
        var mutants = new List<MutantEntry>();
        var planned = new List<Planned>();
        while (mutants.Count < count)
        {
            var inFile = Math.Min(3 + dice.Below(58), count - mutants.Count);
            var dir = dice.Pick(Dirs);
            // Past the first files the names would repeat, so they take a number.
            var name = $"{dice.Pick(Prefixes)}{dice.Pick(Stems)}{(files.Count >= 60 ? files.Count : "")}";
            List<string> lines =
            [
                $"namespace {$"Polly.{dir.Replace('/', '.')}".TrimEnd('.')};", "", $"internal sealed class {name}", "{",
            ];
            for (var i = 0; i < inFile; i++)
            {
                if (i % 4 == 0)
                {
                    if (i > 0)
                    {
                        lines.AddRange(["    }", ""]);
                    }
                    lines.AddRange([
                        $"    public bool Member{(i / 4) + 1}(int count, bool value, bool other)",
                        "    {"
                    ]);
                }
                var template = dice.Pick(Templates);
                lines.Add($"        {template.Code}");
                var column = 9 + template.Code.IndexOf(template.Find, StringComparison.Ordinal);
                var status = dice.Roll() switch
                {
                    < 0.70 => MutantStatus.Killed,
                    < 0.85 => MutantStatus.Survived,
                    < 0.90 => MutantStatus.Timeout,
                    < 0.97 => MutantStatus.NoCoverage,
                    _ => MutantStatus.CompileError,
                };
                var isCold = dice.Roll() < 0.03 && status != MutantStatus.NoCoverage;
                var id = 1000 + mutants.Count;
                mutants.Add(new MutantEntry(
                    files.Count, new SourceSpan(lines.Count, column, lines.Count, column + template.Find.Length),
                    template.Op, $"{template.Find}  ->  {template.Replacement}", template.Replacement,
                    isCold ? Route.Cold : Route.Warm)
                {
                    Id = id,
                });
                planned.Add(new Planned(id, name, status, isCold));
            }
            lines.AddRange(["    }", "}", ""]);
            files.Add(new FileEntry("csharp", string.Join('\n', lines)) { Path = $"src/Polly.Core/{dir}{name}.cs" });
        }
        feed.Add(new(3200, new CatalogEvent("/demo", files, mutants)));
        feed.Add(new(3201, Phase("mutants", PhaseState.Done, $"{count} mutants")));
        return planned;
    }

    private static void AddCoverage(List<FeedLine> feed, List<Planned> planned)
    {
        feed.Add(new(3300, Phase("coverage", PhaseState.Start)));
        for (var step = 0; step <= 20; step++)
        {
            feed.Add(new(3300 + (step * 100), new CoverageEvent(step * 60, 1200)));
        }
        feed.Add(new(5300, new CoveredEvent(
            [.. planned.Where(static p => p.Status == MutantStatus.NoCoverage).Select(static p => p.Id)],
            planned.Where(static p => p.Status != MutantStatus.NoCoverage)
                .ToDictionary(static p => $"{p.Id}", static p => 1 + (int)(p.Id % 23)))));
        feed.Add(new(5300, new BaselineEvent(Green: true, Passed: 1200, Failed: 0, Cases: 1200)));
        feed.Add(new(5301, Phase("coverage", PhaseState.Done, "1,200 tests · 2.0s")));
        feed.Add(new(5310, Phase("recheck", PhaseState.Start)));
        feed.Add(new(5900, Phase("recheck", PhaseState.Done, "clean")));
    }

    /// <summary>Lanes take the warm queue in shuffled order, and cold slots the cold mutants. Returns when it ends.
    /// </summary>
    private static double AddSweep(List<FeedLine> feed, Dice dice, List<Planned> planned)
    {
        const double start = 6000;
        List<Planned> warm = [.. planned.Where(static p => !p.IsCold && p.Status != MutantStatus.NoCoverage)];
        for (var i = warm.Count - 1; i > 0; i--)
        {
            var j = dice.Below(i + 1);
            (warm[i], warm[j]) = (warm[j], warm[i]);
        }
        List<Planned> cold = [.. planned.Where(static p => p.IsCold)];
        feed.Add(new(start, Phase("sweep", PhaseState.Start, $"{Lanes} warm · {ColdSlots} cold")));
        feed.Add(new(start, new SweepEvent(warm.Count, planned.Count - warm.Count - cold.Count, cold.Count, 60_000)));

        var end = start;
        var laneFree = Enumerable.Repeat(start, Lanes).ToArray();
        foreach (var mutant in warm)
        {
            var lane = Array.IndexOf(laneFree, laneFree.Min());
            var from = laneFree[lane];
            var to = from + mutant.Status switch
            {
                MutantStatus.Timeout => 1400 + (dice.Roll() * 600),
                MutantStatus.Survived => 250 + (dice.Roll() * 900),
                _ => 60 + (dice.Roll() * 450),
            };
            var isHard = mutant.Status == MutantStatus.Timeout && dice.Roll() < 0.3;
            feed.Add(new(from, new WarmEvent { Lane = (uint)lane, Id = mutant.Id, State = WarmState.Start }));
            feed.Add(new(to, new WarmEvent(mutant.Status, mutant.Status == MutantStatus.Timeout && !isHard, isHard)
            {
                Lane = (uint)lane,
                Id = mutant.Id,
                State = WarmState.Done,
            }));
            laneFree[lane] = to + 5;
            if (isHard)
            {
                feed.Add(new(to + 1, new RespawnEvent { Lane = (uint)lane }));
                feed.Add(new(to + 1, new NoteEvent(
                    $"  lane {lane + 1}: hard kill on #{mutant.Id} ({mutant.Class}) — respawning worker", Warn: true)));
                laneFree[lane] += 900;
            }
            end = Math.Max(end, laneFree[lane]);
        }

        var slotFree = Enumerable.Repeat(start + 1500, ColdSlots).ToArray();
        foreach (var mutant in cold)
        {
            var slot = Array.IndexOf(slotFree, slotFree.Min());
            var from = slotFree[slot];
            var to = from + 1800 + (dice.Roll() * 1800);
            feed.Add(new(from, new ColdEvent { Id = mutant.Id, State = ColdState.Start }));
            feed.Add(new(from + 400, new ColdEvent { Id = mutant.Id, State = ColdState.Suite }));
            feed.Add(new(to, new ColdEvent(mutant.Status) { Id = mutant.Id, State = ColdState.Done }));
            slotFree[slot] = to + 10;
            end = Math.Max(end, slotFree[slot]);
        }

        for (var at = start + 1000; at < end; at += 1000)
        {
            feed.Add(new(at, new EtaEvent { LeftMs = end - at }));
        }
        feed.Add(new(end, Phase("sweep", PhaseState.Done)));
        return end;
    }

    private static void AddReport(List<FeedLine> feed, List<Planned> planned, double end)
    {
        feed.Add(new(end + 10, Phase("report", PhaseState.Done, "html report written")));
        feed.Add(new(end + 20, new VerdictsEvent([.. planned.Select(static p => p.Status == MutantStatus.Killed
            ? new VerdictEntry(
                $"{p.Class}Tests.{Tests[p.Id % Tests.Length]}",
                "Assert.Equal() Failure: Values differ\nExpected: 3\nActual:   2")
            { Id = p.Id, Status = p.Status }
            : new VerdictEntry { Id = p.Id, Status = p.Status })])));

        int Count(MutantStatus status) => planned.Count(p => p.Status == status);

        var (killed, timeout) = (Count(MutantStatus.Killed), Count(MutantStatus.Timeout));
        var (survived, noCoverage) = (Count(MutantStatus.Survived), Count(MutantStatus.NoCoverage));
        var scored = Math.Max(1, killed + timeout + survived + noCoverage);
        feed.Add(new(end + 21, new SummaryEvent(
            (killed + timeout) * 100.0 / scored, killed + timeout, survived, timeout, noCoverage,
            Count(MutantStatus.CompileError))));
        feed.Add(new(end + 22, new NoteEvent($"mutato: {planned.Count} mutants scored")));
        feed.Add(new(end + 30, new EndEvent(0)));
    }
}
