using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Sweep;
using HistoryPb = Mutato.Cli.HistoryProto;

namespace Mutato.Cli.History;

/// <summary>How a mutant was decided: the route its verdict came from.</summary>
internal enum HistoryRoute : byte
{
    None = 0,
    /// <summary>Warm, on its covering tests.</summary>
    Warm = 1,
    /// <summary>Warm on its named tests, then cold if it got through them.</summary>
    WarmFirst = 2,
    /// <summary>A cold one-shot against the whole suite.</summary>
    Cold = 3,
}

/// <summary>What a run concluded about a mutant: a kill a test scored, a kill by hanging (a timeout or a run
/// that never answered — inferred, never watched), or a survivor.</summary>
internal enum HistoryVerdict : byte
{
    Killed = 0,
    Survived = 1,
    Hung = 2,
}

/// <summary>The run that last observed an entry: the commit it ran at (empty outside git), the
/// <see cref="VerdictEpoch"/> engine it decided under, the warm host, and the <see cref="RunHistory.Fingerprint"/> of the suite's test names. One history file is shared by
/// every worktree of a clone, so its entries come from runs on different commits and branches, and each says
/// which. <see cref="TimeoutSec"/> is the --timeout ceiling a hang was inferred against (0 when unknown).
/// <see cref="Setup"/> names the test project, the target framework the tests ran against and the configuration
/// (<see cref="RunHistory.SetupOf"/>): the file is keyed by the target project alone, so it serves them all.</summary>
internal sealed record HistorySource(string Commit, string Engine, string Host, uint Suite, int TimeoutSec = 0,
    string Setup = "");

/// <summary>What a run learned of one suite besides its verdicts, folded into the history under that suite's setup:
/// its second unmutated pass (<see cref="RecheckMemory.Fold"/>) and the memory it measured
/// (<see cref="MemoryRecord.Fold"/>), each null when the run has none.</summary>
internal sealed record SuiteObservation(RecheckObservation? Recheck, MemoryRecord? Memory);

/// <summary>How a run decides a mutant, as the history keys it (<see cref="RunHistory.CanReuse"/>): its covering key, its
/// route, the suite's fingerprint, its setup and its host, and <see cref="Setups"/>, every setup that decides it
/// (<see cref="RunHistory.SetupsKey"/>; one suite's own setup when only it does). Several suites' decisions combine
/// into one (<see cref="RunHistory.Decided"/>, ADR 0002).</summary>
internal readonly record struct SuiteDecision(uint Covering, HistoryRoute Route, uint Suite, string Setup, string Host)
{
    public string Setups
    {
        get => field ?? Setup;
        init;
    }
}

/// <summary>
/// One mutant's record in the run history. <see cref="Killer"/> is the <see cref="RunHistory.NameHash"/> of the
/// test that scored a kill. <see cref="Covering"/> is what decided it (<see cref="RunHistory.Covering"/>): its covering
/// tests by name and code, and the code of its own member. <see cref="Streak"/> counts the runs
/// in a row that observed this verdict, and <see cref="Flips"/> the times an observation changed it: a mutant that
/// has flipped is never reused. <see cref="KillerFailedAlone"/>: the killer was tried alone in a fresh worker and
/// didn't kill, so the next run doesn't try it alone again. <see cref="Source"/>, <see cref="SeenDay"/> and
/// <see cref="SeenRun"/> say which run last observed it and when. <see cref="HangOverrun"/>, for a hang, is the least
/// <see cref="RunHistory.Overrun"/> any hang of its current streak read. <see cref="FirstTouch"/> is set when
/// a second unmutated pass found it first-touch only: the <see cref="RunHistory.FirstTouchKey"/> that holds under.
/// <see cref="Sources"/> names every run setup that decided it when more than one did (a survivor of several suites, ADR
/// 0002), sorted by setup, <see cref="Source"/> first; null when one did.
/// <see cref="Tests"/> are the covering tests a warm survivor of one suite has survived, and <see cref="Member"/> its
/// member's code (<see cref="RunHistory.MemberKey"/>), which a later run compares test by test
/// (<see cref="RunHistory.CanCompareTests"/>); null for anything else.
/// </summary>
internal sealed record HistoryEntry(
    HistoryVerdict Verdict,
    uint? Killer = null,
    HistoryRoute Route = HistoryRoute.None,
    uint? Covering = null,
    int Streak = 1,
    int Flips = 0,
    bool KillerFailedAlone = false,
    HistorySource? Source = null,
    int SeenDay = 0,
    uint SeenRun = 0,
    int HangOverrun = 0,
    uint? FirstTouch = null,
    IReadOnlyList<HistorySource>? Sources = null,
    TestSet? Tests = null,
    uint? Member = null)
{
    public const int MaxCount = 15;

    /// <summary>On an observation, never in the file: a survivor that ran only its new or changed covering tests this
    /// time. Its record keeps the age of the entry it adds to, the last time it ran them all, so what bounds how long a
    /// verdict goes unchecked (<see cref="RunHistory.RecheckTurn"/>, <see cref="RunHistory.DueRefresh"/>,
    /// <see cref="RunHistory.RetainDays"/>) counts from there.</summary>
    public bool Narrowed
    {
        get; init;
    }

    /// <summary>The largest <see cref="HangOverrun"/> kept: anything past it is as unambiguous as it.</summary>
    public const int MaxOverrun = 255;
}

/// <summary>What reuse did in one run, for the summary and the trust banner: verdicts taken from the history,
/// and the re-checked slice with how many of it disagreed. <paramref name="Undecided"/> were re-checked too but ended
/// with no verdict to compare, so they are in neither count. <paramref name="Narrowed"/> survived with only their new
/// or changed covering tests run, the history standing for the rest.</summary>
internal sealed record ReuseSummary(
    int Survivors,
    int Hangs,
    int Rechecked,
    int Disagreed,
    int Undecided = 0,
    int Narrowed = 0)
{
    public int Total => Survivors + Hangs;

    /// <summary>What the re-checked slice said of the history, for the console.</summary>
    public string RecheckOutcome =>
        (Disagreed > 0 ? $"{Disagreed} disagreed, and won't be reused again"
            : Rechecked == 0 ? "none reached a verdict to compare"
                : Undecided > 0 ? $"{Rechecked} agreed with the history"
                    : "all agreed with the history")
        + (Undecided > 0 && Rechecked > 0 ? $"; {Undecided} reached no verdict to compare" : "");
}

/// <summary>
/// What earlier runs learned about each mutant: its verdict, the test that killed it, how it was decided and how
/// steady that has been. A run reads it to try known killers first and writes what it observed back at the
/// end.
/// <para>
/// The file is protobuf (<c>Protos/run_history.proto</c>), read and written through generated code, so it needs
/// no reflection. It lives in the user's cache (<see cref="HistoryStore"/>) and is shared by every worktree of a
/// clone, so a run never replaces it: it merges what it observed in, and entries no run has observed for
/// <see cref="RetainDays"/> days age out. Mutants are named by an 8-byte hash of their <see cref="MutantKeys"/>
/// key, tests by a 4-byte hash of their display name — never their uid, which can carry the checkout path. A
/// test-name collision only proposes an extra test to try; a run never decides anything on a name alone.
/// </para>
/// </summary>
internal sealed class RunHistory
{
    private const uint FormatVersion = 1;

    /// <summary>How long an entry no run has observed is kept: long enough for a branch left for a few weeks,
    /// short enough that code long gone stops taking space.</summary>
    public const int RetainDays = 90;

    /// <summary>One run in this many re-checks each reusable verdict instead of reusing it, rotating so every
    /// one is seen again within that many runs.</summary>
    public const int RecheckEvery = 20;

    /// <summary>Days after which a reused verdict is worth a full run (one without <c>--reuse</c>). Reuse can't see package
    /// versions, files a test reads or code outside the project, and the rotating re-check only bounds staleness in
    /// runs, so a history run rarely can carry verdicts long after those have moved.</summary>
    public const int RefreshDays = 30;

    /// <summary>Hangs in a row before a hang is reused: a mutant that hung in the last three and never flipped almost
    /// always hangs again or is killed.</summary>
    public const int HangStreakToReuse = 3;

    /// <summary>Hangs in a row before an unambiguous hang is reused: one whose every reading in the streak ran
    /// at least <see cref="UnambiguousOverrun"/> times what the limit that ended it covers, or crashed the worker on its
    /// own.</summary>
    public const int UnambiguousHangStreakToReuse = 2;

    /// <summary>How many times its tests' own time a hang must have run, in each reading, to be reused after
    /// <see cref="UnambiguousHangStreakToReuse"/> runs rather than <see cref="HangStreakToReuse"/>: the whole
    /// covering set's for a run that used its whole budget, the slowest test's for one that went silent, the overstaying
    /// test's for one cut off on a single test (<see cref="WarmKills.HardKillOverrun"/>). A busy machine fakes a hang
    /// by slowing an innocent run past its budget, and the slowdowns <see cref="SweepBudget"/> and
    /// <see cref="ColdBudget"/> allow for stop well short of it.</summary>
    public const int UnambiguousOverrun = 5;

    public Dictionary<ulong, HistoryEntry> Entries
    {
        get;
    } = new();

    /// <summary>What the second unmutated pass found, per build of the tests (<see cref="RecheckMemory"/>).
    /// </summary>
    public List<RecheckRecord> Rechecks
    {
        get; init;
    } = new();

    /// <summary>What runs measured of their test processes' memory, one record per setup (<see cref="MemoryPlan"/>).
    /// </summary>
    public List<MemoryRecord> Memory
    {
        get; init;
    } = new();

    /// <summary>How many runs have written this history; the next run's turn in the <see cref="RecheckEvery"/> rotation.
    /// </summary>
    public uint Runs
    {
        get; init;
    }

    /// <summary>Several targets' histories read as one run's (ADR 0002): every entry, every recheck and memory record,
    /// and the largest of their run counts, whose rotation decides which verdicts are re-checked. Each file's entries are
    /// moved onto that count (their <see cref="HistoryEntry.SeenRun"/> shifted up by the difference), so how many runs ago
    /// each was last seen, which the re-check backstop reads, is what its own file says. Saving reads each file afresh,
    /// so what is written back counts from that file's own runs. A key two files share (a
    /// linked file at the same depth in both targets) goes by <paramref name="owner"/>: a key one of the run's mutants
    /// has is read only from that mutant's target's file (the index in <paramref name="files"/>), and from no other,
    /// even when its own file has no entry; any other key is the first file's. One file is itself.</summary>
    public static RunHistory Union(IReadOnlyList<RunHistory> files, IReadOnlyDictionary<ulong, int>? owner = null)
    {
        if (files.Count == 1)
        {
            return files[0];
        }

        var runs = files.Max(f => f.Runs);
        var union = new RunHistory
        {
            Runs = runs,
            // A recheck record's age is counted in its file's runs too.
            Rechecks = files.SelectMany(f => f.Rechecks.Select(r => r with { SeenRun = r.SeenRun + (runs - f.Runs) }))
                .ToList(),
            Memory = files.SelectMany(f => f.Memory).ToList(),
        };
        for (var k = 0; k < files.Count; k++)
        {
            var shift = runs - files[k].Runs;
            foreach (var (key, entry) in files[k].Entries)
            {
                if (owner is not null && owner.TryGetValue(key, out var own) && own != k)
                {
                    continue;
                }
                union.Entries.TryAdd(key, shift == 0 ? entry : entry with { SeenRun = entry.SeenRun + shift });
            }
        }
        return union;
    }

    /// <summary>Today on <paramref name="time"/> as <see cref="HistoryEntry.SeenDay"/> counts it: whole days since
    /// 1970-01-01, UTC.</summary>
    public static int Today(TimeProvider time) => (int)(time.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalDays;

    /// <summary>A missing file is an empty history; so is an unreadable one, said once on <paramref name="diag"/>. The
    /// history only ever saves work, so it never fails a run.</summary>
    public static RunHistory Load(string path, TextWriter diag)
    {
        if (!File.Exists(path))
        {
            return new RunHistory();
        }

        try
        {
            HistoryPb.HistoryFile file;
            // Delete sharing lets a run that holds the store's lock move a new file over this path while another run,
            // which reads without the lock, still has the old one open. Windows refuses the move otherwise.
            using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                file = HistoryPb.HistoryFile.Parser.ParseFrom(s);
            }
            if (file.Version != FormatVersion)
            {
                diag.WriteLine($"  history   : {path} is not a history this mutato can read; starting without it");
                return new RunHistory();
            }

            // A host recorded under an old spelling (tunit-runner) is the same host: its verdicts stay reusable.
            var sources = file.Sources.Select(
                    x => new HistorySource(x.Commit, x.Engine, TestHostRegistry.Canonical(x.Host), x.Suite,
                        (int)x.TimeoutSec, x.Setup))
                .ToArray();
            var tests = file.Tests.ToArray();
            var testSets = file.TestSets.Select(runs => TestSet.Packed(tests, runs.ToByteArray())).ToArray();
            var history = new RunHistory
            {
                Runs = file.Runs,
                Rechecks = file.Rechecks.Select(r => new RecheckRecord(r.Build, r.Engine, TestHostRegistry.Canonical(
                    r.Host), r.Setup,
                    (int)Math.Min(r.CleanStreak, HistoryEntry.MaxCount), r.Failed, r.SeenRun, (int)r.SeenDay,
                    r.FirstTouch.ToArray())).ToList(),
                // An old record has only lane_bytes, a worst lane's size, and no lane size is read from it: the next
                // run sizes its lanes from its own coverage pass.
                Memory = file.Memory.Select(m => new MemoryRecord(m.Setup, m.Heaviest,
                    (long)Math.Min(m.LaneReachBytes, long.MaxValue), (long)Math.Min(m.ColdBytes, long.MaxValue),
                    (int)m.SeenDay)).ToList(),
            };
            foreach (var e in file.Entries)
            {
                var verdict = (HistoryVerdict)e.Verdict;
                var route = (HistoryRoute)e.Route;
                // A value a later mutato added: this one can't act on the entry, so it passes it by.
                if (!Enum.IsDefined(verdict) || !Enum.IsDefined(route))
                {
                    continue;
                }

                history.Entries[e.Key] = new HistoryEntry(
                    verdict,
                    e.HasKiller ? e.Killer : null,
                    route,
                    e.HasCovering ? e.Covering : null,
                    Streak: (int)Math.Min(e.Streak, HistoryEntry.MaxCount),
                    Flips: (int)Math.Min(e.Flips, HistoryEntry.MaxCount),
                    KillerFailedAlone: e.KillerFailedAlone,
                    Source: e.Source >= 1 && e.Source <= sources.Length ? sources[e.Source - 1] : null,
                    SeenDay: (int)e.SeenDay,
                    SeenRun: e.SeenRun,
                    HangOverrun: (int)Math.Min(e.HangOverrun, HistoryEntry.MaxOverrun),
                    FirstTouch: e.HasFirstTouch ? e.FirstTouch : null,
                    Sources: e.Sources.Count > 1 && e.Sources.All(i => i >= 1 && i <= sources.Length)
                        ? e.Sources.Select(i => sources[i - 1]).ToList()
                        : null,
                    Tests: e.Tests >= 1 && e.Tests <= testSets.Length ? testSets[e.Tests - 1] : null,
                    Member: e.HasMember ? e.Member : null);
            }
            return history;
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or IOException or UnauthorizedAccessException)
        {
            diag.WriteLine($"  history   : {path} could not be read ({ex.Message}); starting without it");
            return new RunHistory();
        }
    }

    public void Write(string path)
    {
        var file = new HistoryPb.HistoryFile { Version = FormatVersion, Runs = Runs };
        var sourceIndex = new Dictionary<HistorySource, uint>();

        uint IndexOf(HistorySource src)
        {
            if (!sourceIndex.TryGetValue(src, out var index))
            {
                file.Sources.Add(new HistoryPb.Source
                {
                    Commit = src.Commit,
                    Engine = src.Engine,
                    Host = src.Host,
                    Suite = src.Suite,
                    TimeoutSec = (uint)Math.Max(src.TimeoutSec, 0),
                    Setup = src.Setup,
                });
                sourceIndex[src] = index = (uint)file.Sources.Count;
            }
            return index;
        }

        var entries = Entries.OrderBy(e => e.Key).ToList();
        var testSets = new TestSetTable(entries.Select(e => e.Value.Tests).OfType<TestSet>());
        file.Tests.AddRange(testSets.Keys);
        file.TestSets.AddRange(testSets.Sets.Select(runs => ByteString.CopyFrom(runs)));
        foreach (var (key, e) in entries)
        {
            var source = e.Source is { } src ? IndexOf(src) : 0;

            var entry = new HistoryPb.Entry
            {
                Key = key,
                Verdict = (HistoryPb.Verdict)e.Verdict,
                Route = (HistoryPb.Route)e.Route,
                Streak = (uint)Math.Clamp(e.Streak, 0, HistoryEntry.MaxCount),
                Flips = (uint)Math.Clamp(e.Flips, 0, HistoryEntry.MaxCount),
                KillerFailedAlone = e.KillerFailedAlone,
                Source = source,
                SeenDay = (uint)Math.Max(e.SeenDay, 0),
                SeenRun = e.SeenRun,
                HangOverrun = (uint)Math.Clamp(e.HangOverrun, 0, HistoryEntry.MaxOverrun),
            };
            if (e.Killer is { } k)
            {
                entry.Killer = k;
            }
            if (e.Covering is { } c)
            {
                entry.Covering = c;
            }
            if (e.FirstTouch is { } ft)
            {
                entry.FirstTouch = ft;
            }
            if (e.Sources is { Count: > 1 } several)
            {
                entry.Sources.AddRange(several.Select(IndexOf));
            }
            if (e.Tests is { } survived)
            {
                entry.Tests = (uint)testSets.IndexOf(survived) + 1;
            }
            if (e.Member is { } member)
            {
                entry.Member = member;
            }
            file.Entries.Add(entry);
        }
        foreach (var r in Rechecks)
        {
            var recheck = new HistoryPb.Recheck
            {
                Build = r.Build,
                Engine = r.Engine,
                Host = r.Host,
                Setup = r.Setup,
                CleanStreak = (uint)Math.Clamp(r.CleanStreak, 0, HistoryEntry.MaxCount),
                Failed = r.Failed,
                SeenRun = r.SeenRun,
                SeenDay = (uint)Math.Max(r.SeenDay, 0),
            };
            recheck.FirstTouch.AddRange(r.FirstTouch);
            file.Rechecks.Add(recheck);
        }
        foreach (var m in Memory)
        {
            file.Memory.Add(new HistoryPb.Memory
            {
                Setup = m.Setup,
                Heaviest = m.Heaviest,
                LaneReachBytes = (ulong)Math.Max(m.LaneBytes, 0),
                ColdBytes = (ulong)Math.Max(m.ColdBytes, 0),
                SeenDay = (uint)Math.Max(m.SeenDay, 0),
            });
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.Write(path, file.WriteTo);
    }

    /// <summary>The next history: <paramref name="observed"/> folded into this one (see <see cref="Observe"/>), each
    /// stamped with <paramref name="source"/> and <paramref name="today"/>. Nothing else is dropped except entries no
    /// run has observed for <see cref="RetainDays"/> days: other worktrees, on other branches, share this file, so a
    /// mutant this run didn't see may be one another branch still has. <paramref name="suites"/> are what the run
    /// learned of each of its suites, the first suite first, each folded in under its own setup.
    /// <paramref name="firstTouchKeys"/> is each observed mutant's <see cref="FirstTouchKey"/> under this run: an
    /// observation without a first-touch mark keeps the one the history holds while it still matches, since a
    /// run that read the file before another run's pass marked the mutant couldn't carry that mark itself. <paramref name="reusedMarks"/> are the marks for
    /// mutants whose verdicts this run reused, by key. An observation that names its own
    /// <see cref="HistoryEntry.Source"/> keeps it (a run with several suites, ADR 0002, observes each mutant under the
    /// suite that decided it); <paramref name="source"/> stamps the rest. A
    /// <see cref="HistoryEntry.Narrowed"/> one keeps the age of the entry already here, and is left out when that has
    /// aged out.</summary>
    public RunHistory Next(IReadOnlyDictionary<ulong, HistoryEntry> observed, HistorySource source, int today,
        IReadOnlyList<SuiteObservation>? suites = null, IReadOnlyDictionary<ulong, uint>? firstTouchKeys = null,
        IReadOnlyDictionary<ulong, uint>? reusedMarks = null)
    {
        var rechecks = Rechecks;
        var memories = Memory;
        // Folded once even with no suite, which ages out the records no run has refreshed.
        foreach (var suite in suites is { Count: > 0 } ? suites : [new SuiteObservation(null, null)])
        {
            rechecks = RecheckMemory.Fold(rechecks, suite.Recheck, Runs, today);
            memories = MemoryRecord.Fold(memories, suite.Memory, today);
        }
        var next = new RunHistory
        {
            Runs = Runs + 1,
            Rechecks = rechecks,
            Memory = memories,
        };
        foreach (var (k, v) in Entries)
        {
            if (today - v.SeenDay <= RetainDays)
            {
                next.Entries[k] = v;
            }
        }
        foreach (var (k, now) in observed)
        {
            var before = Entries.GetValueOrDefault(k);
            var by = now.Source ?? source;
            if (now.Narrowed && !next.Entries.ContainsKey(k))
            {
                continue;
            }
            var (day, run) = now.Narrowed ? (before!.SeenDay, before.SeenRun) : (today, Runs);
            var entry = Observe(before, now with { Source = by, SeenDay = day, SeenRun = run, Narrowed = false });
            if (entry.FirstTouch is null && before?.FirstTouch is { } kept && firstTouchKeys is not null
                && firstTouchKeys.TryGetValue(k, out var key) && MarkedFirstTouch(
                    before,
                    key,
                    by.Host,
                    by.Setup))
            {
                entry = entry with { FirstTouch = kept };
            }
            next.Entries[k] = entry;
        }
        // A reused verdict isn't observed, so its entry carries over as it was; a first-touch mark this run found for it
        // goes on it all the same, or a later run whose pass misses the mutant would route it warm.
        foreach (var (k, mark) in reusedMarks ?? new Dictionary<ulong, uint>())
        {
            // Only on an entry this run's engine, host and setup wrote: another worktree may have written the entry since
            // this run read it, and a mark found under one setup says nothing about another.
            if (!observed.ContainsKey(k) && next.Entries.TryGetValue(k, out var kept) && kept.FirstTouch != mark
                && kept.Source is { } src && DecidedUnder(src, source.Host, source.Setup))
            {
                next.Entries[k] = kept with { FirstTouch = mark };
            }
        }
        return next;
    }

    /// <summary>What this run saw, folded into what the history knew: the streak grows while the verdict holds. Moving
    /// between survived and killed under the same covering tests counts a flip, and a change to those tests forgets
    /// earlier flips; a kill that hung one run and failed a test the next is still a kill,
    /// so it only restarts the streak. A kill's streak counts kills a named test scored, whichever test: which covering
    /// test fails first changes between identical runs, and the verdict is a kill either way. A kill no test was named
    /// for restarts it. A hang's streak keeps the least overrun any of its readings had.</summary>
    public static HistoryEntry Observe(HistoryEntry? before, HistoryEntry now)
    {
        if (before is null)
        {
            return now;
        }

        // Only a run under the same conditions extends it: three hangs at --timeout 10 say nothing about 30, nor do
        // runs under other covering tests or another setup.
        var extends = before.Verdict == now.Verdict && SameTests(before, now)
            && (now.Verdict != HistoryVerdict.Hung || before.Source?.TimeoutSec == now.Source?.TimeoutSec)
            && (now.Verdict != HistoryVerdict.Killed || (now.Killer is not null && before.Killer is not null));
        return now with
        {
            Streak = extends ? Math.Min(before.Streak + 1, HistoryEntry.MaxCount) : 1,
            // A verdict that moved with its covering tests (a test added that kills it, one weakened that no longer
            // does) is explained by that change; only one that moved under the same tests and code is a flip. And
            // flips seen under other covering tests say nothing about how these decide it, so a change forgets them.
            // A route change is such a change, and a cold or warm-first mutant's tests are the whole suite: they
            // share one covering key, and the suite fingerprint is what moves.
            Flips = !SameTests(before, now)
                ? 0
                : Math.Min(before.Flips + (IsFlip(before, now) ? 1 : 0), HistoryEntry.MaxCount),
            HangOverrun = extends && now.Verdict == HistoryVerdict.Hung
                ? Math.Min(before.HangOverrun, now.HangOverrun)
                : now.HangOverrun,
        };
    }

    /// <summary>How many whole times <paramref name="expectedMs"/> a hang's reading of <paramref name="millis"/> ran:
    /// how much a busy machine would have had to slow an innocent run to fake it. 0 when the expected time is
    /// unknown, which never counts as unambiguous.</summary>
    public static int Overrun(long millis, long expectedMs) =>
        expectedMs <= 0 || millis <= 0 ? 0 : (int)Math.Min(millis / expectedMs, HistoryEntry.MaxOverrun);

    /// <summary>Whether <paramref name="now"/> moved between survived and killed from <paramref name="before"/> under the
    /// same covering tests and code, route, engine, host and setup: nothing that decides the mutant changed, so one of
    /// the two runs was decided by something else (a flaky test, a worker's leftovers). A hang and a kill are
    /// both kills here. <paramref name="now"/> needs its <see cref="HistoryEntry.Source"/>.</summary>
    public static bool IsFlip(HistoryEntry before, HistoryEntry now) =>
        SameTests(before, now)
        && (before.Verdict == HistoryVerdict.Survived) != (now.Verdict == HistoryVerdict.Survived);

    /// <summary>Whether two observations were decided the same way: same covering tests and route, the same suite for a
    /// mutant any test can reach, and the same engine, host and setup. It compares the two runs' engines with
    /// each other, not with this run's, so it doesn't use <see cref="DecidedUnder"/>.</summary>
    private static bool SameTests(HistoryEntry before, HistoryEntry now) =>
        before.Covering == now.Covering
        && before.Route == now.Route
        && (now.Route == HistoryRoute.Warm || before.Source?.Suite == now.Source?.Suite)
        && before.Source?.Engine == now.Source?.Engine
        && before.Source?.Host == now.Source?.Host
        && before.Source?.Setup == now.Source?.Setup
        && SetupsOf(before) == SetupsOf(now);

    /// <summary>Whether a verdict can stand for this run without running the mutant. A kill a test scored never does: a
    /// wrong kill inflates the score where a wrong survivor understates it, and running its killer first makes seeing it
    /// again cheap. A survivor needs to have survived last run; one whose covering tests can be compared one by one
    /// goes by <see cref="CanCompareTests"/> instead. A hang needs
    /// <see cref="HangStreakToReuse"/> in a row, because a hang is inferred from a budget and a busy machine can fake
    /// one, or <see cref="UnambiguousHangStreakToReuse"/> when each ran <see cref="UnambiguousOverrun"/> times its tests'
    /// own time or more, which no busy machine has come near, or crashed the worker on its own. Whichever, it must never have flipped, and everything that decided it must be unchanged since the run that
    /// last observed it (<see cref="HistoryEntry.Source"/>): its own lines (already in its key), the rest of its member
    /// and its covering tests by name and by code (<see cref="Covering"/>, <see cref="TestCodeFingerprint"/>), its
    /// route, the engine and the host — and for a mutant any test can reach, the whole suite's test names and code. A hang also needs the same --timeout ceiling
    /// (<paramref name="timeoutSec"/>): a larger one may let the mutant finish.</summary>
    public bool CanReuse(
        HistoryEntry e,
        uint covering,
        HistoryRoute route,
        string host,
        uint suite,
        int timeoutSec = 0,
        string setup = "",
        string? setups = null) =>
        e.Verdict switch
        {
            HistoryVerdict.Survived => true,
            HistoryVerdict.Hung => (e.Streak >= HangStreakToReuse
                    || (e.Streak >= UnambiguousHangStreakToReuse && e.HangOverrun >= UnambiguousOverrun))
                && e.Source?.TimeoutSec == timeoutSec,
            _ => false,
        }
        && Unchanged(e, covering, route, host, suite, setup, setups);

    /// <summary>Whether a survivor can be held to its covering tests one by one: each test today that is in its
    /// <see cref="HistoryEntry.Tests"/> needs no second run, and only the others are left to run. Only for a mutant one
    /// suite reads warm, whose verdict is those tests' alone: any test can reach a cold or warm-first one, so it goes
    /// by its whole key (<see cref="CanReuse"/>). All else that rule asks is asked here: never flipped, the same code in
    /// its member (<paramref name="member"/>), the same route, engine, host and setup.</summary>
    public static bool CanCompareTests(HistoryEntry e, uint? member, HistoryRoute route, string host, string setup,
        string setups) =>
        e is { Verdict: HistoryVerdict.Survived, Flips: 0, Tests: not null, Source: { } src }
        && e.Route == HistoryRoute.Warm
        && route == HistoryRoute.Warm
        && e.Member == member
        && setups == setup
        && SetupsOf(e) == setups
        && DecidedUnder(src, host, setup);

    /// <summary>Whether a kill this run observes again needs no second reading in a fresh worker: the mutants hit off
    /// their test's flow, or outside any test, whose kills are read twice because a lane's leftovers are likeliest to
    /// show there. It needs the history to have seen the same kill before, by a known test, under the
    /// same rules as a reused verdict; the run still has to observe the kill, on that same test.</summary>
    public bool CanTrustKill(HistoryEntry e, uint covering, HistoryRoute route, string host, uint suite,
        string setup = "", string? setups = null) =>
        e.Verdict == HistoryVerdict.Killed
        && e.Killer is not null
        && Unchanged(e, covering, route, host, suite, setup, setups);

    /// <summary>Whether last run saw this mutant survive under the same covering tests, route and setup, so a kill
    /// this run contradicts it. A warm lane's leftovers can fail the next test (an object another mutant left
    /// undisposed hits the process's limit), and such a kill would otherwise be recorded as a flip; a kill
    /// that contradicts a survivor is read again in a fresh worker. A flipped mutant counts too: its kills are the
    /// likeliest to be a lane's.</summary>
    public static bool SurvivedLastRun(HistoryEntry e, uint covering, HistoryRoute route, string host, string setup) =>
        e.Verdict == HistoryVerdict.Survived
        && e.Covering == covering
        && e.Route == route
        && e.Source is { } src
        && DecidedUnder(src, host, setup);

    /// <summary>Whether the history's last reading of this mutant was a kill (a hang counts) under the same code and
    /// tests as this run: the same route and covering key, or a cold run under the same member and suite, as a
    /// first-touch mutant had before a later second pass missed it. For a mutant this run knows is first-touch,
    /// <paramref name="firstTouchKey"/>, the same first-touch mark will do: its covering tests are whichever filled the
    /// cache first, so they change between runs though nothing that decides it did. A warm
    /// survivor such a kill contradicts is read again in a fresh worker, where no earlier mutant has filled a cache it
    /// would build.</summary>
    public static bool KilledLastRun(HistoryEntry e, uint covering, HistoryRoute route, uint coldCovering, uint suite,
        string host, string setup, uint? firstTouchKey = null) =>
        e.Verdict != HistoryVerdict.Survived
        && e.Source is { } src
        && DecidedUnder(src, host, setup)
        && ((firstTouchKey is not null && e.FirstTouch == firstTouchKey)
            || (e.Route == route
                ? e.Covering == covering
                : e.Route == HistoryRoute.Cold && e.Covering == coldCovering && src.Suite == suite));

    /// <summary>The route and covering key the history records a verdict under: as the run planned, unless a fresh read
    /// sent it on to a cold full-suite run, which the whole suite decided, so it is a cold verdict, reusable only
    /// under the same suite.</summary>
    public static (HistoryRoute Route, uint Covering) ObservedAs(HistoryRoute planned, uint plannedCovering,
        bool wentCold, uint coldCovering) =>
        wentCold ? (HistoryRoute.Cold, coldCovering) : (planned, plannedCovering);

    /// <summary>The key a first-touch mark holds under: the mutant's own member and the whole suite's
    /// <see cref="Fingerprint"/> (every test by name and code), with its own lines already in the mutant's key. Not its
    /// covering tests: for a first-touch mutant those are whichever test filled the cache first, the very thing that
    /// changes between runs.</summary>
    public static uint FirstTouchKey(uint suite, string? member) =>
        Covering([$"{FirstTouchMark}{suite:x8}"], member);

    /// <summary>Whether an earlier run's second pass found this mutant first-touch only, under the same member, suite,
    /// engine, host and setup as this run. A pass can miss a first-touch mutant when another test fills the
    /// cache first, so a mark holds until one of those changes.</summary>
    public static bool MarkedFirstTouch(HistoryEntry e, uint firstTouchKey, string host, string setup) =>
        e.FirstTouch == firstTouchKey
        && e.Source is { } src
        && DecidedUnder(src, host, setup);

    /// <summary>Never flipped, and decided the way this run would decide it: the entry's own run (other worktrees and
    /// branches write the same file) had the same engine and host, and the same suite where any test can reach it.
    /// <paramref name="setups"/>, when given, is the set of setups that would decide it this run
    /// (<see cref="SetupsKey"/>): a verdict is reused only under the same set (ADR 0002).
    /// </summary>
    private static bool Unchanged(HistoryEntry e, uint covering, HistoryRoute route, string host, uint suite,
        string setup, string? setups) =>
        e.Flips == 0
        && (setups is null || SetupsOf(e) == setups)
        && e.Covering == covering
        && e.Route == route
        && e.Source is { } src
        && DecidedUnder(src, host, setup)
        && (route == HistoryRoute.Warm || src.Suite == suite);

    /// <summary>Whether the run that wrote <paramref name="src"/> decided the way this run does: under this build's
    /// <see cref="VerdictEpoch"/> engine, on the same host and under the same setup. Every rule that
    /// takes something from the history asks this; each adds only its own conditions.</summary>
    public static bool DecidedUnder(HistorySource src, string host, string setup) =>
        src.Engine == VerdictEpoch.Engine && src.Host == host && src.Setup == setup;

    /// <summary>A set of setups as one string, order-free: what <see cref="SetupsOf"/> compares (ADR 0002).</summary>
    public static string SetupsKey(IEnumerable<string> setups) =>
        string.Join("\n", setups.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    /// <summary>The setups that decided an entry: every one of <see cref="HistoryEntry.Sources"/>, or its one
    /// <see cref="HistoryEntry.Source"/>'s.</summary>
    public static string SetupsOf(HistoryEntry e) => e.Sources is { Count: > 1 } several
        ? SetupsKey(several.Select(s => s.Setup))
        : e.Source?.Setup ?? "";

    /// <summary>What decides a mutant several suites ran (ADR 0002), as one decision the history records and reuse
    /// compares: the covering key is every suite's setup, host, route, covering key and, for a route any test can reach,
    /// suite fingerprint, as one order-free fingerprint, so a change to any of them, or to which suites ran it, moves it.
    /// The route, suite, setup and host are the first suite's by setup, so the entry reads as that suite's to whatever
    /// looks at one. One suite's decision is itself.</summary>
    public static SuiteDecision Decided(IReadOnlyList<SuiteDecision> suites)
    {
        if (suites.Count == 1)
        {
            return suites[0];
        }

        var first = suites.MinBy(d => d.Setup, StringComparer.Ordinal);
        return first with
        {
            Covering = Fingerprint(suites.Select(d => $"{d.Setup}\0{d.Host}\0{(int)d.Route}\0{d.Covering:x8}\0"
                + $"{(d.Route == HistoryRoute.Warm ? 0u : d.Suite):x8}")),
            Setups = SetupsKey(suites.Select(d => d.Setup)),
        };
    }

    /// <summary>The test project (as <see cref="HistoryStore.SuiteId"/> names it: within the checkout, so every worktree
    /// and every target of a run agrees), the target framework
    /// the tests ran against, the configuration, the test selection and whether the target was compiled with
    /// /optimize+ (<see cref="InstrumentationRequest.Optimize"/>), as one string a verdict is reused only under.
    /// Optimized code can decide a mutant differently (a deep recursion that overflows only unoptimized, an async state
    /// machine that allocates only unoptimized), so a verdict from one build is not reused by the other. A run without a
    /// selection or optimization leaves them out of the string, so its history carries over to --no-optimize.
    /// <paramref name="runnerSettings"/> is <see cref="RunnerSettingsOf"/>: a suite's runner settings decide how its
    /// tests run (parallel collections or not); a suite without such files leaves them out.
    /// <paramref name="runtime"/> is <see cref="WorkerPool.RuntimeSetup"/>: the runtime the workers start on and the
    /// tests' runtimeconfig properties they carry, so an edit to those alone stops reuse, and a run whose workers
    /// fell back to mutato's own config shares a setup with no other run.
    /// <paramref name="platform"/> is <see cref="Platform"/>: a history carried between machines, as a CI cache is, holds
    /// no verdict for another operating system or processor.</summary>
    public static string SetupOf(string testsProject, string targetFramework, string configuration,
        TestSelection? selection = null, bool optimized = false, string runnerSettings = "", string runtime = "",
        string platform = "", string msbuildProperties = "") =>
        $"tests={testsProject.Replace('\\', '/')};tf={targetFramework};configuration={configuration}"
        + (selection is null ? "" : $";selection={selection.Key()}")
        + (optimized ? ";optimize" : "")
        + (runnerSettings.Length == 0 ? "" : $";runner={runnerSettings}")
        + (runtime.Length == 0 ? "" : $";runtime={runtime}")
        + (platform.Length == 0 ? "" : $";platform={platform}")
        + (msbuildProperties.Length == 0 ? "" : $";msbuild={msbuildProperties}");

    /// <summary>The operating system and processor mutato runs on, such as <c>linux-x64</c>. Its workers share them,
    /// unless PATH finds a <c>dotnet</c> built for another processor.</summary>
    public static string Platform
    {
        get;
    } =
        (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux")
        + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    /// <summary>A hash of the runner settings files beside <paramref name="testDll"/> that the in-process hosts load
    /// (xUnit's xunit.runner.json and &lt;assembly&gt;.xunit.runner.json, and Microsoft.Testing.Platform's
    /// &lt;assembly&gt;.testconfig.json, plus the MSTest runsettings file if selected), by name and content, or empty when there are
    /// none. An edit to one changes the setup, so no verdict decided under the old settings is reused. A file
    /// that can't be read hashes as unreadable, which differs from any content it could have.</summary>
    public static string RunnerSettingsOf(string testDll, string? runSettings = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(testDll))!;
        var name = Path.GetFileNameWithoutExtension(testDll);
        List<string> candidates = [$"{name}.xunit.runner.json", "xunit.runner.json", $"{name}.testconfig.json"];
        if (runSettings is not null)
        {
            candidates.Add(runSettings);
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var any = false;
        foreach (var file in candidates)
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path))
            {
                continue;
            }
            any = true;
            byte[]? content;
            try
            {
                content = File.ReadAllBytes(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                content = null;
            }
            // Length-prefixed, so no name or content can run into the next; -1 marks an unreadable file. The runsettings
            // file goes by its checkout-relative path, so two worktrees with the same settings agree.
            var identity = file == runSettings ? HistoryStore.SuiteId(file) : file;
            hash.AppendData(Encoding.UTF8.GetBytes($"{identity.Length}:{identity}\0{content?.Length ?? -1}\0"));
            hash.AppendData(content ?? []);
        }
        return any ? Convert.ToHexStringLower(hash.GetHashAndReset())[..16] : "";
    }

    /// <summary>The framework an assembly was built for, from its <c>[TargetFramework]</c>
    /// (<c>.NETCoreApp,Version=v10.0</c>), or empty when it can't be read: the target the tests load can be another
    /// TFM than --tf names. An unreadable one gives empty, which still keys verdicts apart from one read as
    /// something.</summary>
    public static string TargetFrameworkOf(string dll) =>
        AssemblyAttributes.ReadStrings(dll, "TargetFrameworkAttribute").FirstOrDefault() ?? "";

    /// <summary>Whether <paramref name="e"/> last ran more than <see cref="RefreshDays"/> days before
    /// <paramref name="today"/>. A reused verdict isn't observed, so its <see cref="HistoryEntry.SeenDay"/> is the last day
    /// it ran.</summary>
    public static bool DueRefresh(HistoryEntry e, int today) => e.SeenDay > 0 && today - e.SeenDay > RefreshDays;

    /// <summary>Whether this run re-checks a reusable verdict rather than reusing it: one key in <see cref="RecheckEvery"/>
    /// per run, a different slice each run. A verdict no run has observed for two rotations is re-checked whatever its slice: runs over alternating
    /// <c>--filter</c> scopes see only one parity of the shared run count, and the rotation alone would never reach
    /// the other's keys.</summary>
    public bool RecheckTurn(ulong key, HistoryEntry e) =>
        key % RecheckEvery == Runs % RecheckEvery || (long)Runs - e.SeenRun >= 2 * RecheckEvery;

    /// <summary>A set of test names as one 4-byte hash, order-free. The <c>*</c> of a hit outside any test is a name
    /// like any other here, so gaining or losing one changes it. Each name is length-prefixed: a display name can
    /// carry a line break from its arguments, so no separator alone keeps two sets apart.</summary>
    public static uint Fingerprint(IEnumerable<string> names) =>
        Hash32(string.Concat(names.Order(StringComparer.Ordinal).Select(n => $"{n.Length}:{n}")));

    /// <summary>What decided a verdict, as the 4-byte <see cref="HistoryEntry.Covering"/> key: the covering tests (by
    /// name and code, as <paramref name="tests"/> gives them) and the code of the mutant's own member
    /// (<see cref="Mutant.MemberHash"/>). A mutant's key covers only its own lines, but an edit elsewhere in its
    /// member can decide whether a test notices it. Code outside the member stays out: it rarely moves a verdict, and
    /// keying on the code a covering test runs would cost far more reuse than the member does.</summary>
    public static uint Covering(IEnumerable<string> tests, string? member) =>
        Fingerprint(member is null ? tests : tests.Append(MemberMark + member));

    /// <summary><see cref="HistoryEntry.Member"/> for a mutant whose member hashes to <paramref name="member"/>.
    /// </summary>
    public static uint? MemberKey(string? member) => member is null ? null : Hash32(member);

    /// <summary>Marks the member's entry in <see cref="Covering"/>: no test display name starts with it.</summary>
    private const string MemberMark = "\u0002member\0";

    /// <summary>Marks the suite's entry in <see cref="FirstTouchKey"/>, apart from any covering key.</summary>
    private const string FirstTouchMark = "\u0002first-touch\0";

    /// <summary>A test's display name as 4 bytes.</summary>
    public static uint NameHash(string name) => Hash32(name);

    public static ulong KeyHash(string key) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static uint Hash32(string s) =>
        BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
}

/// <summary>
/// A mutant's identity across runs. Mutant ids are positions in one build's catalog, so they move whenever
/// anything is added above them. A key is built from what the mutant is instead: the file relative to the
/// project, the member it sits in, the operator, and a hash of its replacement and of the source lines its span
/// covers, with columns. No line numbers, so an edit elsewhere in the file leaves the key alone, and any edit
/// to the mutant's own lines changes it. An ordinal tells apart identical mutants on identical lines in the
/// same member.
/// </summary>
internal static class MutantKeys
{
    /// <summary>Keys for every mutant whose source can be read; the rest have none and the history passes them
    /// by.</summary>
    public static Dictionary<int, ulong> For(IEnumerable<Mutant> catalog, string baseDir) =>
        Readable(catalog, baseDir).ToDictionary(kv => kv.Key, kv => RunHistory.KeyHash(kv.Value));

    /// <summary>The keys as text, before hashing: what a key is made of.</summary>
    public static Dictionary<int, string> Readable(IEnumerable<Mutant> catalog, string baseDir)
    {
        var lines = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        var stems = new List<(Mutant M, string Stem)>();
        foreach (var m in catalog)
        {
            if (m.Source is not { } s)
            {
                continue;
            }

            if (!lines.TryGetValue(s.File, out var text))
            {
                text = File.Exists(s.File) ? File.ReadAllText(s.File).Split('\n') : null;
                lines[s.File] = text;
            }
            if (text is null || s.StartLine < 1 || s.EndLine > text.Length || s.EndLine < s.StartLine)
            {
                continue;
            }

            var span = string.Join('\n', text[(s.StartLine - 1)..s.EndLine].Select(l => l.TrimEnd('\r')));
            var rel = Path.GetRelativePath(baseDir, s.File).Replace('\\', '/');
            stems.Add((m, $"{rel}|{m.DeclaringType}.{m.MethodName}|{m.Operator}|"
                + Hash($"{span}\0{s.StartColumn}:{s.EndColumn}\0{m.Symbol}\0{m.Replacement}")));
        }

        var keys = new Dictionary<int, string>();
        foreach (var group in stems.GroupBy(x => x.Stem, StringComparer.Ordinal))
        {
            var ordinal = 0;
            foreach (var (m, stem) in group.OrderBy(x => x.M.Source!.StartLine).ThenBy(x => x.M.Source!.StartColumn)
                .ThenBy(x => x.M.Id))
            {
                keys[m.Id] = $"{stem}#{ordinal++}";
            }
        }
        return keys;
    }

    private static string Hash(string s) => ShortHash.Of(s, 12);
}

/// <summary>
/// This run's tests by display name, from the coverage pass's <c>.names</c> sidecar. Display names are what the
/// history knows tests by; uids are what a host runs. A name can match several uids (TUnit names a test by its
/// method, so two classes can share one), and a lookup returns them all: the history only ever proposes a test to
/// try, and running one extra never decides anything.
/// </summary>
internal sealed class TestNames
{
    private readonly Dictionary<string, string> nameOf;
    private readonly ILookup<uint, string> uidsOfHash;

    public TestNames(IReadOnlyDictionary<string, string> names)
    {
        nameOf = new Dictionary<string, string>(names, StringComparer.Ordinal);
        uidsOfHash = nameOf.ToLookup(kv => RunHistory.NameHash(kv.Value), kv => kv.Key);
    }

    /// <summary>Every uid the host named.</summary>
    public IEnumerable<string> Uids => nameOf.Keys;

    /// <summary>A uid's display name, or the uid itself when the host never named it — still stable on the
    /// machine that wrote it.</summary>
    public string NameOf(string uid) => nameOf.GetValueOrDefault(uid) ?? uid;

    /// <summary>The uids a recorded <see cref="RunHistory.NameHash"/> can mean in this run.</summary>
    public string[] Resolve(uint nameHash) => uidsOfHash[nameHash].Order(StringComparer.Ordinal).ToArray();

    /// <summary><see cref="Resolve(uint)"/> for a mutant <paramref name="covering"/> covers: a name several tests share
    /// (TUnit's bare method name, in two classes) means the ones among them that cover it, where any does. A reused
    /// kill names its killer only when one uid remains.</summary>
    public string[] Resolve(uint nameHash, IEnumerable<string>? covering)
    {
        var uids = Resolve(nameHash);
        return uids.Length > 1 && covering is not null && uids.Intersect(covering, StringComparer.Ordinal).ToArray() is
        {
            Length: > 0
        } covered
            ? covered
            : uids;
    }

    /// <summary>The uids a name printed by a bare cold exec's runner can mean: an exact display name, and every test
    /// the runner's shorter form (the method, without class or arguments) could stand for. Both, because with
    /// <c>Rows</c> and <c>Rows(1)</c> in one suite a printed <c>Rows</c> is either; the caller names a killer only when
    /// one uid remains.</summary>
    public string[] ResolvePrinted(string name) => nameOf
        .Where(kv => kv.Value == name || IsShortFor(name, kv.Value) || IsShortFor(name, kv.Key))
        .Select(kv => kv.Key)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static bool IsShortFor(string shortName, string full) =>
        full.StartsWith(shortName + "(", StringComparison.Ordinal)
        || full.EndsWith("." + shortName, StringComparison.Ordinal)
        || full.Contains("." + shortName + "(", StringComparison.Ordinal)
        || full.Contains("." + shortName + ".", StringComparison.Ordinal);

    /// <summary>The <c>.names</c> sidecar's escaping: a display name can carry any character its arguments do.
    /// </summary>
    public static string Escape(string s) => WorkerProtocol.EscapeName(s);

    public static string Unescape(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }

        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                sb.Append(s[++i] switch
                {
                    't' => '\t',
                    'n' => '\n',
                    'r' => '\r',
                    var c => c
                });
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }
}
