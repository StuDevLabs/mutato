using System.Globalization;

namespace Mutato.Cli;

/// <summary>
/// The fuel budget, a prototype behind <see cref="EnvKnobs.Fuel"/>: the coverage pass counts each test's fuel
/// (<c>MutantContext.FuelOn</c>) and leaves it in <see cref="EnvKnobs.FuelLog"/>, where every worker reads it back; a
/// mutant's run then gives each covering test a limit of <see cref="K"/> times its own fuel plus <see cref="C"/>, and a
/// test past it fails with <c>MutationFuelException</c>, a kill no load can cause. In observe mode the limits are
/// left off and the worker only logs what each run burned, so would-be fuel kills can be set beside today's.
/// <para>Log lines, tab-separated, one file per worker process: <c>B pass uid fuel</c> for an unmutated pass,
/// <c>S mutant ms uid fuel</c> while a run goes on (a test's fuel when it changed), <c>E mutant ms uid fuel</c> at its
/// end, and <c>R mutant ms passed failed cancelled guardKill fuelKill fuelTest</c>.</para>
/// </summary>
internal static class FuelBudget
{
    private static readonly string? Setting = EnvKnobs.Fuel.Value;
    private static readonly string? Dir = EnvKnobs.FuelLog.Value is { Length: > 0 } d ? d : null;

    /// <summary>Counting is on: the knob is set and names a folder for the baseline.</summary>
    public static readonly bool On = Setting is { Length: > 0 } and not "0" && Dir is not null;

    /// <summary>Limits are set and enforced, not only logged.</summary>
    public static readonly bool Enforce = On && Setting != "observe";

    public static readonly double K = Part(0, 8);
    public static readonly long C = (long)Part(1, 100_000);

    private static readonly object gate = new();
    private static StreamWriter? log;
    private static Dictionary<string, long>? baseline;
    private static Dictionary<string, long> lastSample = new(StringComparer.Ordinal);
    private static int fuelFiredBefore;

    private static double Part(int i, double fallback)
    {
        var parts = (Setting ?? "").Split(',');
        return parts.Length > i && double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture,
            out var v)
            ? v
            : fallback;
    }

    private static void Log(string line)
    {
        lock (gate)
        {
            try
            {
                log ??= new StreamWriter(
                    new FileStream(Path.Combine(Dir!, $"fuel-{Environment.ProcessId}.tsv"), FileMode.Append,
                        FileAccess.Write, FileShare.ReadWrite),
                    WorkerProtocol.Utf8) { AutoFlush = true };
                log.WriteLine(line);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Before an unmutated pass: count every test's fuel from nothing.</summary>
    public static void BeginPass()
    {
        if (!On)
        {
            return;
        }

        MutantContext.FuelOn = true;
        MutantContext.BeginFuel(null);
    }

    /// <summary>After an unmutated pass: log what each test burned, and the first pass leaves it as the baseline.
    /// </summary>
    public static void EndPass(bool recheck)
    {
        if (!On)
        {
            return;
        }

        var fuel = MutantContext.FuelSnapshot();
        var pass = recheck ? 2 : 1;
        var lines = fuel.Select(kv => FormattableString.Invariant($"B\t{pass}\t{kv.Key}\t{kv.Value}")).ToList();
        foreach (var l in lines)
        {
            Log(l);
        }

        if (!recheck)
        {
            try
            {
                File.WriteAllLines(Path.Combine(Dir!, $"baseline-{Environment.ProcessId}.tsv"),
                    fuel.Select(kv => FormattableString.Invariant($"{kv.Key}\t{kv.Value}")), WorkerProtocol.Utf8);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Dictionary<string, long> Baseline()
    {
        if (baseline is not null)
        {
            return baseline;
        }

        var b = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            foreach (var file in Directory.EnumerateFiles(Dir!, "baseline-*.tsv"))
            {
                foreach (var line in File.ReadLines(file, WorkerProtocol.Utf8))
                {
                    var tab = line.LastIndexOf('\t');
                    if (tab > 0 && long.TryParse(line.AsSpan(tab + 1), NumberStyles.None,
                            CultureInfo.InvariantCulture, out var f))
                    {
                        var uid = line[..tab];
                        b[uid] = Math.Max(f, b.GetValueOrDefault(uid));
                    }
                }
            }
        }
        catch (IOException)
        {
        }

        return baseline = b;
    }

    /// <summary>Before a mutant's run of <paramref name="uids"/>: count afresh, with each test's limit when enforcing.
    /// A covering test the coverage pass charged no fuel to burned none, so its limit is <see cref="C"/>.</summary>
    public static void BeginRun(IEnumerable<string> uids)
    {
        if (!On)
        {
            return;
        }

        Dictionary<string, long>? limits = null;
        if (Enforce)
        {
            var b = Baseline();
            limits = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var uid in uids)
            {
                limits[uid] = (long)(K * b.GetValueOrDefault(uid)) + C;
            }
        }

        lock (gate)
        {
            lastSample = new Dictionary<string, long>(StringComparer.Ordinal);
        }

        fuelFiredBefore = MutantContext.FuelFiredCount;
        MutantContext.FuelOn = true;
        MutantContext.BeginFuel(limits);
    }

    /// <summary>While a run goes on: log each test whose fuel moved since the last sample.</summary>
    public static void Sample(int mutant, long ms)
    {
        if (!On)
        {
            return;
        }

        var fuel = MutantContext.FuelSnapshot();
        List<string> lines = [];
        lock (gate)
        {
            foreach (var (uid, f) in fuel)
            {
                if (lastSample.GetValueOrDefault(uid) != f)
                {
                    lastSample[uid] = f;
                    lines.Add(FormattableString.Invariant($"S\t{mutant}\t{ms}\t{uid}\t{f}"));
                }
            }
        }

        foreach (var l in lines)
        {
            Log(l);
        }
    }

    /// <summary>Whether a limit fired in the run since <see cref="BeginRun"/>, and in which test.</summary>
    public static (bool Fired, string? Test) Fired() =>
        On && MutantContext.FuelFiredCount != fuelFiredBefore ? (true, MutantContext.FuelFiredTest) : (false, null);

    /// <summary>After a run: log what each test burned in all, and how the run came out.</summary>
    public static void EndRun(int mutant, long ms, int passed, int failed, bool cancelled, bool guardKill)
    {
        if (!On)
        {
            return;
        }

        foreach (var (uid, f) in MutantContext.FuelSnapshot())
        {
            Log(FormattableString.Invariant($"E\t{mutant}\t{ms}\t{uid}\t{f}"));
        }

        var (fired, test) = Fired();
        Log(FormattableString.Invariant(
            $"R\t{mutant}\t{ms}\t{passed}\t{failed}\t{(cancelled ? 1 : 0)}\t{(guardKill ? 1 : 0)}\t{(fired ? 1 : 0)}\t{test}"));
        // The clean replay that may follow runs the killer with no mutant active, then with it: counted, never stopped.
        MutantContext.BeginFuel(null);
    }
}
