using System.Threading.Channels;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>
/// The mutants a sweep hands to the cold phase, each once, whoever sends it: its route from the start, a warm reading
/// that only the whole suite can settle, or a second unmutated pass that lands while the lanes run and finds it is
/// first touch. The last two race for a mutant, so a lane takes it here before it reads it, and says here when it is
/// done.
/// <para>
/// A mutant the second pass reroutes before a lane takes it is never read warm. One a lane is reading goes cold when
/// the lane is done, and one already read goes at once: either way its warm verdict is withdrawn. One its warm reading
/// sent already isn't sent again, and counts as the reroute's.
/// </para>
/// </summary>
/// <param name="ui">Who hears of each mutant sent; null when nobody should.</param>
/// <param name="count">Adds to the tally of mutants warm readings sent, by why.</param>
internal sealed class ColdHandover(VerdictLedger ledger, SweepDoubts doubts, RunUi? ui, Action<ColdReason, int> count,
    CancellationToken abort)
{
    private enum Lane
    {
        Reading,
        Done,
        /// <summary>Rerouted before a lane took it.</summary>
        Never,
    }

    private readonly Channel<Mutant> queue = Channel.CreateUnbounded<Mutant>();
    private readonly Lock gate = new();
    private readonly Dictionary<int, Lane> lanes = [];
    private readonly Dictionary<int, ColdReason> sent = [];
    private readonly HashSet<int> rerouted = [];
    // Sent by a reroute, not by a warm reading.
    private readonly HashSet<int> queuedByReroute = [];
    private bool lanesDone;
    private bool completed;

    /// <summary>The mutants to run cold, as they are handed over.</summary>
    public ChannelReader<Mutant> Queue => queue.Reader;

    /// <summary>Hands over a mutant routed cold from the start, which the sweep never reads.</summary>
    public void SendRouted(Mutant m) => queue.Writer.TryWrite(m);

    /// <summary>Takes <paramref name="mutantId"/> for a warm lane, again if it has it already; false when a reroute got
    /// there first.</summary>
    public bool TakeWarm(int mutantId)
    {
        lock (gate)
        {
            return lanes.TryAdd(mutantId, Lane.Reading) || lanes[mutantId] != Lane.Never;
        }
    }

    /// <summary>Whether a lane or a reroute has taken <paramref name="mutantId"/>.</summary>
    public bool IsTaken(int mutantId)
    {
        lock (gate)
        {
            return lanes.ContainsKey(mutantId);
        }
    }

    /// <summary>A lane is done with <paramref name="m"/>, which goes cold now if it was rerouted meanwhile.</summary>
    public void FinishedWarm(Mutant m)
    {
        lock (gate)
        {
            lanes[m.Id] = Lane.Done;
            if (!lanesDone && rerouted.Contains(m.Id))
            {
                QueueRerouted(m);
            }
        }
    }

    /// <summary>Leaves <paramref name="m"/> unscored for the cold phase, whose run of the whole suite decides it.
    /// Recorded before it is queued, so the only writer that can follow is that run, and a Ctrl-C leaves it unscored.
    /// </summary>
    public void Send(Mutant m, long elapsedMs, ColdReason why)
    {
        lock (gate)
        {
            ledger.Record(m.Id, MutantStatus.Pending, elapsedMs);
            sent.TryAdd(m.Id, why);
            if (!rerouted.Contains(m.Id))
            {
                count(why, 1);
            }

            ui?.ColdQueued(m);
            queue.Writer.TryWrite(m);
        }
    }

    /// <summary>The second pass routes <paramref name="m"/> cold. While the lanes run, one this sweep doesn't read
    /// (<paramref name="readHere"/>) is only noted: it is sent when the reroutes are gone through again after
    /// <see cref="LanesDone"/>.</summary>
    public void Reroute(Mutant m, bool readHere)
    {
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            var first = rerouted.Add(m.Id);
            if (sent.TryGetValue(m.Id, out var why))
            {
                if (first)
                {
                    count(why, -1);
                }
            }
            else if (lanesDone
                || (readHere && !abort.IsCancellationRequested
                    && (lanes.TryAdd(m.Id, Lane.Never) || lanes[m.Id] == Lane.Done)))
            {
                QueueRerouted(m);
            }
        }
    }

    private void QueueRerouted(Mutant m)
    {
        if (sent.ContainsKey(m.Id) || queuedByReroute.Contains(m.Id))
        {
            return;
        }

        doubts.Withdraw(m.Id);
        if (abort.IsCancellationRequested)
        {
            return;
        }

        queuedByReroute.Add(m.Id);
        ledger.Record(m.Id, MutantStatus.Pending);
        ui?.ColdQueued(m);
        queue.Writer.TryWrite(m);
    }

    /// <summary>Every lane is done, so a reroute from here on sends its mutant at once.</summary>
    public void LanesDone()
    {
        lock (gate)
        {
            lanesDone = true;
        }
    }

    /// <summary>Nothing more is handed over.</summary>
    public void Complete()
    {
        lock (gate)
        {
            lanesDone = completed = true;
            queue.Writer.Complete();
        }
    }

    /// <summary>Why a warm reading sent <paramref name="mutantId"/> on; null when none did.</summary>
    public ColdReason? SentFor(int mutantId)
    {
        lock (gate)
        {
            return sent.TryGetValue(mutantId, out var why) ? why : null;
        }
    }

    /// <summary>Whether the second pass routed <paramref name="mutantId"/> cold, so no warm pass after the sweep reads
    /// it.</summary>
    public bool IsRerouted(int mutantId)
    {
        lock (gate)
        {
            return rerouted.Contains(mutantId);
        }
    }

    /// <summary>Whether a warm reading left <paramref name="mutantId"/> in enough doubt that its verdict is the whole
    /// suite's, and the history records it as cold. Not a warm-first survivor's: a cold run after a warm one is that
    /// route.</summary>
    public bool WholeSuiteDecides(int mutantId) => SentFor(mutantId) is { } why && why != ColdReason.WarmFirst;

    /// <summary>Every mutant <see cref="WholeSuiteDecides"/> holds for.</summary>
    public HashSet<int> DecidedByWholeSuite()
    {
        lock (gate)
        {
            return [.. sent.Where(kv => kv.Value != ColdReason.WarmFirst).Select(kv => kv.Key)];
        }
    }
}
