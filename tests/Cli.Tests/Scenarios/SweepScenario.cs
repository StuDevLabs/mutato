using Mutato;
using Mutato.Cli;

namespace Cli.Tests.Scenarios;

/// <summary>
/// A sweep over a simulated suite. A scenario says what each test does in which situation, runs the real sweep, and
/// reads back one text: a line per run, then how each mutant ended and which path decided it.
/// <code>
/// var s = new SweepScenario();
/// var guard = s.Mutant("Guard");
/// s.Test("Rejects_null").Covers(guard).Fails(when: run =&gt; run.Is(guard));
///
/// await s.Reads("""
///     worker 1: Guard → Rejects_null failed
///     worker 1: no mutant → Rejects_null passed
///     Guard: killed by Rejects_null (warm lane)
///     """);
/// </code>
/// Mutants are read in the order they are made, unless a rule of the sweep's says otherwise.
/// </summary>
internal sealed class SweepScenario
{
    private readonly SimulatedSuite suite = new();
    private readonly CancellationTokenSource stop = new();
    private readonly VerdictLedger ledger = new();
    private WarmSweep? sweep;
    private SweptSuite swept = null!;
    private SweepPriors priors = SweepPriors.None;

    /// <summary>How many lanes the sweep has. With more than one, a hang may be a neighbour's doing.</summary>
    public int Lanes = 1;

    /// <summary>A failure repeated word for word for another mutant is checked, as on the hosts it runs on.</summary>
    public bool ChecksRepeatedFailures;

    /// <summary>What a lane may hold after a mutant before its worker is replaced; 0 for no limit.</summary>
    public int LaneMb;

    public SimulatedSuite Suite => suite;

    /// <summary>The sweep under test, for what a scenario does to it as it runs.</summary>
    public WarmSweep Sweep => sweep ??= Build();

    public SimulatedMutant Mutant(string name, string file = "Code.cs")
    {
        var id = suite.Mutants.Count + 1;
        var mutant = new SimulatedMutant(name, new Mutant
        {
            Id = id,
            DeclaringType = "Type",
            MethodName = name,
            Operator = "Arithmetic",
            Symbol = "+ -> -",
            Source = new SourceInfo(file, id, 1, id, 2, "x + 1"),
        });
        suite.Add(mutant);
        return mutant;
    }

    public SimulatedTest Test(string name, double ms = 10)
    {
        var test = new SimulatedTest(name) { Ms = ms };
        suite.Add(test);
        return test;
    }

    /// <summary>The run is stopped (Ctrl-C) as soon as a run in which <paramref name="when"/> held is over.</summary>
    public void IsStoppedAfter(Func<Situation, bool> when) => suite.AfterRun(when, stop.Cancel);

    public void Stop() => stop.Cancel();

    public MutantStatus StatusOf(SimulatedMutant m) => ledger.StatusOf(m.Id);

    /// <summary>Runs the warm sweep and asserts what it did.</summary>
    /// <param name="secondPass">The second unmutated pass, when it is still running as the sweep starts.</param>
    public async Task Reads(string expected, Task? secondPass = null)
    {
        await Sweep.RunAsync(Lanes, recheckPending: secondPass);
        await Says(expected);
    }

    /// <summary>Runs the warm sweep, the cold runs it left and those routed there from the start, and the passes after
    /// them, and asserts what they did.</summary>
    public async Task ReadsToTheEnd(string expected)
    {
        await Sweep.RunAsync(Lanes);
        var toCold = suite.Mutants.Where(m => m.Cold).Select(m => m.Mutant).ToList();
        while (Sweep.Cold.Queue.TryRead(out var m))
        {
            toCold.Add(m);
        }

        await Rechecks.AfterSweepAsync(Sweep, swept, new AfterSweep
        {
            Warm = [.. suite.Mutants.Where(m => !m.Cold).Select(m => m.Mutant)],
            Cold = [.. suite.Mutants.Where(m => m.Cold).Select(m => m.Mutant)],
            Priors = priors,
            ColdOutcome = await RunColdAsync(toCold, 1, _ => "cold run"),
            ColdBudget = ColdBudget.For(swept.WallMs),
            RunCold = RunColdAsync,
            Lanes = Lanes,
            ColdSlots = 1,
            FreshSlots = 1,
            Route = _ => "cold run",
            Eta = new SweepEta(Sweep.PredictedCosts(), toCold.Count, 0, 1, suite.Clock),
            RunSoFar = () => TimeSpan.Zero,
        }, run: null);
        await Says(expected);
    }

    private async Task<ColdPhaseOutcome> RunColdAsync(
        IReadOnlyList<Mutant> mutants,
        int slots,
        Func<Mutant, string> route)
    {
        var outcome = new ColdPhaseOutcome();
        foreach (var m in mutants)
        {
            var r = await suite.RunColdAsync(suite.Mutants.Single(x => x.Id == m.Id));
            outcome.Ran[m.Id] = true;
            ledger.Record(m.Id, r is { Failed: 0 } ? MutantStatus.Survived : MutantStatus.Killed, killedBy: r?.KilledBy,
                reason: $"{route(m)}: {r?.Detail}");
            if (r is { Collision: { } file, KilledBy: { } by })
            {
                outcome.CollisionKills.Add(new CollisionKill(m, [(by, file)], SuiteFinished: false));
            }
        }

        return outcome;
    }

    /// <summary>Asserts what has been done so far, and how each mutant stands.</summary>
    public async Task Says(string expected) => await Assert.That(Story()).IsEqualTo(expected.ReplaceLineEndings("\n"));

    private string Story()
    {
        var toCold = new List<int>();
        while (Sweep.Cold.Queue.TryRead(out var m))
        {
            toCold.Add(m.Id);
        }

        return string.Join("\n",
            suite.Transcript.Concat(suite.Mutants.Select(m => $"{m.Name}: {Ending(m, toCold.Count(id => id == m.Id))}")));
    }

    private string Ending(SimulatedMutant m, int sentToCold)
    {
        var verdict = ledger[m.Id];
        var path = verdict.Reason is { } reason ? $" ({reason[..reason.IndexOf(": ", StringComparison.Ordinal)]})" : "";
        var ending = verdict.Status switch
        {
            MutantStatus.Killed when verdict.InferredReason is { } inferred => $"killed, {inferred}{path}",
            MutantStatus.Killed => $"killed by {verdict.KilledBy ?? "no named test"}{path}",
            MutantStatus.Survived => $"survived{path}",
            _ when Sweep.Cold.SentFor(m.Id) is { } why => $"left to a cold run ({why})",
            _ when sentToCold > 0 => "left to a cold run",
            _ when verdict.Reason is not null => $"unscored{path}",
            _ when Sweep.Doubts.HeldForAlone.ContainsKey(m.Id) => "held, to be read alone",
            _ => "unscored",
        };
        return ending
            + (sentToCold > 1 ? $", queued {sentToCold} times" : "")
            + (verdict.Unconfirmed ? ", unconfirmed" : "")
            + (Sweep.Doubts.CollisionKills.ContainsKey(m.Id) ? ", to be read again alone" : "")
            + (Sweep.Doubts.Unread.ContainsKey(m.Id) ? ", to be read again next run" : "");
    }

    private WarmSweep Build()
    {
        IReadOnlySet<int> Those(Func<SimulatedMutant, bool> which) => suite
            .Mutants
            .Where(which)
            .Select(m => m.Id)
            .ToHashSet();

        var history = suite.Mutants.Where(m => m.KilledLastRunBy is not null).ToList();
        priors = new SweepPriors
        {
            WarmFirst = Those(m => m.WarmFirst || m.TypeInitFirst),
            TypeInitFirst = Those(m => m.TypeInitFirst),
            OffFlow = OffFlow(),
            KnownKillers = history.ToDictionary(m => m.Id, m => new[] { m.KilledLastRunBy! }),
            KillsSeenBefore = Those(m => m.KilledLastRunBy is not null),
            SurvivedLastRun = Those(m => m.SurvivedLastRun),
            KilledLastRun = Those(m => m.KilledLastRunBy is not null && !m.WarmFirst && !m.TypeInitFirst),
            Narrowed = suite
                .Mutants
                .Where(m => m.OnlyNewTests is not null)
                .ToDictionary(m => m.Id, m => m.OnlyNewTests!),
            AwaitSecondPass = Those(m => m.WaitsForSecondPass),
        };
        swept = new SweptSuite(suite, new CapturingUi(), Coverage(), TimeoutSec: 10, WallMs: suite.Tests.Sum(t => t.Ms),
            ledger, stop.Token);
        return new WarmSweep(swept, [.. suite.Mutants.Where(m => !m.Reused && !m.Cold).Select(m => m.Mutant)],
            SweepKind.Scoring, priors, fileSiblings: [.. suite.Mutants.Where(m => !m.Cold).Select(m => m.Mutant)])
        {
            SharedFailuresOn = ChecksRepeatedFailures,
            FirstTouchLeftWarm = Those(m => m.FirstTouchLeftWarm),
            LaneCeilingBytes = (long)LaneMb << 20,
        };
    }

    private Dictionary<int, string[]> OffFlow() => suite
        .Mutants
        .Where(m => m.OffFlow)
        .ToDictionary(m => m.Id,
            m => suite.Tests.Where(t => t.Covered.Contains(m)).Select(t => t.Name).Except(m.OnFlowToo).ToArray());

    private CoverageData Coverage() => new(
        suite.Mutants.ToDictionary(m => m.Id,
            m => suite
                .Tests
                .Where(t => t.Covered.Contains(m))
                .Select(t => t.Name)
                .Concat(m.WarmFirst ? [CoverageMap.Sentinel] : [])
                .ToArray()),
        suite.Tests.ToDictionary(t => t.Name, t => t.Ms),
        [])
    {
        OffFlow = OffFlow(),
        Skipped = suite.Tests.Where(t => t.SkippedInBaseline).Select(t => t.Name).ToHashSet(),
    };
}
