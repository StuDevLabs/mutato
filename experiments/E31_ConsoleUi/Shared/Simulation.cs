// E31: deterministic fake `mutato` run shared by all three console-UI demos.
// Mirrors the real phase structure and per-mutant data of Mutato.Cli so the
// demos render exactly what the engine could feed a live UI.
using System.Threading.Channels;

namespace E31.Shared;

public enum SimPhase { Discover, Build, Coverage, Warm, Cold }

public enum MutantOutcome { Killed, TimeoutCoop, TimeoutHard, Survived, NoCoverage }

public sealed record SimMutant(
    int Id,
    string File,
    int Line,
    int Column,
    string Operator,
    string Original,
    string Mutated,
    bool Cold,
    MutantOutcome Outcome,
    int ElapsedMs);

public abstract record SimEvent;

public sealed record PhaseStarted(SimPhase Phase, string Detail) : SimEvent;

public sealed record PhaseCompleted(SimPhase Phase, TimeSpan Elapsed, string Detail) : SimEvent;

public sealed record MutantStarted(int Worker, SimMutant Mutant) : SimEvent;

public sealed record MutantFinished(int Worker, SimMutant Mutant) : SimEvent;

public sealed record RunCompleted(RunSummary Summary) : SimEvent;

public sealed record RunSummary(
    int Total,
    int Killed,
    int TimeoutCoop,
    int TimeoutHard,
    int Survived,
    int NoCoverage,
    TimeSpan Wall)
{
    public int KilledAll => Killed + TimeoutCoop + TimeoutHard;
    public double Score => KilledAll + Survived == 0 ? 0 : 100.0 * KilledAll / (KilledAll + Survived);
}

public sealed class SimRun
{
    public const int Workers = 7;
    public const int TestCount = 42;

    public IReadOnlyList<SimMutant> Catalog { get; }
    public IReadOnlyList<SimMutant> Warm { get; }
    public IReadOnlyList<SimMutant> ColdMutants { get; }

    /// <summary>Time scale: 1.0 ≈ a ~25s run; 0.2 for a quick look.</summary>
    public double Scale { get; }

    private SimRun(IReadOnlyList<SimMutant> catalog, double scale)
    {
        Catalog = catalog;
        Warm = catalog.Where(m => !m.Cold).ToList();
        ColdMutants = catalog.Where(m => m.Cold).ToList();
        Scale = scale;
    }

    public static SimRun Create(double scale = 1.0, int seed = 1337)
    {
        var rng = new Random(seed);
        var catalog = new List<SimMutant>();
        int id = 0;
        foreach (var (file, mutantCount) in Files)
        {
            for (int i = 0; i < mutantCount; i++)
            {
                var (op, orig, mut) = Operators[rng.Next(Operators.Length)];
                bool cold = rng.NextDouble() < 0.18;
                var outcome = RollOutcome(rng);
                int elapsed = outcome switch
                {
                    MutantOutcome.TimeoutCoop => 900 + rng.Next(600),
                    MutantOutcome.TimeoutHard => 1800 + rng.Next(700),
                    MutantOutcome.NoCoverage => 0,
                    _ => 15 + rng.Next(140),
                };
                catalog.Add(new SimMutant(
                    id++, file, 10 + rng.Next(190), 5 + rng.Next(40),
                    op, orig, mut, cold, outcome, elapsed));
            }
        }
        return new SimRun(catalog, scale);
    }

    /// <summary>Runs the fake pipeline, streaming events. Warm mutants are pulled
    /// from a shared queue by <see cref="Workers"/> concurrent workers, like the real CLI.</summary>
    public async IAsyncEnumerable<SimEvent> RunAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var start = DateTime.UtcNow;
        var channel = Channel.CreateUnbounded<SimEvent>();
        var producer = Task.Run(() => ProduceAsync(channel.Writer, start, ct), ct);
        await foreach (var evt in channel.Reader.ReadAllAsync(ct))
        {
            yield return evt;
        }
        await producer;
    }

    private async Task ProduceAsync(ChannelWriter<SimEvent> writer, DateTime start, CancellationToken ct)
    {
        try
        {
            await Phase(writer, SimPhase.Discover, "src/Acme.Resilience.csproj  (tests: tests/Acme.Resilience.Tests.csproj)", 350, ct);
            await Phase(writer, SimPhase.Build, $"single-pass csc-mutato build -> Acme.Resilience.dll  ({Catalog.Count} mutants woven)", 2600, ct);
            await Phase(writer, SimPhase.Coverage, $"baseline green ({TestCount} tests), coverage map built", 900, ct);

            // Warm phase: shared queue drained by concurrent workers; cold phase overlaps.
            writer.TryWrite(new PhaseStarted(SimPhase.Warm, $"{Warm.Count} warm mutants across {Workers} workers"));
            writer.TryWrite(new PhaseStarted(SimPhase.Cold, $"{ColdMutants.Count} cold (.cctor) mutants, subprocess each"));
            var warmQueue = new Queue<SimMutant>(Warm);
            var gate = new object();
            var warmSw = System.Diagnostics.Stopwatch.StartNew();

            var warmWorkers = Enumerable.Range(1, Workers).Select(w => Task.Run(async () =>
            {
                while (true)
                {
                    SimMutant? m;
                    lock (gate)
                    {
                        m = warmQueue.Count > 0 ? warmQueue.Dequeue() : null;
                    }
                    if (m is null)
                    {
                        return;
                    }
                    writer.TryWrite(new MutantStarted(w, m));
                    await Delay(m.ElapsedMs == 0 ? 5 : m.ElapsedMs, ct);
                    writer.TryWrite(new MutantFinished(w, m));
                }
            }, ct)).ToArray();

            var coldWorker = Task.Run(async () =>
            {
                foreach (var m in ColdMutants)
                {
                    writer.TryWrite(new MutantStarted(0, m));
                    await Delay(220 + m.ElapsedMs / 3, ct);
                    writer.TryWrite(new MutantFinished(0, m));
                }
            }, ct);

            await Task.WhenAll(warmWorkers);
            writer.TryWrite(new PhaseCompleted(SimPhase.Warm, warmSw.Elapsed, $"{Warm.Count} mutants covered"));
            await coldWorker;
            writer.TryWrite(new PhaseCompleted(SimPhase.Cold, warmSw.Elapsed, $"{ColdMutants.Count} cold mutants (overlapped)"));

            writer.TryWrite(new RunCompleted(Summarize(DateTime.UtcNow - start)));
        }
        catch (OperationCanceledException)
        {
            // consumer stopped watching; nothing to flush
        }
        finally
        {
            writer.Complete();
        }
    }

    private async Task Phase(ChannelWriter<SimEvent> writer, SimPhase phase, string detail, int ms, CancellationToken ct)
    {
        writer.TryWrite(new PhaseStarted(phase, detail));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Delay(ms, ct);
        writer.TryWrite(new PhaseCompleted(phase, sw.Elapsed, detail));
    }

    private Task Delay(int ms, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, ms * Scale)), ct);

    public RunSummary Summarize(TimeSpan wall) => new(
        Catalog.Count,
        Catalog.Count(m => m.Outcome == MutantOutcome.Killed),
        Catalog.Count(m => m.Outcome == MutantOutcome.TimeoutCoop),
        Catalog.Count(m => m.Outcome == MutantOutcome.TimeoutHard),
        Catalog.Count(m => m.Outcome == MutantOutcome.Survived),
        Catalog.Count(m => m.Outcome == MutantOutcome.NoCoverage),
        wall);

    public static double ScaleFromArgs(string[] args) =>
        args.Contains("--fast") ? 0.12 : args.Contains("--slow") ? 1.0 : 0.35;

    private static MutantOutcome RollOutcome(Random rng)
    {
        double roll = rng.NextDouble();
        return roll switch
        {
            < 0.78 => MutantOutcome.Killed,
            < 0.85 => MutantOutcome.TimeoutCoop,
            < 0.87 => MutantOutcome.TimeoutHard,
            < 0.94 => MutantOutcome.Survived,
            _ => MutantOutcome.NoCoverage,
        };
    }

    private static readonly (string File, int Mutants)[] Files =
    [
        ("RetryHelper.cs", 34),
        ("CircuitBreakerEngine.cs", 41),
        ("HedgingStrategy.cs", 22),
        ("TimeoutInterceptor.cs", 18),
        ("RateLimiterCore.cs", 25),
        ("PipelineBuilder.cs", 16),
    ];

    private static readonly (string Op, string Original, string Mutated)[] Operators =
    [
        ("Arithmetic", "return delay * retryCount;", "return delay + retryCount;"),
        ("Arithmetic", "attempts = attempts - 1;", "attempts = attempts + 1;"),
        ("Comparison", "if (count >= maxRetries)", "if (count > maxRetries)"),
        ("Comparison", "while (elapsed < budget)", "while (elapsed <= budget)"),
        ("Boolean", "if (isOpen && !halfOpen)", "if (isOpen || !halfOpen)"),
        ("Negation", "if (!circuitClosed)", "if (circuitClosed)"),
        ("ReturnValue", "return true;", "return false;"),
        ("StringLiteral", "throw new InvalidOperationException(\"pipeline\");", "throw new InvalidOperationException(\"\");"),
        ("Assignment", "backoff *= 2.0;", "backoff /= 2.0;"),
        ("Increment", "failureCount++;", "failureCount--;"),
    ];
}
