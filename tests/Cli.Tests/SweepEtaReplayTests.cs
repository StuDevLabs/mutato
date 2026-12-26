using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The sweep's time left, replayed over whole sweeps. A run's heavy head says nothing of what its light tail
/// costs: a tail can pay a clean replay and often a fresh worker per mutant that no prediction counts, so a
/// projection from predicted cost alone reads "&lt;1m left" with half the mutants queued. Each replay feeds
/// <see cref="SweepEta"/> a whole sweep's finishes and checks every reading against the time the sweep actually had
/// left: a firm one within <see cref="Factor"/>× of it either way, and one that isn't firm never a confident time
/// and never far over it (beside the queue it reads as the prediction's, not a promise).
/// </summary>
public class SweepEtaReplayTests
{
    private const double Factor = 4;

    /// <summary>A scoped sweep (Duration, LocalTime, Period, GregorianYearMonthDayCalculator, ValueCursor,
    /// FormatHelper; 1,444 warm mutants, 4 lanes), from its MUTATO_TRACE: per 30 s of the sweep, the warm mutants
    /// that finished, their mean predicted cost and how many survived. The warm phase ended at 1,643.6 s. 95% of the predicted work was
    /// done by 930 s, with 1,170 mutants still queued and 12 minutes to go: a projection from predicted cost alone
    /// says "&lt;1m" from 880 s on.</summary>
    private static readonly (int EndS, int Finished, double PredictedMs, int Survived)[] ScopedNodaTime =
    [
        (60, 6, 25079, 0), (90, 4, 25077, 0), (120, 5, 25075, 0), (150, 4, 24367, 0), (180, 2, 24131, 0),
        (210, 6, 24051, 0), (240, 6, 23622, 0), (270, 7, 22669, 0), (300, 3, 22513, 1), (330, 10, 22513, 2),
        (360, 4, 22476, 0), (390, 4, 22423, 1), (420, 4, 22295, 0), (450, 9, 22024, 0), (480, 8, 22021, 0),
        (510, 8, 21987, 0), (540, 9, 21260, 0), (570, 17, 21073, 0), (600, 10, 20138, 1), (630, 11, 18420, 0),
        (660, 7, 18183, 0), (690, 9, 18105, 0), (720, 20, 17846, 0), (750, 15, 17377, 0), (780, 21, 16951, 1),
        (810, 11, 13362, 1), (840, 12, 8651, 0), (870, 16, 6521, 1), (900, 13, 3616, 1), (930, 8, 3077, 0),
        (960, 6, 3170, 0), (990, 8, 3022, 0), (1020, 13, 1947, 1), (1050, 8, 1372, 1), (1080, 32, 1345, 5),
        (1110, 8, 1322, 0), (1140, 11, 1315, 0), (1170, 10, 1275, 0), (1200, 6, 1169, 0), (1230, 16, 978, 0),
        (1260, 28, 621, 0), (1290, 24, 362, 0), (1320, 188, 18, 41), (1350, 313, 15, 60), (1380, 117, 12, 26),
        (1410, 59, 37, 0), (1440, 52, 44, 8), (1470, 54, 6, 10), (1500, 93, 17, 17), (1530, 19, 60, 0),
        (1560, 10, 6, 0), (1590, 78, 58, 3), (1620, 12, 354, 0), (1643, 10, 318, 0),
    ];

    private sealed record Finish(double AtMs, int Lane, int Id, bool Survived);

    /// <summary>The recorded sweep as finishes: each 30 s chunk's mutants evenly spaced through it, its
    /// survivors evenly among them, the lanes in turn.</summary>
    private static (Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) FromChunks(
        (int EndS, int Finished, double PredictedMs, int Survived)[] chunks, int lanes)
    {
        var predicted = new Dictionary<int, double>();
        var finishes = new List<Finish>();
        double fromMs = 0;
        foreach (var (endS, count, predictedMs, survived) in chunks)
        {
            var toMs = endS * 1000.0;
            for (var k = 1; k <= count; k++)
            {
                var id = predicted.Count;
                predicted[id] = predictedMs;
                finishes.Add(new Finish(fromMs + (toMs - fromMs) * k / count, id % lanes, id,
                    Survived: k * survived / count > (k - 1) * survived / count));
            }

            fromMs = toMs;
        }

        return (predicted, finishes, fromMs);
    }

    /// <summary>A sweep run lane by lane: each lane takes the next mutant off a longest-first queue as it frees up,
    /// and spends <paramref name="laneMs"/> of it on it, given its predicted cost and whether it survives.</summary>
    /// <param name="survives">Whether the mutant at this place in the queue survives.</param>
    private static (Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) Simulate(
        double[] predictedMs, Func<int, bool> survives, Func<double, bool, double> laneMs, int lanes,
        double startMs = 5_000)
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
            var done = at + laneMs(p, survives(id));
            finishes.Add(new Finish(done, lane, id, survives(id)));
            free.Enqueue(lane, done);
        }

        finishes.Sort((a, b) => a.AtMs.CompareTo(b.AtMs));
        return (predicted, finishes, finishes[^1].AtMs);
    }

    private sealed record Check(double AtMs, double TrueMs, SweepEta.Reading Reading, int WarmLeft);

    /// <summary>Every 5 s of the sweep while a twentieth of its warm mutants are still queued (past that, the drain's
    /// last few runs are the whole story) and over a minute is left: the reading against the time actually left.
    /// From 15% of the way in: before that the lanes' start-up, and the work of the first wide mutants still in
    /// flight, weigh on the rate and read high; that is not what this is about.</summary>
    private static List<Check> Replay((Dictionary<int, double> Predicted, List<Finish> Finishes, double EndMs) sweep)
    {
        var (predicted, finishes, endMs) = sweep;
        var eta = new SweepEta(predicted, coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        var checks = new List<Check>();
        // A lane starts its next mutant as its last one finishes.
        var laneQueue = finishes.GroupBy(f => f.Lane)
            .ToDictionary(g => g.Key, g => new Queue<int>(g.Select(f => f.Id)));

        void StartNext(int lane, double atMs)
        {
            if (laneQueue[lane].TryDequeue(out var id))
            {
                eta.WarmStarted(id, lane, atMs);
            }
        }

        foreach (var lane in laneQueue.Keys)
        {
            StartNext(lane, 0);
        }

        var next = 0;
        for (var now = 5_000.0; now < endMs; now += 5_000)
        {
            while (next < finishes.Count && finishes[next].AtMs <= now)
            {
                var (atMs, lane, id, survived) = finishes[next];
                eta.WarmFinished(id, lane, survived, atMs);
                StartNext(lane, atMs);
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
        // A heavy head that costs what it was predicted to, then thousands of mutants predicted at
        // milliseconds that each pay ~3 s of lane time (a replay, often a fresh worker) the prediction never saw.
        var predicted = Enumerable.Repeat(20_000.0, 300)
            .Concat(Enumerable.Range(0, 300).Select(i => 2_000.0 - 5 * i))
            .Concat(Enumerable.Repeat(10.0, 4_000)).ToArray();
        var checks = Replay(Simulate(predicted, _ => false, (p, _) => p < 100 ? tailMs : 0.8 * p + 1_000, lanes));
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
        // Every mutant survives, so costs track the prediction to the end. Firm or not, the number itself stays close.
        var predicted = Enumerable.Range(0, 12_000).Select(i => 40_000.0 / (1 + i / 20.0)).ToArray();
        var checks = Replay(Simulate(predicted, _ => true, (p, _) => 0.6 * p + 20, lanes));
        await AssertSane(checks);
        foreach (var c in checks)
        {
            await Assert.That(c.Reading.Left.TotalMilliseconds / c.TrueMs).IsBetween(0.5, 2.0).Because(Show(c));
        }
    }

    [Test]
    [Arguments(8)]
    [Arguments(4)]
    [Arguments(16)]
    public async Task A_head_of_quick_kills_does_not_price_the_survivors_behind_it(int lanes)
    {
        // Slow tests cover a wide head, and fast tests kill nearly all of it: 59 s predicted, 0.7 s taken. The few that
        // survive pay the 59 s, and so does the quarter of the narrower mutants behind them, at 2.7 s each. One ratio
        // of time to predicted work, read from the head's kills, prices all of those at a small share of that.
        var predicted = Enumerable.Repeat(59_000.0, 280)
            .Concat(Enumerable.Repeat(25_000.0, 110))
            .Concat(Enumerable.Repeat(2_700.0, 1_600))
            .Concat(Enumerable.Repeat(10.0, 250)).ToArray();

        bool Survives(int place) => place < 390 ? place % 35 == 20 : place % 4 == 0;

        var checks = Replay(Simulate(predicted, Survives, (p, survives) => survives ? 1.3 * p + 20 : 15 * Math.Cbrt(p),
            lanes));

        await Assert.That(checks.Count).IsGreaterThan(10);
        foreach (var c in checks)
        {
            await Assert.That(c.Reading.Left.TotalMilliseconds / c.TrueMs).IsBetween(0.33, 3).Because(Show(c));
        }
    }
}
