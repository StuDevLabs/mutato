using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The run history's file, keys and rules (#501, #502). A key has to outlive an edit elsewhere in its file and die
/// with an edit to its own lines; the file has to round-trip, merge without losing what a full run learned, and
/// never fail a run when it is unreadable; reuse has to refuse anything whose deciding facts moved.
/// </summary>
public class RunHistoryTests
{
    private static string Scratch()
    {
        var d = Path.Combine(Path.GetTempPath(), "cli-tests", "run-history", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static Mutant At(int id, string file, int line, int startCol, int endCol, string member = "M",
        string op = "Equality", string symbol = "== -> !=") => new()
    {
        Id = id,
        DeclaringType = "Lib.C",
        MethodName = member,
        Operator = op,
        Symbol = symbol,
        Source = new SourceInfo(file, line, startCol, line, endCol, ""),
    };

    [Test]
    public async Task A_key_survives_an_edit_above_it_and_dies_with_an_edit_to_its_own_line()
    {
        var dir = Scratch();
        try
        {
            var file = Path.Combine(dir, "C.cs");
            File.WriteAllLines(file, ["class C {", "  bool M(int a) => a == 1;", "}"]);
            var before = MutantKeys.Readable([At(1, file, 2, 22, 28)], dir)[1];

            // Two lines inserted above move the mutant to line 4; its key stays.
            File.WriteAllLines(file, ["// a", "// b", "class C {", "  bool M(int a) => a == 1;", "}"]);
            await Assert.That(MutantKeys.Readable([At(7, file, 4, 22, 28)], dir)[7]).IsEqualTo(before);

            // The mutant's own line changed: a different key, so nothing learned about the old line applies.
            File.WriteAllLines(file, ["class C {", "  bool M(int a) => a == 2;", "}"]);
            await Assert.That(MutantKeys.Readable([At(1, file, 2, 22, 28)], dir)[1]).IsNotEqualTo(before);

            await Assert.That(before).StartsWith("C.cs|Lib.C.M|Equality|");
            await Assert.That(MutantKeys.For([At(1, file, 2, 22, 28)], dir)[1]).IsEqualTo(
                RunHistory.KeyHash(MutantKeys.Readable([At(1, file, 2, 22, 28)], dir)[1]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Identical_lines_get_distinct_keys_by_member_and_then_by_ordinal()
    {
        var dir = Scratch();
        try
        {
            var file = Path.Combine(dir, "C.cs");
            File.WriteAllLines(file, ["x == 1", "x == 1", "x == 1"]);
            var keys = MutantKeys.Readable(
                [At(1, file, 1, 1, 7, "A"), At(2, file, 2, 1, 7, "A"), At(3, file, 3, 1, 7, "B")],
                dir);
            await Assert.That(keys.Values.Distinct().Count()).IsEqualTo(3);
            await Assert.That(keys[1]).EndsWith("#0");
            await Assert.That(keys[2]).EndsWith("#1");
            await Assert.That(keys[3]).EndsWith("#0");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task The_file_round_trips_every_field()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var entries = new Dictionary<ulong, HistoryEntry>
            {
                [1] = new(HistoryVerdict.Killed, Killer: 0xDEADBEEF, Route: HistoryRoute.Warm, KillerFailedAlone: true),
                [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.WarmFirst, Covering: 7, Streak: 4, Flips: 2),
                [3] = new(HistoryVerdict.Hung, Route: HistoryRoute.Cold, Covering: 9, Streak: 15),
                [ulong.MaxValue] = new(HistoryVerdict.Killed),
            };
            new RunHistory().Next(entries, complete: true, "tunit-runner", 42).Write(path);

            var back = RunHistory.Load(path, TextWriter.Null);
            await Assert.That(back.Entries.Count).IsEqualTo(entries.Count);
            foreach (var (k, v) in entries)
            {
                await Assert.That(back.Entries[k]).IsEqualTo(v);
            }
            await Assert.That(back.Engine).IsEqualTo(RunHistory.EngineVersion);
            await Assert.That(back.Host).IsEqualTo("tunit-runner");
            await Assert.That(back.Suite).IsEqualTo(42u);
            await Assert.That(back.Runs).IsEqualTo(1u);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_kill_costs_eighteen_bytes()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var entries = Enumerable.Range(0, 1000).ToDictionary(i => (ulong)i * 7919,
                i => new HistoryEntry(
                    HistoryVerdict.Killed,
                    Killer: (uint)i,
                    Route: HistoryRoute.Warm,
                    Covering: (uint)i));
            new RunHistory().Next(entries, complete: true, "xunit", 1).Write(path);
            // Key 8, flags 1, counts 1, killer 4, covering 4; the header is a few dozen bytes.
            await Assert.That(new FileInfo(path).Length).IsBetween(18_000, 18_200);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_full_run_replaces_the_history_and_a_scoped_run_adds_to_it()
    {
        var previous = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Killed),
            [2] = new(HistoryVerdict.Survived),
        }, complete: true, "h", 0);
        var observed = new Dictionary<ulong, HistoryEntry> { [2] = new(HistoryVerdict.Killed) };

        var full = previous.Next(observed, complete: true, "h", 0);
        await Assert.That(full.Entries.Keys).IsEquivalentTo(new ulong[] { 2 });
        await Assert.That(full.Runs).IsEqualTo(2u);

        var scoped = previous.Next(observed, complete: false, "h", 0);
        await Assert.That(scoped.Entries.Keys).IsEquivalentTo(new ulong[] { 1, 2 });
        await Assert.That(scoped.Entries[2].Verdict).IsEqualTo(HistoryVerdict.Killed);
    }

    [Test]
    [Arguments(new byte[] { 1, 2, 3 })]
    [Arguments(new byte[] { 0x4D, 0x55, 0x54, 0x48, 99 })]
    [Arguments(new byte[] { 0x4D, 0x55, 0x54, 0x48, 1, 0, 0, 7, 0, 0, 0 })]
    public async Task An_unreadable_history_is_an_empty_one_said_once(byte[] content)
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            File.WriteAllBytes(path, content);
            var diag = new StringWriter();
            await Assert.That(RunHistory.Load(path, diag).Entries).IsEmpty();
            await Assert.That(diag.ToString()).Contains("starting without it");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_missing_history_is_empty_and_silent()
    {
        var diag = new StringWriter();
        var h = RunHistory.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "history.bin"), diag);
        await Assert.That(h.Entries).IsEmpty();
        await Assert.That(diag.ToString()).IsEmpty();
    }

    [Test]
    public async Task A_streak_grows_while_a_verdict_holds_and_only_survived_against_killed_is_a_flip()
    {
        var hung = new HistoryEntry(HistoryVerdict.Hung);
        var twice = RunHistory.Observe(hung, hung);
        await Assert.That(twice.Streak).IsEqualTo(2);

        // Hung one run, failed a test the next: a kill both times.
        var killed = RunHistory.Observe(twice, new HistoryEntry(HistoryVerdict.Killed));
        await Assert.That(killed.Streak).IsEqualTo(1);
        await Assert.That(killed.Flips).IsEqualTo(0);

        var survived = RunHistory.Observe(killed, new HistoryEntry(HistoryVerdict.Survived));
        await Assert.That(survived.Flips).IsEqualTo(1);
        await Assert.That(RunHistory.Observe(null, new HistoryEntry(HistoryVerdict.Survived)).Streak).IsEqualTo(1);
    }

    private static RunHistory Written(string host = "xunit", uint suite = 5) =>
        new RunHistory().Next(new Dictionary<ulong, HistoryEntry>(), complete: true, host, suite);

    [Test]
    public async Task A_survivor_is_reused_only_with_everything_that_decided_it_unchanged()
    {
        var h = Written();
        var e = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1);

        await Assert.That(h.CanReuse(e, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        // A test added to, or dropped from, its covering set.
        await Assert.That(h.CanReuse(e, 2, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // Decided another way: first-touch rerouting moved it cold, say.
        await Assert.That(h.CanReuse(e, 1, HistoryRoute.Cold, "xunit", 5)).IsFalse();
        await Assert.That(h.CanReuse(e, 1, HistoryRoute.Warm, "mtp", 5)).IsFalse();
        // The suite's names matter only to a mutant any test can reach.
        await Assert.That(h.CanReuse(e, 1, HistoryRoute.Warm, "xunit", 6)).IsTrue();
        var anyTest = e with { Route = HistoryRoute.WarmFirst };
        await Assert.That(h.CanReuse(anyTest, 1, HistoryRoute.WarmFirst, "xunit", 5)).IsTrue();
        await Assert.That(h.CanReuse(anyTest, 1, HistoryRoute.WarmFirst, "xunit", 6)).IsFalse();
        // A mutant that has ever flipped is decided afresh, every run.
        await Assert.That(h.CanReuse(e with { Flips = 1 }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // A history from another engine build.
        var old = new RunHistory { Engine = "0.0.1", Host = "xunit", Suite = 5 };
        await Assert.That(old.CanReuse(e, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    [Test]
    public async Task A_kill_is_reused_after_two_by_a_known_test_and_a_hang_after_three()
    {
        var h = Written();
        var hung = new HistoryEntry(HistoryVerdict.Hung, Route: HistoryRoute.Warm, Covering: 1);
        await Assert.That(
                h.CanReuse(hung with { Streak = RunHistory.HangStreakToReuse - 1 }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
        await Assert.That(
                h.CanReuse(hung with { Streak = RunHistory.HangStreakToReuse }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsTrue();
        var killed = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1);
        await Assert.That(
                h.CanReuse(killed with { Streak = RunHistory.KillStreakToReuse - 1 }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
        await Assert.That(
                h.CanReuse(killed with { Streak = RunHistory.KillStreakToReuse }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsTrue();
        // A kill no named test scored (a crash, an exit code) has no killer to stand on.
        await Assert.That(
            h.CanReuse(killed with { Killer = null, Streak = 15 }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    [Test]
    public async Task A_kill_is_trusted_without_a_second_reading_only_when_seen_before_on_a_known_test()
    {
        var h = Written();
        var e = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1);
        await Assert.That(h.CanTrustKill(e, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        await Assert.That(h.CanTrustKill(e with { Killer = null }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        await Assert.That(h.CanTrustKill(e with { Flips = 1 }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        await Assert.That(h.CanTrustKill(e, 2, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        await Assert.That(
            h.CanTrustKill(e with { Verdict = HistoryVerdict.Hung }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // A warm-first kill is one any test can reach.
        var first = e with { Route = HistoryRoute.WarmFirst };
        await Assert.That(h.CanTrustKill(first, 1, HistoryRoute.WarmFirst, "xunit", 6)).IsFalse();
    }

    [Test]
    public async Task Every_reusable_verdict_gets_one_recheck_turn_in_each_rotation()
    {
        var keys = Enumerable.Range(0, 200).Select(i => RunHistory.KeyHash($"k{i}")).ToList();
        var turns = keys.ToDictionary(k => k, _ => 0);
        var h = new RunHistory();
        for (var run = 0; run < RunHistory.RecheckEvery; run++)
        {
            foreach (var k in keys.Where(h.RecheckTurn))
            {
                turns[k]++;
            }
            h = h.Next(new Dictionary<ulong, HistoryEntry>(), complete: false, "h", 0);
        }
        await Assert.That(turns.Values.All(t => t == 1)).IsTrue();
    }

    [Test]
    public async Task A_fingerprint_ignores_order_and_counts_the_outside_any_test_marker()
    {
        await Assert.That(RunHistory.Fingerprint(["b", "a"])).IsEqualTo(RunHistory.Fingerprint(["a", "b"]));
        await Assert.That(RunHistory.Fingerprint(["a", "*"])).IsNotEqualTo(RunHistory.Fingerprint(["a"]));
    }

    [Test]
    public async Task A_recorded_name_resolves_to_this_runs_uids()
    {
        var names = new TestNames(new Dictionary<string, string>
        {
            ["u1"] = "Max_is_pinned",
            ["u2"] = "Rows(1)",
            ["u3"] = "Rows(2)",
            ["Ns.C.1.1.Other(System.Int32).1.1.0"] = "Other(3)",
            ["Ns.D.1.1.Other(System.Int32).1.1.0"] = "Other(3)",
        });

        await Assert.That(names.Resolve(RunHistory.NameHash("Max_is_pinned"))).IsEquivalentTo(new[] { "u1" });
        // A name two tests share means both: trying an extra test decides nothing on its own.
        await Assert.That(names.Resolve(RunHistory.NameHash("Other(3)"))).Count().IsEqualTo(2);
        await Assert.That(names.Resolve(RunHistory.NameHash("Missing"))).IsEmpty();
        // The short name a bare exec's runner prints: the method, without its arguments.
        await Assert.That(names.ResolvePrinted("Rows")).IsEquivalentTo(new[] { "u2", "u3" });
        await Assert.That(names.ResolvePrinted("Max_is_pinned")).IsEquivalentTo(new[] { "u1" });
        await Assert.That(names.NameOf("u2")).IsEqualTo("Rows(1)");
        await Assert.That(names.NameOf("unnamed")).IsEqualTo("unnamed");
    }

    [Test]
    [Arguments("plain")]
    [Arguments("tab\there")]
    [Arguments("line\nbreak\r\n")]
    [Arguments("back\\slash\\t")]
    public async Task Names_sidecar_escaping_round_trips(string name)
    {
        var escaped = TestNames.Escape(name);
        await Assert.That(escaped).DoesNotContain("\t");
        await Assert.That(escaped).DoesNotContain("\n");
        await Assert.That(TestNames.Unescape(escaped)).IsEqualTo(name);
    }

    [Test]
    public async Task Reused_verdicts_are_named_on_the_trust_banner()
    {
        var scan = new FirstTouchScan(new BaselineOutcomeView(Passed: 10, null, RecheckFile: null),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);
        await Assert.That(TrustNotes.For(null, scan, reuse: new ReuseSummary(0, 0, 0, 3, 0))).IsEmpty();
        var note = TrustNotes.For(null, scan, reuse: new ReuseSummary(12, 30, 4, 3, 1)).Single();
        await Assert.That(note).Contains("12 survivor(s), 30 kill(s) and 4 hang(s) were taken from the run history");
        await Assert.That(note).Contains("1 disagreed");
    }
}
