using System.Collections.Concurrent;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;

namespace Mutato.Cli.Sweep;

/// <summary>What a sweep read and can't vouch for yet: the passes after it (<see cref="Rechecks.AfterSweepAsync"/>)
/// decide these again, and the history leaves out what none of them settles.</summary>
internal sealed class SweepDoubts
{
    /// <summary>Kills held back as no verdict yet, by mutant id: see <see cref="HeldKill"/>.</summary>
    public readonly ConcurrentDictionary<int, HeldKill> HeldForAlone = new();

    /// <summary>Kills whose failure named a snapshot file or a port in use, provisional until decided alone. By mutant id, one entry
    /// each, so a later reading of a mutant (the shared-failure recheck) replaces its earlier one.</summary>
    public readonly ConcurrentDictionary<int, CollisionKill> CollisionKills = new();

    /// <summary>Collision kills a later pass withdrew, kept for what they saw: which tests wrote which files, for the
    /// snapshot survivors' recheck. No longer kills to re-decide.</summary>
    public readonly ConcurrentBag<CollisionKill> CollisionWithdrawn = [];

    /// <summary>Kills taken as read whose failure turned out suspect: see <see cref="Coverage.SharedFailures{T}"/>.
    /// </summary>
    public readonly ConcurrentBag<Mutant> SharedSuspects = [];

    /// <summary>Survivors the unreached recheck or the first-touch read would have read again but didn't settle: it was
    /// off, shelved for that file, the run aborted first, or the read was voided. The history leaves them unrecorded,
    /// so a later run reads them rather than reusing a verdict that tested nothing.</summary>
    public readonly ConcurrentDictionary<int, byte> Unread = new();

    /// <summary>The tests, in order, of each mutant whose last reading ran its file's tests rather than its own: the
    /// test that failed may not cover it, and may need what an earlier one left behind.</summary>
    public readonly ConcurrentDictionary<int, string[]> FileReads = new();

    /// <summary><paramref name="coverage"/> with each of <see cref="FileReads"/> covered by the tests it was read with,
    /// for a pass that decides it again.</summary>
    public CoverageData AsRead(CoverageData coverage)
    {
        if (FileReads.IsEmpty)
        {
            return coverage;
        }

        var map = coverage.Map.ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (id, tests) in FileReads)
        {
            map[id] = tests;
        }

        return coverage with { Map = map };
    }

    /// <summary>Drops what a warm reading left in doubt about <paramref name="mutantId"/>: a cold run decides it.</summary>
    public void Withdraw(int mutantId)
    {
        HeldForAlone.TryRemove(mutantId, out _);
        CollisionKills.TryRemove(mutantId, out _);
        Unread.TryRemove(mutantId, out _);
        FileReads.TryRemove(mutantId, out _);
    }
}
