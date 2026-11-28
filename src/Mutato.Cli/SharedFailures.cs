using System.Collections.Concurrent;

namespace Mutato.Cli;

/// <summary>
/// Kills that fail word for word alike (#647). On Pidgin, run 1 had eight mutants in four files (<c>PooledList</c>,
/// <c>OneOf</c>, <c>Number</c>, <c>ParserExtensions</c>) killed by one documentation test with one message:
/// <c>Expected: "-42069" Actual: "Waiting 10 seconds for foreground threads to exit."</c>. That is a line from xUnit's
/// session teardown in an earlier run in the same worker, written into the console the test was capturing. Each passed
/// in a fresh worker. A replay of the test in the same worker with no mutant active passed too, so the clean replay
/// can't see such a kill, and no exception carries over for the carried-exception watch to see.
/// <para>
/// Many genuine kills repeat too: a test that covers most of a parser fails the same way for most mutants in it. So a
/// failure (a killing test and the hash of its whole message) is checked once, then trusted. A first reading of a kill
/// is re-decided in a fresh worker when its failure was already taken as read for another mutant <b>in another file, or
/// in the same worker</b>. If the fresh worker fails it the same way, the failure is <b>vouched</b> for, and its later
/// kills stand as read (still kept, in case a fresh reading another lane has under way passes). If it passes there, the failure is <b>suspect</b>: every later kill with it is re-decided too,
/// and the ones already taken as read are handed back to be re-decided after the sweep. A failure any fresh reading
/// produced (a carried exception's re-decision, a recheck) is vouched for from the start.
/// </para>
/// <para>
/// Measured on Pidgin, cold history, leaked kills left per run:
/// <list type="bullet">
/// <item>none of this: 2–6, mean 4.5, over 4 runs;</item>
/// <item>another file only: mean 0.25 over 8 runs (two leaks in one file got through);</item>
/// <item>the same worker only: mean 1.7 over 11 runs (the stray line hits a worker about once before it is replaced);</item>
/// <item>either: mean 0.25 over 8 runs, the fewest false kills against ground truth.</item>
/// </list>
/// Reading a repeat again in its own worker, which would cost no fresh worker, doesn't tell them apart: the leaked
/// failure repeats there, and over 6 runs that vouched for it (mean 2.5). The cost is a fresh worker per failure that
/// repeats before it is vouched for: Pidgin's warm phase went from ~27 s to ~37 s, a short suite whose isolated MTP
/// workers are slow to start.
/// </para>
/// Thread-safe: lanes report as they finish.
/// </summary>
/// <typeparam name="T">What a kill is kept as, to be handed back.</typeparam>
internal sealed class SharedFailures<T>
{
    private sealed class Failure
    {
        public readonly List<(T Kill, string File, int Worker)> TakenAsRead = [];
        public bool Vouched, Suspect;
    }

    private readonly Dictionary<(string Killer, string Hash), Failure> failures = new();
    private readonly object gate = new();

    /// <summary>A first reading's kill, by <paramref name="killer"/> with a message hashing to <paramref name="hash"/>,
    /// of a mutant in <paramref name="file"/>, read in <paramref name="worker"/>. True when it is to be re-decided in a
    /// fresh worker. Otherwise it stands as read, and is kept in case its failure turns out suspect.</summary>
    public bool Redecide(string killer, string hash, T kill, string file, int worker)
    {
        lock (gate)
        {
            var f = Get(killer, hash);
            if (f.Suspect || (!f.Vouched && f.TakenAsRead.Any(k =>
                    k.Worker == worker || !string.Equals(k.File, file, StringComparison.Ordinal))))
            {
                return true;
            }
            // Kept even once vouched for: another lane's fresh reading of the same failure may still be running, and
            // a pass there makes this kill as doubtful as the rest.
            f.TakenAsRead.Add((kill, file, worker));
            return false;
        }
    }

    /// <summary>A fresh worker failed <paramref name="killer"/> with this message: the failure is the mutants' own,
    /// unless a fresh worker has already passed one of its kills. The kills taken as read stay kept, since a fresh
    /// reading of another of them may still pass.</summary>
    public void Vouch(string killer, string hash)
    {
        lock (gate)
        {
            var f = Get(killer, hash);
            if (!f.Suspect)
            {
                f.Vouched = true;
            }
        }
    }

    /// <summary>A kill with this failure passed in a fresh worker. The kills taken as read with it come back, each
    /// once, to be re-decided too.</summary>
    public IReadOnlyList<T> Overturned(string killer, string hash)
    {
        lock (gate)
        {
            var f = Get(killer, hash);
            f.Suspect = true;
            f.Vouched = false;
            var back = f.TakenAsRead.Select(k => k.Kill).ToList();
            f.TakenAsRead.Clear();
            return back;
        }
    }

    private Failure Get(string killer, string hash)
    {
        if (!failures.TryGetValue((killer, hash), out var f))
        {
            failures[(killer, hash)] = f = new Failure();
        }
        return f;
    }
}

/// <summary>The first step of re-deciding the kills a suspect failure handed back (#647).</summary>
internal static class SharedFailureRecheck
{
    /// <summary>Withdraws each of <paramref name="suspects"/>' verdicts, even on an abort, so one the recheck never
    /// reaches (no worker for its lane, an abort) is left unscored, not Killed on a reading its failure has put in
    /// doubt. Its snapshot kill leaves <paramref name="snapshotKills"/> with the verdict, and is kept in
    /// <paramref name="withdrawn"/> for what it saw. False when the run is aborting, so no recheck is to start.
    /// </summary>
    public static bool Withdraw<TKill>(IEnumerable<int> suspects, VerdictLedger ledger,
        ConcurrentDictionary<int, TKill> snapshotKills, ConcurrentBag<TKill> withdrawn, CancellationToken abort)
    {
        foreach (var id in suspects)
        {
            ledger.Record(id, MutantStatus.Pending);
            if (snapshotKills.TryRemove(id, out var stale))
            {
                withdrawn.Add(stale);
            }
        }
        return !abort.IsCancellationRequested;
    }
}
