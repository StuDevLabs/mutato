using System.Collections.Concurrent;

namespace Mutato.Cli.Sweep;

/// <summary>
/// Per-file shelving for <c>FirstTouchRead</c>: stops spawning fresh workers for a file's first-touch survivors once
/// enough of them have passed without a kill, or once its file tests have been seen failing in that order with no
/// mutant active. Shelved survivors stay unverified and unread, so the history never caches them.
/// </summary>
internal sealed class FirstTouchShelf
{
    /// <summary>How many misses in one file, with no kills, shelve further first-touch reads for that file.</summary>
    public const int ShelveAfter = 8;

    /// <summary>How many consecutive misses in one file, even after earlier kills, shelve further first-touch reads for
    /// that file.</summary>
    public const int StreakToShelve = 24;

    private readonly ConcurrentDictionary<string, FileTally> files = new(StringComparer.Ordinal);

    /// <summary>Whether a file with <paramref name="misses"/> misses, <paramref name="kills"/> kills and
    /// <paramref name="missStreak"/> consecutive misses since its last kill has shown no payoff and should shelve
    /// further first-touch reads.</summary>
    public static bool Shelved(int misses, int kills, int missStreak) =>
        (misses >= ShelveAfter && kills == 0) || missStreak >= StreakToShelve;

    /// <summary>Whether further first-touch reads for <paramref name="file"/> are shelved.</summary>
    public bool IsShelved(string file)
    {
        if (!files.TryGetValue(file, out var tally))
        {
            return false;
        }

        if (Volatile.Read(ref tally.Voided) != 0)
        {
            return true;
        }

        if (Volatile.Read(ref tally.PendingControls) > 0)
        {
            return false;
        }

        return Shelved(
            Volatile.Read(ref tally.Misses),
            Volatile.Read(ref tally.Kills),
            Volatile.Read(ref tally.MissStreak));
    }

    /// <summary>Marks a candidate kill in <paramref name="file"/> as waiting on the file's control run, so concurrent
    /// misses don't shelve the file before that kill finishes vetting.</summary>
    public void BeginControl(string file) =>
        Interlocked.Increment(ref files.GetOrAdd(file, static _ => new()).PendingControls);

    /// <summary>Matches <see cref="BeginControl"/> once the file's control run finishes.</summary>
    public void EndControl(string file)
    {
        if (files.TryGetValue(file, out var tally))
        {
            Interlocked.Decrement(ref tally.PendingControls);
        }
    }

    /// <summary>Records a vetted kill from a first-touch read in <paramref name="file"/>.</summary>
    public void RecordKill(string file)
    {
        var tally = files.GetOrAdd(file, static _ => new());
        Interlocked.Increment(ref tally.Kills);
        Interlocked.Exchange(ref tally.MissStreak, 0);
    }

    /// <summary>Records a surviving (non-killing) first-touch read in <paramref name="file"/>.</summary>
    public void RecordMiss(string file)
    {
        var tally = files.GetOrAdd(file, static _ => new());
        Interlocked.Increment(ref tally.Misses);
        Interlocked.Increment(ref tally.MissStreak);
    }

    /// <summary>Marks <paramref name="file"/> shelved after its file tests failed in the read's order with no mutant
    /// active, so no kill from that read can stand.</summary>
    public void RecordVoided(string file) =>
        Volatile.Write(ref files.GetOrAdd(file, static _ => new()).Voided, 1);

    private sealed class FileTally
    {
        public int Misses;
        public int Kills;
        public int MissStreak;
        public int PendingControls;
        public int Voided;
    }
}
