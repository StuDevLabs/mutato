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
/// <para>
/// Bounded twice, after it cost 30–50% of FluentValidation's and Scriban's runs (VSTest) for no verdict change: it
/// runs by default only on the MTP host (<see cref="SharedFailureRecheck.OnFor"/>), and a run stops checking new
/// failures after <see cref="StopAfter"/> checks with none overturned. It mitigates #598's leak, which it doesn't fix.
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
    private int checks, overturns;

    /// <summary>The checks a run makes of failures not yet in doubt before it stops checking new ones, when none of
    /// them was overturned (#647): on FluentValidation and Scriban every repeated failure was the mutants' own, and
    /// checking each cost 30–50% of the run.</summary>
    public const int StopAfter = 40;

    /// <summary>The run has made <see cref="StopAfter"/> checks and none was overturned, so new failures stand as
    /// read. A failure already suspect is still re-decided.</summary>
    public bool Stopped
    {
        get
        {
            lock (gate)
            {
                return checks >= StopAfter && overturns == 0;
            }
        }
    }

    /// <summary>A first reading's kill, by <paramref name="killer"/> with a message hashing to <paramref name="hash"/>,
    /// of a mutant in <paramref name="file"/>, read in <paramref name="worker"/>. True when it is to be re-decided in a
    /// fresh worker. Otherwise it stands as read, and is kept in case its failure turns out suspect.</summary>
    public bool Redecide(string killer, string hash, T kill, string file, int worker)
    {
        lock (gate)
        {
            var f = Get(killer, hash);
            if (f.Suspect)
            {
                return true;
            }
            if (!f.Vouched && !(checks >= StopAfter && overturns == 0) && f.TakenAsRead.Any(k =>
                    k.Worker == worker || !string.Equals(k.File, file, StringComparison.Ordinal)))
            {
                checks++;
                return true;
            }
            // Kept even once vouched for: another lane's fresh reading of the same failure may still be running, and
            // a pass there makes this kill as doubtful as the rest.
            f.TakenAsRead.Add((kill, file, worker));
            return false;
        }
    }

    /// <summary>A first reading's kill while the run is aborting, when no fresh worker is started: true when its
    /// failure is already suspect, so the kill is to be withdrawn. Otherwise it stands as read and is kept, in one
    /// step with the check, so a fresh reading still running on another lane that passes later hands it back.</summary>
    public bool TakeOnAbort(string killer, string hash, T kill, string file, int worker)
    {
        lock (gate)
        {
            var f = Get(killer, hash);
            if (f.Suspect)
            {
                return true;
            }
            f.TakenAsRead.Add((kill, file, worker));
            return false;
        }
    }

    /// <summary>Whether a fresh worker has passed a kill with this failure.</summary>
    public bool IsSuspect(string killer, string hash)
    {
        lock (gate)
        {
            return failures.TryGetValue((killer, hash), out var f) && f.Suspect;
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
            if (!f.Suspect)
            {
                overturns++;
            }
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

/// <summary>The first step of re-deciding the kills a suspect failure handed back (#647), and which runs check at all.
/// </summary>
internal static class SharedFailureRecheck
{
    /// <summary>Whether a sweep on <paramref name="host"/> checks repeated failures. On by default only for the MTP host
    /// family (<c>mtp</c>, <c>mtp-isolated</c>, <c>mtp-inproc</c>): the one host that runs a whole MTP test application
    /// per mutant, through the suite's own adapter, and xUnit's MTP adapter is what writes "Waiting 10 seconds for
    /// foreground threads to exit." at a session's teardown (#598). The <c>xunit</c> host drives xUnit's in-process
    /// front controller, which writes no such line; VSTest and the TUnit hosts run no MTP session per mutant. On
    /// FluentValidation and Scriban (VSTest) the check overturned nothing and cost 30–50% of the run.
    /// <paramref name="env"/> is <c>MUTATO_SHARED_FAILURES</c>: <c>0</c> turns it off, <c>1</c> on for any host.</summary>
    public static bool OnFor(string host, string? env) => env switch
    {
        "0" => false,
        "1" => true,
        _ => host is "mtp" or "mtp-isolated" or "mtp-inproc",
    };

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
