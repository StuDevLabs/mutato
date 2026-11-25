using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The sweep's time left, replayed over whole sweeps (#610). A run's heavy head says nothing of what its light tail
/// costs: on NodaTime the tail pays a clean replay and often a fresh worker per mutant that no prediction counts,
/// and the projection from predicted cost read "&lt;1m left" with half the mutants queued. Each replay feeds
/// <see cref="SweepEta"/> a whole sweep's finishes and checks every reading against the time the sweep actually had
/// left: a firm one within <see cref="Factor"/>× of it either way, and one that isn't firm never a confident time
/// and never far over it (beside the queue it reads as the prediction's, not a promise).
/// </summary>
public class SweepEtaReplayTests
{
    private const double Factor = 4;

    /// <summary>A scoped NodaTime sweep (Duration, LocalTime, Period, GregorianYearMonthDayCalculator, ValueCursor,
    /// FormatHelper; 1,444 warm mutants, 4 lanes), from its MUTATO_TRACE: per 30 s of the sweep, the warm mutants
    /// that finished and their mean predicted cost. The warm phase ended at 1,643.6 s. 95% of the predicted work was
    /// done by 930 s, with 1,170 mutants still queued and 12 minutes to go: the old projection said "&lt;1m" from
    /// 880 s on.</summary>
    private static readonly (int EndS, int Finished, double PredictedMs)[] ScopedNodaTime =
    [
        (60, 6, 25079), (90, 4, 25077), (120, 5, 25075), (150, 4, 24367), (180, 2, 24131), (210, 6, 24051),
        (240, 6, 23622), (270, 7, 22669), (300, 3, 22513), (330, 10, 22513), (360, 4, 22476), (390, 4, 22423),
        (420, 4, 22295), (450, 9, 22024), (480, 8, 22021), (510, 8, 21987), (540, 9, 21260), (570, 17, 21073),
        (600, 10, 20138), (630, 11, 18420), (660, 7, 18183), (690, 9, 18105), (720, 20, 17846), (750, 15, 17377),
        (780, 21, 16951), (810, 11, 13362), (840, 12, 8651), (870, 16, 6521), (900, 13, 3616), (930, 8, 3077),
        (960, 6, 3170), (990, 8, 3022), (1020, 13, 1947), (1050, 8, 1372), (1080, 32, 1345), (1110, 8, 1322),
        (1140, 11, 1315), (1170, 10, 1275), (1200, 6, 1169), (1230, 16, 978), (1260, 28, 621), (1290, 24, 362),
        (1320, 188, 18), (1350, 313, 15), (1380, 117, 12), (1410, 59, 37), (1440, 52, 44), (1470, 54, 6),
        (1500, 93, 17), (1530, 19, 60), (1560, 10, 6), (1590, 78, 58), (1620, 12, 354), (1643, 10, 318),
    ];

    private sealed record Finish(double AtMs, int Lane, int Id);

    /// <summary>The recorded sweep as finishes: each 30 s chunk's mutants evenly spaced through it, the lanes in
    /// turn.</summary>
    private static (Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) FromChunks(
        (int EndS, int Finished, double PredictedMs)[] chunks, int lanes)
    {
        var predicted = new Dictionary<int, double>();
        var finishes = new List<Finish>();
        double fromMs = 0;
        foreach (var (endS, count, predictedMs) in chunks)
        {
            var toMs = endS * 1000.0;
            for (var k = 1; k <= count; k++)
            {
                var id = predicted.Count;
                predicted[id] = predictedMs;
                finishes.Add(new Finish(fromMs + (toMs - fromMs) * k / count, id % lanes, id));
            }

            fromMs = toMs;
        }

        return (predicted, finishes, fromMs);
    }

    /// <summary>A sweep run lane by lane: each lane takes the next mutant off a longest-first queue as it frees up,
    /// and spends <paramref name="laneMs"/> of it on it.</summary>
    private static (Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) Simulate(
        double[] predictedMs, Func<double, double> laneMs, int lanes, double startMs = 5_000)
    {
        var predicted = predictedMs
            .OrderByDescending(p => p)
            .Select((p, id) => (p, id))
            .ToDictionary(x => x.id, x => x.p);
        var free = new PriorityQueue<int, double>();
        for (var lane = 0; lane < lanes; lane++)
        {
            free.Enqueue(lane, startMs);
        }

        var finishes = new List<Finish>();
        foreach (var (id, p) in predicted)
        {
            free.TryDequeue(out var lane, out var at);
            var done = at + laneMs(p);
            finishes.Add(new Finish(done, lane, id));
            free.Enqueue(lane, done);
        }

        finishes.Sort((a, b) => a.AtMs.CompareTo(b.AtMs));
        return (predicted, finishes, finishes[^1].AtMs);
    }

    private sealed record Check(double AtMs, double TrueMs, SweepEta.Reading Reading, int WarmLeft);

    /// <summary>Every 5 s of the sweep while a twentieth of its warm mutants are still queued (past that, the drain's
    /// last few runs are the whole story) and over a minute is left: the reading against the time actually left.
    /// From 15% of the way in: before that the lanes' start-up, and the work of the first wide mutants still in
    /// flight, weigh on the rate and read high, as they always have (#573); that is not what this is about.</summary>
    private static List<Check> Replay((Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) sweep)
    {
        var (predicted, finishes, endMs) = sweep;
        var eta = new SweepEta(predicted, coldCount: 0, coldRunMs: 0, coldSlots: 1);
        var checks = new List<Check>();
        var next = 0;
        for (var now = 5_000.0; now < endMs; now += 5_000)
        {
            while (next < finishes.Count && finishes[next].AtMs <= now)
            {
                eta.WarmFinished(finishes[next].Id, finishes[next].Lane, finishes[next].AtMs);
                next++;
            }

            var warmLeft = finishes.Count - next;
            if (eta.Read(now) is { } reading && now >= 0.15 * endMs && warmLeft >= finishes.Count / 20
                && endMs - now > 60_000)
            {
                checks.Add(new Check(now, endMs - now, reading, warmLeft));
            }
        }

        return checks;
    }

    private static string Show(Check c) =>
        $"at {c.AtMs / 1000:F0}s ({c.WarmLeft} queued): read {c.Reading.Left.TotalSeconds:F0}s "
        + $"{(c.Reading.Firm ? "firm" : "prediction")}, {c.TrueMs / 1000:F0}s left";

    private static async Task AssertSane(List<Check> checks)
    {
        await Assert.That(checks.Count).IsGreaterThan(20);
        foreach (var c in checks)
        {
            var ratio = c.Reading.Left.TotalMilliseconds / c.TrueMs;
            if (c.Reading.Firm)
            {
                await Assert.That(ratio).IsBetween(1 / Factor, Factor).Because(Show(c));
            }
            else
            {
                // The prediction's, shown beside the queue: it may fall short, but must not overstate by much.
                await Assert.That(ratio).IsLessThanOrEqualTo(2).Because(Show(c));
                await Assert.That(c.Reading.Queued).IsEqualTo(c.WarmLeft).Because(Show(c));
            }
        }
    }

    [Test]
    public async Task A_recorded_NodaTime_sweep_never_reads_a_firm_time_far_from_the_truth()
    {
        var checks = Replay(FromChunks(ScopedNodaTime, lanes: 4));
        await AssertSane(checks);

        // The issue's moment: past 95% of the predicted work, over a thousand mutants and twelve minutes to go.
        var at930 = checks.Single(c => c.AtMs == 930_000);
        await Assert.That(at930.WarmLeft).IsGreaterThan(1_000);
        await Assert.That(at930.Reading.Firm).IsFalse();
        await Assert.That(SweepEta.Describe(at930.Reading)).StartsWith($"{at930.WarmLeft} queued");
    }

    [Test]
    [Arguments(3_000, 8)]
    [Arguments(1_000, 8)]
    [Arguments(8_000, 8)]
    [Arguments(3_000, 4)]
    [Arguments(3_000, 16)]
    public async Task A_tail_that_pays_a_fixed_cost_per_mutant_is_never_read_as_nearly_done(int tailMs, int lanes)
    {
        // NodaTime's shape: a heavy head that costs what it was predicted to, then thousands of mutants predicted at
        // milliseconds that each pay ~3 s of lane time (a replay, often a fresh worker) the prediction never saw.
        var predicted = Enumerable.Repeat(20_000.0, 300)
            .Concat(Enumerable.Range(0, 300).Select(i => 2_000.0 - 5 * i))
            .Concat(Enumerable.Repeat(10.0, 4_000)).ToArray();
        var checks = Replay(Simulate(predicted, p => p < 100 ? tailMs : 0.8 * p + 1_000, lanes));
        await AssertSane(checks);

        // Half the mutants queued: the projection from predicted cost alone says under a minute.
        var half = checks.First(c => c.WarmLeft <= predicted.Length / 2);
        await Assert.That(half.TrueMs).IsGreaterThan(2_000.0 * tailMs / lanes);
        await Assert.That(half.Reading.Firm && half.Reading.Left.TotalMinutes < 1).IsFalse();
    }

    [Test]
    [Arguments(8)]
    [Arguments(4)]
    [Arguments(16)]
    public async Task A_tail_that_costs_what_it_was_predicted_to_keeps_its_estimate(int lanes)
    {
        // Markdig's shape, where the projection was right all along: costs track the prediction to the end. Firm or
        // not, the number itself stays close.
        var predicted = Enumerable.Range(0, 12_000).Select(i => 40_000.0 / (1 + i / 20.0)).ToArray();
        var checks = Replay(Simulate(predicted, p => 0.6 * p + 20, lanes));
        await AssertSane(checks);
        foreach (var c in checks)
        {
            await Assert.That(c.Reading.Left.TotalMilliseconds / c.TrueMs).IsBetween(0.5, 2.0).Because(Show(c));
        }
    }
}
