using System.Collections.Concurrent;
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

    /// <summary>Drops what a warm reading left in doubt about <paramref name="mutantId"/>: a cold run decides it.</summary>
    public void Withdraw(int mutantId)
    {
        HeldForAlone.TryRemove(mutantId, out _);
        CollisionKills.TryRemove(mutantId, out _);
        Unread.TryRemove(mutantId, out _);
    }
}
