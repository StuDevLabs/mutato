using System.Diagnostics;

using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

/// <summary>A run of 20,000 mutants with eight busy lanes, replayed faster than real time: what each frame costs the
/// processor, from taking the feed's lines to the layout. The test application looks through the whole window for secrets
/// each frame, which a real one doesn't, so the numbers are on the high side. Run it in Release, by name.</summary>
public sealed class FrameBudget
{
    private const double Speed = 8;
    private const double FrameMs = 1000.0 / 60;
    private const int Frames = 1800;

    /// <summary>The sweep's first frames, which the JIT is still compiling for. What ships is compiled already.</summary>
    private const int WarmUp = 300;

    [Test]
    [Explicit]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Twenty_thousand_mutants_keep_sixty_frames_a_second(bool isFileOpen)
    {
        var lines = DemoRun.Lines(20_000).ToArray();
        var sweepMs = lines.First(static l => l.Event is SweepEvent).Ms;
        using var test = new WindowTest(hasMotion: true);
        var (next, clock, verdicts) = (0, 0.0, 0);
        var times = new List<double>();
        for (var frame = 0; frame < Frames && next < lines.Length; frame++)
        {
            clock += FrameMs * Speed;
            var started = Stopwatch.GetTimestamp();
            for (; next < lines.Length && lines[next].Ms <= clock; next++)
            {
                verdicts += lines[next].Event is WarmEvent { State: WarmState.Done } ? 1 : 0;
                test.Run.Inbox.Add(lines[next]);
            }
            test.App.Advance(TimeSpan.FromMilliseconds(FrameMs));
            if (clock <= sweepMs)
            {
                continue;
            }
            if (isFileOpen && test.Run.File is null)
            {
                test.App.Run(() => test.Run.Open(test.Run.Files.MaxBy(static f => f.Mutants.Count)!));
            }
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        times.RemoveRange(0, WarmUp);
        times.Sort();

        double Percentile(double p) => times[Math.Min((int)(times.Count * p), times.Count - 1)];

        Console.WriteLine(
            $"{times.Count} frames, {verdicts / ((times.Count + WarmUp) / 60.0):0} verdicts/s: mean {times.Average():0.00} ms, "
            + $"p50 {Percentile(.5):0.00}, p95 {Percentile(.95):0.00}, p99 {Percentile(.99):0.00}, max {times[^1]:0.00}");
        await Assert.That(Percentile(.95)).IsLessThan(FrameMs);
    }
}
