using System.Threading.Channels;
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
    private readonly Channel<Mutant> cold = Channel.CreateUnbounded<Mutant>();
    private readonly VerdictLedger ledger = new();
    private WarmSweep? sweep;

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

    /// <summary>Runs the warm sweep and asserts what it did.</summary>
    /// <param name="secondPass">The second unmutated pass, when it is still running as the sweep starts.</param>
    public async Task Reads(string expected, Task? secondPass = null)
    {
        await Sweep.RunAsync(Lanes, recheckPending: secondPass);
        await Says(expected);
    }

    /// <summary>Asserts what has been done so far, and how each mutant stands.</summary>
    public async Task Says(string expected) => await Assert.That(Story()).IsEqualTo(expected.ReplaceLineEndings("\n"));

    private string Story()
    {
        var toCold = new List<int>();
        while (cold.Reader.TryRead(out var m))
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
            _ when Sweep.SentToCold.TryGetValue(m.Id, out var why) => $"left to a cold run ({why})",
            _ when sentToCold > 0 => "left to a cold run",
            _ when Sweep.HeldForAlone.ContainsKey(m.Id) => "held, to be read alone",
            _ => $"unscored{path}",
        };
        return ending
            + (sentToCold > 1 ? $", queued {sentToCold} times" : "")
            + (verdict.Unconfirmed ? ", unconfirmed" : "")
            + (Sweep.SnapshotKills.ContainsKey(m.Id) ? ", to be read again alone" : "")
            + (Sweep.Unread.ContainsKey(m.Id) ? ", to be read again next run" : "");
    }

    private WarmSweep Build()
    {
        IReadOnlySet<int> Those(Func<SimulatedMutant, bool> which) => suite
            .Mutants
            .Where(which)
            .Select(m => m.Id)
            .ToHashSet();

        var killedBefore = suite.Mutants.Where(m => m.KilledLastRunBy is not null).ToList();
        return new WarmSweep(suite, new CapturingUi(), Coverage(), [.. suite.Mutants.Select(m => m.Mutant)],
            timeoutSec: 10, suiteWallMs: suite.Tests.Sum(t => t.Ms), stop.Token, ledger,
            confirmCold: (Those(m => m.WarmFirst || m.TypeInitFirst), cold.Writer),
            rereadKills: Those(m => m.OffFlow),
            knownKillers: killedBefore.ToDictionary(m => m.Id, m => new[] { m.KilledLastRunBy! }),
            trustedKills: Those(m => m.KilledLastRunBy is not null && (m.WarmFirst || m.OffFlow)),
            survivedLastRun: Those(m => m.SurvivedLastRun),
            replayTrusted: Those(m => m.KilledLastRunBy is not null),
            killedLastRun: Those(m => m.KilledLastRunBy is not null && !m.WarmFirst && !m.TypeInitFirst),
            typeInitFirst: Those(m => m.TypeInitFirst),
            narrowed: suite.Mutants.Where(m => m.OnlyNewTests is not null).ToDictionary(m => m.Id, m => m.OnlyNewTests!),
            awaitRecheck: Those(m => m.WaitsForSecondPass))
        {
            SharedFailuresOn = ChecksRepeatedFailures,
            FirstTouchLeftWarm = Those(m => m.FirstTouchLeftWarm),
            LaneCeilingBytes = (long)LaneMb << 20,
        };
    }

    private CoverageData Coverage() => new(
        suite.Mutants.ToDictionary(m => m.Id,
            m => suite.Tests.Where(t => t.Covered.Contains(m)).Select(t => t.Name).ToArray()),
        suite.Tests.ToDictionary(t => t.Name, t => t.Ms),
        [])
    {
        OffFlow = [.. suite.Mutants.Where(m => m.OffFlow).Select(m => m.Id)],
        Skipped = suite.Tests.Where(t => t.SkippedInBaseline).Select(t => t.Name).ToHashSet(),
    };
}
