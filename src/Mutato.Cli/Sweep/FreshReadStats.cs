using System.Diagnostics;

namespace Mutato.Cli.Sweep;

/// <summary>
/// The readings the warm sweep made in a fresh worker beyond a mutant's first, by what sent it there. The lanes add
/// to these fields as they go, with <see cref="Interlocked"/> on the field itself; a suite's are read once its sweep
/// is over, and a run's are its suites' added up with <see cref="Plus"/>.
/// </summary>
internal struct FreshReadStats
{
    public HistoryReads History;
    public FirstTouchReads FirstTouch;
    public UnreachedReads Unreached;
    public CleanReplays Replay;
    public ColdTries Cold;
    public Redecides Redecided;

    /// <summary>The mutants these readings sent on to a cold full-suite run.</summary>
    public readonly int ToCold => History.KillsToCold + FirstTouch.ToCold + Unreached.ToCold
        + Unreached.FreshNeverToCold + Unreached.FirstFreshToCold + Replay.ToCold;

    public readonly FreshReadStats Plus(in FreshReadStats other) => new()
    {
        History = History.Plus(other.History),
        FirstTouch = FirstTouch.Plus(other.FirstTouch),
        Unreached = Unreached.Plus(other.Unreached),
        Replay = Replay.Plus(other.Replay),
        Cold = Cold.Plus(other.Cold),
        Redecided = Redecided.Plus(other.Redecided),
    };

    /// <summary>The lines a suite's sweep ends with, in the order it prints them. The re-decided kills say theirs as
    /// the warm lanes finish (<see cref="Redecides.Notes"/>).</summary>
    public readonly IEnumerable<string> Notes() =>
    [
        .. History.Notes(), .. FirstTouch.Notes(), .. Unreached.Notes(), .. Replay.Notes(), .. History.TrustedNotes(),
        .. Cold.Notes(),
    ];

    /// <summary>The run's totals of these on its trace span.</summary>
    public readonly void Tag(Activity run)
    {
        Cold.Tag(run);
        Unreached.Tag(run);
        FirstTouch.Tag(run);
    }

    /// <summary>Warm mutants read again in a fresh worker because the history saw them go the other way: last run's
    /// survivors killed now, and last run's kills surviving now. And kills taken as read, because the same test
    /// killed them last run.</summary>
    public struct HistoryReads
    {
        /// <summary>Kills of last run's survivors read again, and how many survived there.</summary>
        public int Survivors, SurvivorsOverturned;

        /// <summary>Survivors of last run's kills read again, how many were killed there, and how many of those kills
        /// nothing vouched for, so a cold full-suite run decides them.</summary>
        public int Kills, KillsOverturned, KillsToCold;

        /// <summary>Kills not read a second time: the same test killed them last run.</summary>
        public int Trusted;

        /// <summary>Survivors whose new and changed covering tests alone didn't decide them, so all of them ran.
        /// </summary>
        public int Widened;

        public readonly HistoryReads Plus(in HistoryReads o) => new()
        {
            Survivors = Survivors + o.Survivors,
            SurvivorsOverturned = SurvivorsOverturned + o.SurvivorsOverturned,
            Kills = Kills + o.Kills,
            KillsOverturned = KillsOverturned + o.KillsOverturned,
            KillsToCold = KillsToCold + o.KillsToCold,
            Trusted = Trusted + o.Trusted,
            Widened = Widened + o.Widened,
        };

        public readonly IEnumerable<string> Notes()
        {
            if (Survivors > 0)
            {
                yield return $"  history   : {Survivors} kill(s) of last run's survivors read again in a fresh worker; "
                    + $"{SurvivorsOverturned} survived there, a kill a lane's leftovers caused";
            }
            if (Kills > 0)
            {
                yield return $"  history   : {Kills} survivor(s) of last run's kills read again in a fresh worker; "
                    + $"{KillsOverturned} killed there, a survivor a cache in the warm worker hid"
                    + (KillsToCold > 0
                        ? $"; {KillsToCold} failed there with nothing to vouch for the kill (a test that also fails "
                        + "alone with no mutant active, no named test, a timeout or no answer), so a cold full-suite run "
                        + "decides them"
                        : "");
            }
        }

        public readonly IEnumerable<string> TrustedNotes()
        {
            if (Trusted > 0)
            {
                yield return $"  history   : {Trusted} kill(s) not read a second time in a fresh worker: the same test "
                    + "killed them last run";
            }
        }
    }

    /// <summary>First-touch survivors left warm, read again in a fresh worker with their file's tests.</summary>
    public struct FirstTouchReads
    {
        /// <summary>Survivors read, how many of them ran more tests than their own covering ones, how many still didn't
        /// run their own code there, how many were killed there, and how many of those kills nothing vouched for, so a
        /// cold full-suite run decides them.</summary>
        public int Reads, Widened, Never, Kills, ToCold;

        /// <summary>Reads whose kill was voided: the file's tests also failed in the read's order with no mutant
        /// active, so the warm pass stands.</summary>
        public int Voided;

        /// <summary>Survivors skipped without a fresh worker after their file's earlier reads yielded no kills.</summary>
        public int Shelved;

        public readonly FirstTouchReads Plus(in FirstTouchReads o) => new()
        {
            Reads = Reads + o.Reads,
            Widened = Widened + o.Widened,
            Never = Never + o.Never,
            Kills = Kills + o.Kills,
            ToCold = ToCold + o.ToCold,
            Voided = Voided + o.Voided,
            Shelved = Shelved + o.Shelved,
        };

        public readonly IEnumerable<string> Notes()
        {
            if (Reads > 0)
            {
                yield return $"  1st-touch : {Reads} survivor(s) among the first-touch mutants left warm read again "
                    + $"in a fresh worker with their file's tests ({Widened} more than their own "
                    + $"covering tests); {Kills} killed there"
                    + (ToCold > 0
                        ? $", {ToCold} with nothing to vouch for the kill, so a cold full-suite run decides them"
                        : "")
                    + (Voided > 0
                        ? $"; {Voided} voided, their file's tests failing in that order with no mutant active too"
                        : "")
                    + (Never > 0
                        ? $"; {Never} didn't run their own code there"
                        : "")
                    + (Shelved > 0
                        ? $"; {Shelved} not tried, their files shelved after repeated misses or a failed file control"
                        : "")
                    + "; the rest stay unverified";
            }
            else if (Shelved > 0)
            {
                yield return $"  1st-touch : {Shelved} survivor(s) among the first-touch mutants left warm not tried, "
                    + "their files shelved after repeated misses or a failed file control"
                    + (Voided > 0
                        ? $" ({Voided} voided, their file's tests failing in that order with no mutant active too)"
                        : "")
                    + "; they stay unverified";
            }
        }

        public readonly void Tag(Activity run)
        {
            run.SetTag("first_touch_reads", Reads);
            run.SetTag("first_touch_read_killed", Kills);
            run.SetTag("first_touch_read_shelved", Shelved);
        }
    }

    /// <summary>Warm survivors read again in a fresh worker because their own point didn't run in some or all of their
    /// passing tests.</summary>
    public struct UnreachedReads
    {
        /// <summary>Survivors read again, how many of them never ran their point at all, how many still didn't in the
        /// fresh worker, how many were killed there, and how many of those kills nothing vouched for, so a cold run
        /// decides them.</summary>
        public int Rechecks, Never, FreshNever, Overturned, ToCold;

        /// <summary>Of those that didn't run it in the fresh worker either, the ones that passed there, so a cold run
        /// decides them too; and survivors that never ran their point in their first run, already in a fresh worker,
        /// sent to a cold run.</summary>
        public int FreshNeverToCold, FirstFreshToCold;

        public readonly UnreachedReads Plus(in UnreachedReads o) => new()
        {
            Rechecks = Rechecks + o.Rechecks,
            Never = Never + o.Never,
            FreshNever = FreshNever + o.FreshNever,
            Overturned = Overturned + o.Overturned,
            ToCold = ToCold + o.ToCold,
            FreshNeverToCold = FreshNeverToCold + o.FreshNeverToCold,
            FirstFreshToCold = FirstFreshToCold + o.FirstFreshToCold,
        };

        public readonly IEnumerable<string> Notes()
        {
            if (Rechecks > 0)
            {
                yield return $"  unreached : {Rechecks} survivor(s) whose own code didn't run in their warm run "
                    + $"({Never} in none of their tests, {Rechecks - Never} in only "
                    + "some: a cache in the worker answered first) read again in a fresh worker; "
                    + $"{Overturned} killed there"
                    + (ToCold > 0
                        ? $", {ToCold} with nothing to vouch for the kill, so a cold full-suite run decides them"
                        : "")
                    + (FreshNever > 0 ? $"; {FreshNever} didn't run it there either" : "")
                    + (FreshNeverToCold > 0
                        ? $", {FreshNeverToCold} of them passing, so a cold full-suite run decides them "
                        + "(their covering tests aren't the ones that reach it)"
                        : "");
            }
            if (FirstFreshToCold > 0)
            {
                yield return $"  unreached : {FirstFreshToCold} survivor(s) whose own code didn't run in any of "
                    + "their tests in a fresh worker, so a cold full-suite run decides them (their covering tests aren't "
                    + "the ones that reach it)";
            }
        }

        public readonly void Tag(Activity run)
        {
            run.SetTag("unreached_rechecks", Rechecks);
            run.SetTag("unreached_killed", Overturned);
            run.SetTag("unreached_fresh_never_cold", FreshNeverToCold + FirstFreshToCold);
        }
    }

    /// <summary>Warm kills whose failing test ran again in the same worker with no mutant active.</summary>
    public struct CleanReplays
    {
        /// <summary>Kills replayed, how many failed again there (the worker replaced and the mutant re-decided fresh),
        /// how many of those survived in the fresh worker, and the workers replaced after a mutant left its own killer
        /// failing.</summary>
        public int Replays, Fails, Overturned, Recycles;

        /// <summary>Kills not replayed because the same test killed them last run, and tests that failed run twice
        /// alone with no mutant active, so their kills aren't replayed.</summary>
        public int Trusted, Unreplayable;

        /// <summary>Re-decided fresh after a failed replay, whose covering tests all passed there, so a cold full-suite
        /// run decides between an earlier mutant's leftovers and state the mutant builds up itself.</summary>
        public int ToCold;

        /// <summary>Lane time the replays took.</summary>
        public long Ms;

        public readonly CleanReplays Plus(in CleanReplays o) => new()
        {
            Replays = Replays + o.Replays,
            Fails = Fails + o.Fails,
            Overturned = Overturned + o.Overturned,
            Recycles = Recycles + o.Recycles,
            Trusted = Trusted + o.Trusted,
            Unreplayable = Unreplayable + o.Unreplayable,
            ToCold = ToCold + o.ToCold,
            Ms = Ms + o.Ms,
        };

        public readonly IEnumerable<string> Notes()
        {
            if (Replays > 0)
            {
                yield return $"  replay    : {Replays} kill(s) replayed their failing test with no mutant active in the "
                    + $"same worker ({Ms / 1000.0:0.0}s of lane time)"
                    + (Fails > 0
                        ? $"; {Fails} failed there too, so the worker was replaced and the mutant re-decided "
                        + "in a fresh one"
                        + (Overturned > 0
                            ? $", where {Overturned} survived (kills an earlier mutant's leftovers caused)"
                            : "")
                        + (ToCold > 0
                            ? $"; {ToCold} passed every covering test there, which an earlier mutant's "
                            + "leftovers and state the mutant builds up over the whole suite both explain, so a cold "
                            + "full-suite run decides them"
                            : "")
                        : "")
                    + (Recycles > 0
                        ? $"; {Recycles} worker(s) replaced after a mutant left its own killer failing"
                        : "")
                    + (Unreplayable > 0
                        ? $"; {Unreplayable} test(s) failed run twice alone with no mutant active, so their "
                        + "kills were not replayed"
                        : "");
            }
            if (Trusted > 0)
            {
                yield return $"  history   : {Trusted} kill(s) not replayed: the same test killed them last run";
            }
        }
    }

    /// <summary>Cold mutants tried with one test alone in a fresh worker before a full-suite run: last run's killer,
    /// or a likely killer the cold probe picked.</summary>
    public struct ColdTries
    {
        /// <summary>Killed by last run's killer alone, and those it didn't kill, so the suite decided them.</summary>
        public int KnownKills, KnownMisses;

        /// <summary>Killed by the probe, those it tried and couldn't kill, and those it didn't try because too many
        /// before them missed.</summary>
        public int ProbeKills, ProbeMisses, ProbeShelved;

        /// <summary>Tests that failed alone with no mutant active, so their failures decided nothing.</summary>
        public int KillersUntrusted;

        public readonly ColdTries Plus(in ColdTries o) => new()
        {
            KnownKills = KnownKills + o.KnownKills,
            KnownMisses = KnownMisses + o.KnownMisses,
            ProbeKills = ProbeKills + o.ProbeKills,
            ProbeMisses = ProbeMisses + o.ProbeMisses,
            ProbeShelved = ProbeShelved + o.ProbeShelved,
            KillersUntrusted = KillersUntrusted + o.KillersUntrusted,
        };

        public readonly IEnumerable<string> Notes()
        {
            if (KnownKills + KnownMisses > 0)
            {
                yield return $"  history   : {KnownKills} cold mutant(s) killed by last run's killer alone, without a "
                    + "full-suite run"
                    + (KnownMisses > 0 ? $"; {KnownMisses} not, so the suite decided them" : "");
            }
            if (ProbeKills + ProbeMisses > 0)
            {
                yield return $"  cold probe: {ProbeKills} cold mutant(s) killed by a likely killer alone in a fresh "
                    + "worker, without a full-suite run"
                    + (ProbeMisses > 0 ? $"; {ProbeMisses} not, so the suite decided them" : "")
                    + (ProbeShelved > 0 ? $"; {ProbeShelved} not tried, since most tries had missed" : "");
            }
            if (KillersUntrusted > 0)
            {
                yield return $"  killers   : {KillersUntrusted} test(s) fail alone with no mutant active, so their "
                    + "failures in a fresh worker decided nothing";
            }
        }

        public readonly void Tag(Activity run)
        {
            run.SetTag("known_kills", KnownKills);
            run.SetTag("known_kill_misses", KnownMisses);
            run.SetTag("probe_kills", ProbeKills);
            run.SetTag("probe_misses", ProbeMisses);
            run.SetTag("probe_shelved", ProbeShelved);
            run.SetTag("untrusted_killers", KillersUntrusted);
        }
    }

    /// <summary>Kills re-decided in a fresh worker because their failure looked like another mutant's doing.</summary>
    public struct Redecides
    {
        /// <summary>Kills whose first reading failed on an exception an earlier mutant threw (see
        /// <c>CarriedExceptions</c>), and how many of those survived in the fresh worker.</summary>
        public int Carried, CarriedOverturned;

        /// <summary>Kills that failed the same test with the same message as another mutant's kill, in another file or
        /// the same worker, and how many of those survived in the fresh worker.</summary>
        public int Shared, SharedOverturned;

        public readonly Redecides Plus(in Redecides o) => new()
        {
            Carried = Carried + o.Carried,
            CarriedOverturned = CarriedOverturned + o.CarriedOverturned,
            Shared = Shared + o.Shared,
            SharedOverturned = SharedOverturned + o.SharedOverturned,
        };

        /// <summary>The lines the warm lanes end with. <paramref name="suspects"/> are the earlier kills with a
        /// repeated failure, re-decided after the sweep; <paramref name="stoppedAfter"/>, the checks after which the
        /// repeated-failure check stopped, having overturned none.</summary>
        public readonly IEnumerable<string> Notes(int suspects, int? stoppedAfter)
        {
            if (Carried > 0)
            {
                yield return $"  note      : {Carried} kill(s) failed on an exception carried over from an earlier "
                    + "mutant in the same worker (a cached Lazy<T>, a faulted Task) and were re-decided in a fresh "
                    + $"worker; {CarriedOverturned} of them survived there.";
            }
            if (Shared > 0)
            {
                yield return $"  note      : {Shared} kill(s) failed the same test with the same message as another "
                    + "mutant's kill, in another file or the same worker, and were re-decided in a fresh worker; "
                    + $"{SharedOverturned} of them survived there"
                    + (suspects == 0
                        ? ""
                        : $", so {suspects} earlier kill(s) with those failures are re-decided after the sweep")
                    + (stoppedAfter is { } checks
                        ? $"; stopped after {checks} checks with none overturned (MUTATO_SHARED_FAILURES=0 turns the "
                        + "check off, =1 on for any host)."
                        : ".");
            }
        }
    }
}
