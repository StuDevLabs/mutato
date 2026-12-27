using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The run history's file, keys and rules. A key has to outlive an edit elsewhere in its file and die
/// with an edit to its own lines; the file has to round-trip, merge without losing what another worktree's run
/// learned, age out what no run has seen, and never fail a run when it is unreadable.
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

    private static readonly HistorySource Here = new(
        "0123456789abcdef0123456789abcdef01234567",
        "1.0",
        "tunit",
        42);

    [Test]
    public async Task The_file_round_trips_every_field()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var elsewhere = new HistorySource("", "0.9", "xunit", 7);
            var entries = new Dictionary<ulong, HistoryEntry>
            {
                [1] = new(HistoryVerdict.Killed, Killer: 0xDEADBEEF, Route: HistoryRoute.Warm, KillerFailedAlone: true,
                    Source: Here, SeenDay: 20_000),
                [2] = new(HistoryVerdict.Survived, Route: HistoryRoute.WarmFirst, Covering: 7, Streak: 4, Flips: 2,
                    Source: elsewhere, SeenDay: 20_001),
                [4] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 8, Source: Here,
                    SeenDay: 20_001, Tests: TestSet.Of([5, ulong.MaxValue, 1]), Member: 0),
                [5] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 8, Source: Here,
                    SeenDay: 20_001, Tests: TestSet.Of([])),
                [3] = new(HistoryVerdict.Hung, Route: HistoryRoute.Cold, Covering: 9, Streak: 15, Source: Here,
                    SeenDay: 20_002, HangOverrun: 7, FirstTouch: 0xF1257),
                [ulong.MaxValue] = new(HistoryVerdict.Killed, Killer: 0, SeenDay: 20_003),
            };
            var history = new RunHistory { Runs = 3 };
            foreach (var (k, v) in entries)
            {
                history.Entries[k] = v;
            }
            history.Write(path);

            var back = RunHistory.Load(path, TextWriter.Null);
            await Assert.That(back.Entries.Count).IsEqualTo(entries.Count);
            foreach (var (k, v) in entries)
            {
                await Assert.That(back.Entries[k]).IsEqualTo(v);
            }
            await Assert.That(back.Runs).IsEqualTo(3u);
            // No temp file is left beside it.
            await Assert.That(Directory.GetFiles(dir)).Count().IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_host_written_under_its_old_spelling_reads_as_the_host_it_names()
    {
        // History written under tunit-runner stays reusable as tunit.
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var old = Here with { Host = "tunit-runner" };
            var history = new RunHistory { Runs = 1 };
            history.Entries[1] = new(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Source: old,
                SeenDay: 20_000);
            history.Write(path);

            var back = RunHistory.Load(path, TextWriter.Null);
            await Assert.That(back.Entries[1].Source!.Host).IsEqualTo("tunit");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A history with every field set, rechecks and memory included, as the file holds it: pinned
    /// so a refactor of the reuse rules can't move the format. Reading these bytes and writing them back gives the
    /// same bytes, so nothing written is lost on the way through.</summary>
    private const string PinnedHistory =
        "CAEQDBp+CigwMTIzNDU2Nzg5YWJjZGVmMDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3EgdlcG9jaC05GgV4dW5pdCUHAAAAKB4yO3Rl"
        + "c3RzPUEuVGVzdHMvQS5UZXN0cy5jc3Byb2o7dGY9bmV0MTAuMDtjb25maWd1cmF0aW9uPURlYnVnGlESB2Vwb2NoLTkaBW51bml0"
        + "JQgAAAAyOnRlc3RzPUIuVGVzdHMvQi5UZXN0cy5jc3Byb2o7dGY9bmV0OC4wO2NvbmZpZ3VyYXRpb249RGVidWciIQkBAAAAAAAA"
        + "ABgBJe++rd4tBgAAADACQAFIAVCEnQFYCyInCQIAAAAAAAAAEAEYAi0HAAAAMAQ4AkgBUIOdAVgKbVcSDwByAgECIh4JAwAAAAAA"
        + "AAAQAhgDLQkAAAAwD0gCUIKdAVgJYAciFAn//////////yUAAAAAMAFQo5wBKnAJHbAAAAAAAAASB2Vwb2NoLTkaBXh1bml0Ijt0"
        + "ZXN0cz1BLlRlc3RzL0EuVGVzdHMuY3Nwcm9qO3RmPW5ldDEwLjA7Y29uZmlndXJhdGlvbj1EZWJ1ZygDOAtAhJ0BShAFAAAAAAAA"
        + "AAkAAAAAAAAAKl0JrQsAAAAAAAASB2Vwb2NoLTgaBW51bml0Ijp0ZXN0cz1CLlRlc3RzL0IuVGVzdHMuY3Nwcm9qO3RmPW5ldDgu"
        + "MDtjb25maWd1cmF0aW9uPURlYnVnMAE4BEDSnAEyXAo7dGVzdHM9QS5UZXN0cy9BLlRlc3RzLmNzcHJvajt0Zj1uZXQxMC4wO2Nv"
        + "bmZpZ3VyYXRpb249RGVidWcSDUEuVGVzdHMuSGVhdnkggIb3hA0ohJ0BMIDEn9UM";

    [Test]
    public async Task A_history_written_before_reads_and_writes_back_byte_for_byte()
    {
        var dir = Scratch();
        try
        {
            var a = new HistorySource("0123456789abcdef0123456789abcdef01234567", "epoch-9", "xunit", 7, 30,
                "tests=A.Tests/A.Tests.csproj;tf=net10.0;configuration=Debug");
            var b = new HistorySource(
                "",
                "epoch-9",
                "nunit",
                8,
                0,
                "tests=B.Tests/B.Tests.csproj;tf=net8.0;configuration=Debug");
            var history = new RunHistory
            {
                Runs = 12,
                Rechecks =
                [
                    new RecheckRecord(0xB01D, "epoch-9", "xunit", a.Setup, 3, false, 11, 20_100, [5, 9]),
                    new RecheckRecord(0xBAD, "epoch-8", "nunit", b.Setup, 0, true, 4, 20_050, []),
                ],
                Memory = [new MemoryRecord(a.Setup, "A.Tests.Heavy", 3_400_000_000, 3_500_000_000, 20_100)],
            };
            history.Entries[1] = new(HistoryVerdict.Killed, Killer: 0xDEADBEEF, Route: HistoryRoute.Warm, Covering: 6,
                Streak: 2, KillerFailedAlone: true, Source: a, SeenDay: 20_100, SeenRun: 11);
            history.Entries[2] = new(HistoryVerdict.Survived, Route: HistoryRoute.WarmFirst, Covering: 7, Streak: 4,
                Flips: 2, Source: a, SeenDay: 20_099, SeenRun: 10, FirstTouch: 0xF1257, Sources: [a, b]);
            history.Entries[3] = new(HistoryVerdict.Hung, Route: HistoryRoute.Cold, Covering: 9, Streak: 15, Source: b,
                SeenDay: 20_098, SeenRun: 9, HangOverrun: 7);
            history.Entries[ulong.MaxValue] = new(HistoryVerdict.Killed, Killer: 0, SeenDay: 20_003);
            var written = Path.Combine(dir, "written.bin");
            history.Write(written);
            var bytes = await File.ReadAllBytesAsync(written);
            await Assert.That(Convert.ToBase64String(bytes)).IsEqualTo(PinnedHistory);

            var pinned = Path.Combine(dir, "pinned.bin");
            await File.WriteAllBytesAsync(pinned, Convert.FromBase64String(PinnedHistory));
            var back = RunHistory.Load(pinned, TextWriter.Null);
            await Assert.That(back.Entries[2].Sources!).IsEquivalentTo(new[] { a, b });
            await Assert.That(back.Rechecks[0].FirstTouch).IsEquivalentTo(new ulong[] { 5, 9 });
            await Assert.That(back.Memory.Single()).IsEqualTo(history.Memory.Single());
            back.Write(written);
            await Assert.That(Convert.ToBase64String(await File.ReadAllBytesAsync(written))).IsEqualTo(PinnedHistory);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_kill_costs_about_thirty_one_bytes()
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
            new RunHistory().Next(entries, Here, RunHistory.Today(TimeProvider.System)).Write(path);
            // Per entry: key 9, route 2, killer 5, covering 5, streak 2, source 2, day 4, and 2 to frame it. The
            // verdict is a kill, protobuf's default, so it costs nothing. The source table is written once.
            await Assert.That(new FileInfo(path).Length).IsBetween(31_000, 31_200);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_run_merges_what_it_saw_and_keeps_what_it_didnt()
    {
        var today = RunHistory.Today(TimeProvider.System);
        var previous = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [1] = new(HistoryVerdict.Killed),
            [2] = new(HistoryVerdict.Survived),
        }, Here, today - 1);
        var other = Here with { Commit = "" };

        var next = previous.Next(
            new Dictionary<ulong, HistoryEntry> { [2] = new(HistoryVerdict.Killed) },
            other,
            today);
        // Another worktree's branch may still have mutant 1: a run never drops what it didn't see.
        await Assert.That(next.Entries.Keys).IsEquivalentTo(new ulong[] { 1, 2 });
        await Assert.That(next.Runs).IsEqualTo(2u);
        await Assert.That(next.Entries[1].Source).IsEqualTo(Here);
        await Assert.That(next.Entries[1].SeenDay).IsEqualTo(today - 1);
        await Assert.That(next.Entries[2]).IsEqualTo(
            new HistoryEntry(HistoryVerdict.Killed, Flips: 1, Source: other, SeenDay: today, SeenRun: 1));
    }

    [Test]
    public async Task An_entry_no_run_has_seen_for_the_retention_period_ages_out()
    {
        var today = RunHistory.Today(TimeProvider.System);
        var history = new RunHistory();
        history.Entries[1] = new HistoryEntry(HistoryVerdict.Killed, SeenDay: today - RunHistory.RetainDays);
        history.Entries[2] = new HistoryEntry(HistoryVerdict.Killed, SeenDay: today - RunHistory.RetainDays - 1);

        var next = history.Next(new Dictionary<ulong, HistoryEntry>(), Here, today);
        await Assert.That(next.Entries.Keys).IsEquivalentTo(new ulong[] { 1 });
    }

    [Test]
    public async Task Saving_merges_into_the_file_as_it_is_now_not_as_the_run_read_it()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            HistoryStore.Save(path, new Dictionary<ulong, HistoryEntry> { [1] = new(HistoryVerdict.Survived) }, Here, TimeProvider.System,
                TextWriter.Null);
            // Another worktree's run finished in between and wrote mutant 2.
            HistoryStore.Save(path, new Dictionary<ulong, HistoryEntry> { [2] = new(HistoryVerdict.Killed) }, Here, TimeProvider.System,
                TextWriter.Null);
            var saved = HistoryStore.Save(path,
                new Dictionary<ulong, HistoryEntry> { [1] = new(HistoryVerdict.Survived) }, Here, TimeProvider.System, TextWriter.Null);

            await Assert.That(saved!.Entries.Keys).IsEquivalentTo(new ulong[] { 1, 2 });
            await Assert.That(saved.Entries[1].Streak).IsEqualTo(2);
            await Assert.That(RunHistory.Load(path, TextWriter.Null).Runs).IsEqualTo(3u);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_save_can_replace_the_file_while_another_run_is_reading_it()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            HistoryStore.Save(path, new Dictionary<ulong, HistoryEntry> { [1] = new(HistoryVerdict.Killed) }, Here, TimeProvider.System,
                TextWriter.Null);
            // Opened the way Load opens it; another run starting up holds it while this one saves.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var saved = HistoryStore.Save(path,
                    new Dictionary<ulong, HistoryEntry> { [2] = new(HistoryVerdict.Killed) }, Here, TimeProvider.System, TextWriter.Null);
                await Assert.That(saved!.Entries.Keys).IsEquivalentTo(new ulong[] { 1, 2 });
            }
            await Assert.That(RunHistory.Load(path, TextWriter.Null).Entries.Count).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Saving_waits_for_a_run_holding_the_lock()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var clock = new SteppedClock();
            var save = Task.Run(() => HistoryStore.Save(path,
                new Dictionary<ulong, HistoryEntry> { [1] = new(HistoryVerdict.Killed) }, Here, clock, TextWriter.Null));
            // Refused twice, and waiting to try again.
            await clock.NextWaitAsync();
            clock.Advance(LockRetry);
            await clock.NextWaitAsync();
            await Assert.That(save.IsCompleted).IsFalse();
            await Assert.That(File.Exists(path)).IsFalse();

            held.Dispose();
            clock.Advance(LockRetry);
            await Assert.That((await save.WaitAsync(TimeSpan.FromSeconds(30)))!.Entries.Keys)
                .IsEquivalentTo(new ulong[] { 1 });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Saving_gives_up_once_another_run_has_held_the_lock_for_the_whole_wait()
    {
        var dir = Scratch();
        try
        {
            var path = Path.Combine(dir, "history.bin");
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
            var clock = new SteppedClock();
            var diag = new StringWriter();
            var save = Task.Run(() => HistoryStore.Save(path,
                new Dictionary<ulong, HistoryEntry> { [1] = new(HistoryVerdict.Killed) }, Here, clock, diag));
            await clock.NextWaitAsync();
            clock.Advance(TimeSpan.FromSeconds(29.9));
            await clock.NextWaitAsync();
            await Assert.That(save.IsCompleted).IsFalse();

            clock.Advance(LockRetry);

            await Assert.That(await save.WaitAsync(TimeSpan.FromSeconds(30))).IsNull();
            await Assert.That(diag.ToString()).Contains("history not written: another run held");
            await Assert.That(File.Exists(path)).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(100);

    [Test, NotInParallel("MUTATO_CACHE_DIR")]
    public async Task Every_worktree_of_a_clone_shares_one_history_per_project()
    {
        var dir = Scratch();
        var cache = Path.Combine(dir, "cache");
        var before = Environment.GetEnvironmentVariable(EnvKnobs.CacheDir.Name);
        Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, cache);
        try
        {
            // A clone, and a linked worktree of it the way `git worktree add` lays one out.
            var clone = Path.Combine(dir, "repo");
            var gitDir = Path.Combine(clone, ".git");
            Directory.CreateDirectory(Path.Combine(gitDir, "refs", "heads"));
            File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(gitDir, "refs", "heads", "main"), new string('a', 40) + "\n");

            var wtGit = Path.Combine(gitDir, "worktrees", "wt");
            Directory.CreateDirectory(wtGit);
            File.WriteAllText(Path.Combine(wtGit, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(wtGit, "HEAD"), "ref: refs/heads/feature\n");
            File.WriteAllText(Path.Combine(gitDir, "packed-refs"),
                "# pack-refs with: peeled fully-peeled sorted\n" + new string('b', 40) + " refs/heads/feature\n");
            var worktree = Path.Combine(dir, "elsewhere", "wt");
            Directory.CreateDirectory(Path.Combine(worktree, "src", "Lib"));
            File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {wtGit}\n");
            Directory.CreateDirectory(Path.Combine(clone, "src", "Lib"));

            var inClone = HistoryStore.DefaultPath(Path.Combine(clone, "src", "Lib", "Lib.csproj"));
            var inWorktree = HistoryStore.DefaultPath(Path.Combine(worktree, "src", "Lib", "Lib.csproj"));
            var otherProject = HistoryStore.DefaultPath(Path.Combine(clone, "src", "Other", "Lib.csproj"));

            await Assert.That(inWorktree).IsEqualTo(inClone);
            await Assert.That(otherProject).IsNotEqualTo(inClone);
            await Assert.That(inClone).StartsWith(Path.Combine(cache, "history", "repo-"));
            // Pinned: the hash of the project's path within the checkout names its file.
            await Assert.That(Path.GetFileName(inClone)).IsEqualTo("Lib-937a7fa9d0d8.bin");

            // HEAD is the worktree's own; the branch it names is the clone's, loose or packed.
            await Assert.That(HistoryStore.HeadCommit(Path.Combine(clone, "src"))).IsEqualTo(new string('a', 40));
            await Assert.That(HistoryStore.HeadCommit(Path.Combine(worktree, "src"))).IsEqualTo(new string('b', 40));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, before);
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A second clone of a repository, checked out anywhere and over any protocol, reads the first one's
    /// history; a fork, and a clone with no origin, keep their own.</summary>
    [Test, NotInParallel("MUTATO_CACHE_DIR")]
    public async Task Every_clone_of_a_repository_shares_one_history_per_project()
    {
        var dir = Scratch();
        var before = Environment.GetEnvironmentVariable(EnvKnobs.CacheDir.Name);
        Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, Path.Combine(dir, "cache"));
        try
        {
            string PathIn(string checkout, string? origin)
            {
                var git = Path.Combine(dir, checkout, ".git");
                Directory.CreateDirectory(git);
                File.WriteAllText(Path.Combine(git, "config"), "[core]\n\tbare = false\n[remote \"upstream\"]\n"
                    + "\turl = https://example.com/else/where.git\n"
                    + (origin is null
                        ? ""
                        : $"[remote \"origin\"]\n\turl = {origin}\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n"));
                return HistoryStore.DefaultPath(Path.Combine(dir, checkout, "src", "Lib", "Lib.csproj"));
            }

            var first = PathIn("one", "https://example.com/Acme/Widgets.git");
            await Assert.That(PathIn("runner-7/work", "git@example.com:Acme/Widgets.git")).IsEqualTo(first);
            await Assert.That(PathIn("three", "https://x-access-token:s3cret@example.com/Acme/Widgets")).IsEqualTo(
                first);
            await Assert.That(first).Contains(Path.DirectorySeparatorChar + "Widgets-");
            await Assert.That(PathIn("fork", "https://example.com/someone/Widgets.git")).IsNotEqualTo(first);
            // Some hosts tell repositories apart by case.
            await Assert.That(PathIn("cased", "https://example.com/acme/widgets.git")).IsNotEqualTo(first);
            await Assert.That(PathIn("bare-a", null)).IsNotEqualTo(PathIn("bare-b", null));
            // The lock of a detached run is still each clone's own.
            await Assert.That(HistoryStore.CloneKey(Path.Combine(dir, "one")))
                .IsNotEqualTo(HistoryStore.CloneKey(Path.Combine(dir, "three")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, before);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    [Arguments("https://Example.com/Acme/Widgets.git", "example.com/Acme/Widgets")]
    [Arguments("https://user:token@example.com/Acme/Widgets/", "example.com/Acme/Widgets")]
    [Arguments("ssh://git@example.com:22/acme/widgets.git", "example.com/acme/widgets")]
    [Arguments("ssh://git@example.com/acme/widgets.git", "example.com/acme/widgets")]
    [Arguments("ssh://git@example.com:2222/acme/widgets.git", "example.com:2222/acme/widgets")]
    [Arguments("ssh://git@example.com:3333/acme/widgets.git", "example.com:3333/acme/widgets")]
    [Arguments("git@example.com:acme/widgets.git", "example.com/acme/widgets")]
    [Arguments("example.com:acme/widgets", "example.com/acme/widgets")]
    [Arguments("https://example.com:8443/acme/widgets", "example.com:8443/acme/widgets")]
    [Arguments("../widgets", null)]
    [Arguments("https://example.com/", null)]
    [Arguments("", null)]
    public async Task An_origin_url_names_its_repository_without_its_credentials(string url, string? expected) =>
        await Assert.That(OriginRemote.Normalize(url)).IsEqualTo(expected);

    [Test]
    [Arguments(new byte[] { 1, 2, 3 })]
    // Version 2: a format this mutato doesn't know.
    [Arguments(new byte[] { 0x08, 0x02 })]
    // An entry whose length runs past the end of the file.
    [Arguments(new byte[] { 0x08, 0x01, 0x22, 0x40, 0x09 })]
    // Not a history: no version at all.
    [Arguments(new byte[] { })]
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

    [Test]
    public async Task A_verdict_change_is_a_flip_only_with_nothing_that_decides_the_mutant_changed()
    {
        var killed = new HistoryEntry(HistoryVerdict.Killed, Killer: 1, Route: HistoryRoute.Warm, Covering: 7,
            Source: Reusable);
        var survived = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 7,
            Source: Reusable);
        await Assert.That(RunHistory.IsFlip(killed, survived)).IsTrue();
        await Assert.That(RunHistory.IsFlip(survived, killed)).IsTrue();
        // A hang and a kill are both kills; a kill by another test is the same verdict.
        await Assert.That(RunHistory.IsFlip(killed, killed with { Verdict = HistoryVerdict.Hung })).IsFalse();
        await Assert.That(RunHistory.IsFlip(killed, killed with { Killer = 2 })).IsFalse();
        // A verdict that moved with its covering tests, or under another engine, is explained by that change.
        await Assert.That(RunHistory.IsFlip(killed, survived with { Covering = 8 })).IsFalse();
        await Assert.That(RunHistory.IsFlip(killed, survived with { Source = Reusable with { Engine = "other" } }))
            .IsFalse();
    }

    [Test]
    public async Task A_kill_streak_grows_whichever_named_test_kills_it()
    {
        var byA = new HistoryEntry(HistoryVerdict.Killed, Killer: 1);
        var byB = new HistoryEntry(HistoryVerdict.Killed, Killer: 2);
        await Assert.That(RunHistory.Observe(byA, byA).Streak).IsEqualTo(2);
        // Which covering test fails first changes between identical runs; the verdict is a kill either way.
        await Assert.That(RunHistory.Observe(byA, byB).Streak).IsEqualTo(2);
        await Assert.That(RunHistory.Observe(byA, byB).Killer).IsEqualTo(2u);
        // A kill no named test scored restarts it.
        await Assert.That(RunHistory.Observe(byA, byA with { Killer = null }).Streak).IsEqualTo(1);
        await Assert.That(RunHistory.Observe(byA with { Killer = null }, byA).Streak).IsEqualTo(1);
    }

    private static RunHistory Written() => new();

    /// <summary>The run that last observed a reusable entry: this engine, on xUnit, with suite fingerprint 5.</summary>
    private static readonly HistorySource Reusable = new("", VerdictEpoch.Engine, "xunit", 5);

    [Test]
    public async Task A_survivor_is_reused_only_with_everything_that_decided_it_unchanged()
    {
        var h = Written();
        var e = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Source: Reusable);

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
        // Observed under another verdict epoch, or by no recorded run at all.
        await Assert.That(
                h.CanReuse(e with { Source = Reusable with { Engine = "0.0.1" } }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
        await Assert.That(h.CanReuse(e with { Source = null }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    [Test]
    public async Task A_kill_is_never_reused_and_a_hang_after_three()
    {
        var h = Written();
        var hung = new HistoryEntry(HistoryVerdict.Hung, Route: HistoryRoute.Warm, Covering: 1, Source: Reusable);
        await Assert.That(
                h.CanReuse(hung with { Streak = RunHistory.HangStreakToReuse - 1 }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
        await Assert.That(
                h.CanReuse(hung with { Streak = RunHistory.HangStreakToReuse }, 1, HistoryRoute.Warm, "xunit", 5))
            .IsTrue();
        var killed = new HistoryEntry(
            HistoryVerdict.Killed,
            Killer: 3,
            Route: HistoryRoute.Warm,
            Covering: 1,
            Source: Reusable);
        await Assert.That(
            h.CanReuse(killed with { Streak = HistoryEntry.MaxCount }, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    /// <summary>One hang reading as a run observes it: <paramref name="overrun"/> times its tests' own time.
    /// </summary>
    private static HistoryEntry HangRead(int overrun, uint covering = 1) => new(HistoryVerdict.Hung,
        Route: HistoryRoute.Warm, Covering: covering, Source: Reusable, HangOverrun: overrun);

    [Test]
    public async Task An_unambiguous_hang_is_reused_after_its_second_reading()
    {
        // A cold hang: 15 s hard kill against a 2.7 s clean cold run, both runs.
        var twice = RunHistory.Observe(HangRead(RunHistory.Overrun(15_000, 2_700)), HangRead(5));
        await Assert.That(twice.Streak).IsEqualTo(RunHistory.UnambiguousHangStreakToReuse);
        await Assert.That(twice.HangOverrun).IsEqualTo(RunHistory.UnambiguousOverrun);
        await Assert.That(Written().CanReuse(twice, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        // One reading is never enough, however far past.
        await Assert.That(Written().CanReuse(HangRead(HistoryEntry.MaxOverrun), 1, HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
    }

    [Test]
    public async Task A_hang_near_its_budget_in_either_reading_still_needs_three()
    {
        var h = Written();
        // Far past the first time, near the budget the second: a busy machine could have made that one.
        var nearSecond = RunHistory.Observe(HangRead(40), HangRead(RunHistory.UnambiguousOverrun - 1));
        await Assert.That(nearSecond.HangOverrun).IsEqualTo(RunHistory.UnambiguousOverrun - 1);
        await Assert.That(h.CanReuse(nearSecond, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        var nearFirst = RunHistory.Observe(HangRead(3), HangRead(40));
        await Assert.That(h.CanReuse(nearFirst, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // The third hang in a row is reused as before, and the streak keeps its least reading.
        var third = RunHistory.Observe(nearSecond, HangRead(40));
        await Assert.That(third.HangOverrun).IsEqualTo(RunHistory.UnambiguousOverrun - 1);
        await Assert.That(h.CanReuse(third, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        // An unknown expected time (a covering test the coverage pass never timed) is never unambiguous.
        await Assert.That(RunHistory.Overrun(15_000, 0)).IsEqualTo(0);
        var unknown = RunHistory.Observe(HangRead(40), HangRead(RunHistory.Overrun(15_000, 0)));
        await Assert.That(h.CanReuse(unknown, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // Nor is an entry that kept no overrun.
        var old = HangRead(0) with { Streak = 1 };
        await Assert.That(
            h.CanReuse(RunHistory.Observe(old, HangRead(40)), 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    [Test]
    public async Task An_unambiguous_hang_streak_restarts_on_a_change_as_any_other()
    {
        var h = Written();
        var twice = RunHistory.Observe(HangRead(12), HangRead(12));
        await Assert.That(h.CanReuse(twice, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        // Its member's code or covering tests changed: the key the run asks with no longer matches.
        await Assert.That(h.CanReuse(twice, 2, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // And the next reading under the new code starts a streak of one.
        var edited = RunHistory.Observe(twice, HangRead(12, covering: 2));
        await Assert.That(edited.Streak).IsEqualTo(1);
        await Assert.That(h.CanReuse(edited, 2, HistoryRoute.Warm, "xunit", 5)).IsFalse();
        // A kill in between restarts it too, and a later hang's overrun is its own, not the old streak's.
        var killed = RunHistory.Observe(HangRead(3), new HistoryEntry(HistoryVerdict.Killed, Killer: 9,
            Route: HistoryRoute.Warm, Covering: 1, Source: Reusable));
        await Assert.That(killed.HangOverrun).IsEqualTo(0);
        var hungAgain = RunHistory.Observe(killed, HangRead(12));
        await Assert.That(hungAgain.Streak).IsEqualTo(1);
        await Assert.That(hungAgain.HangOverrun).IsEqualTo(12);
        await Assert.That(h.CanReuse(hungAgain, 1, HistoryRoute.Warm, "xunit", 5)).IsFalse();
    }

    [Test]
    public async Task A_hard_kill_is_measured_against_the_limit_that_ended_it()
    {
        // Still running when it ran out its whole 10 s budget, on covering tests predicted at 1 s: the budget, not the
        // grace read past it.
        await Assert.That(WarmKills.HardKillOverrun(null, true, 10_400, 10_000, 1_500, 1_000, 50, 8)).IsEqualTo(10);
        await Assert.That(WarmKills.HardKillOverrun(null, true, 10_500, 10_000, 1_500, 2_100, 50, 8)).IsEqualTo(4);
        // Went silent past the 1.5 s window long before its 300 s budget (thousands of covering tests): what
        // the window covers is the slowest single test, not the whole set.
        await Assert.That(WarmKills.HardKillOverrun(null, true, 2_000, 300_000, 1_500, 80_000, 5, 8))
            .IsEqualTo(HistoryEntry.MaxOverrun);
        // A slow test leaves the window near it: 4x + 500 ms over 1.6 s.
        await Assert.That(WarmKills.HardKillOverrun(null, true, 7_400, 500_000, 7_000, 120_000, 1_625, 4))
            .IsEqualTo(4);
        // A test measured at 0 ms is a measurement; one never measured is not.
        await Assert.That(WarmKills.HardKillOverrun(null, true, 2_000, 300_000, 1_500, 80_000, 0, 8))
            .IsEqualTo(HistoryEntry.MaxOverrun);
        await Assert.That(WarmKills.HardKillOverrun(null, true, 2_000, 300_000, 1_500, 80_000, null, 8))
            .IsEqualTo(0);
        // The worker ended itself on a test that overstayed its own budget: what that budget leaves over the test.
        await Assert.That(WarmKills.HardKillOverrun(WorkerExit.Overstay, true, 1_900, 300_000, 1_500,
            80_000, 5, 8)).IsEqualTo(8);
        await Assert.That(WarmKills.HardKillOverrun(WorkerExit.Overstay, true, 1_900, 300_000, 1_500,
            80_000, 5, null)).IsEqualTo(0);
        // Killed from outside, as a memory cap on a busy machine does: says nothing.
        await Assert.That(WarmKills.HardKillOverrun(137, true, 2_000, 300_000, 1_500, 80_000, 5, 8)).IsEqualTo(0);
        await Assert.That(WarmKills.HardKillOverrun(143, true, 2_000, 300_000, 1_500, 80_000, 5, 8)).IsEqualTo(0);
        await Assert.That(WarmKills.HardKillOverrun(int.MinValue, true, 20, 300_000, 1_500, 80_000, 5, 8))
            .IsEqualTo(0);
        // A crash of its own (a stack overflow aborts, 134) has no budget in it: the most there is.
        await Assert.That(WarmKills.HardKillOverrun(134, true, 4_000, 300_000, 1_500, 80_000, 5, 8))
            .IsEqualTo(HistoryEntry.MaxOverrun);
        await Assert.That(WarmKills.HardKillOverrun(1, true, 20, 300_000, 1_500, 80_000, null, null))
            .IsEqualTo(HistoryEntry.MaxOverrun);
        // A worker without progress lines has no silence window: early and alive is no limit it knows.
        await Assert.That(WarmKills.HardKillOverrun(null, false, 2_000, 300_000, 1_500, 80_000, 5, 8)).IsEqualTo(0);
    }

    [Test]
    public async Task A_cooperative_timeout_is_measured_against_the_limit_that_fired()
    {
        // Answered at or after its whole budget: the budget or an overstay that took that long to unwind, so the lesser.
        await Assert.That(WarmKills.TimeoutOverrun(10_000, 10_000, 2_500, 8)).IsEqualTo(4);
        await Assert.That(WarmKills.TimeoutOverrun(6_100, 6_000, 1_200, 4)).IsEqualTo(4);
        await Assert.That(WarmKills.TimeoutOverrun(12_000, 10_000, 1_000, 6)).IsEqualTo(6);
        // Cancelled before it, on a test past its own budget: against that.
        await Assert.That(WarmKills.TimeoutOverrun(1_600, 10_000, 2_500, 8)).IsEqualTo(8);
        await Assert.That(WarmKills.TimeoutOverrun(1_600, 10_000, 2_500, null)).IsEqualTo(0);
    }

    [Test]
    public async Task A_test_overstay_is_measured_by_the_budget_closest_to_its_baseline()
    {
        var budget = new SweepBudget(
            new Dictionary<string, double> { ["fast"] = 5, ["slow"] = 1_000, ["zero"] = 0 },
            new Dictionary<string, double>(),
            timeoutSec: 10);
        // fast: the 1 s floor over 5 ms. slow: 4 x 1 s + 500 ms over 1 s.
        await Assert.That(budget.TryOverstayOverrun(["fast"], 10_000, out var fast)).IsTrue();
        await Assert.That(fast).IsEqualTo(200);
        await Assert.That(budget.TryOverstayOverrun(["fast", "slow"], 10_000, out var both)).IsTrue();
        await Assert.That(both).IsEqualTo(4);
        await Assert.That(budget.TryOverstayOverrun(["zero"], 10_000, out var zero)).IsTrue();
        await Assert.That(zero).IsEqualTo(HistoryEntry.MaxOverrun);
        // A test the coverage pass never timed may be the slow one.
        await Assert.That(budget.TryOverstayOverrun(["fast", "unmeasured"], 10_000, out _)).IsFalse();
        await Assert.That(budget.TrySlowestMs(["fast", "slow"], out var slowest)).IsTrue();
        await Assert.That(slowest).IsEqualTo(1_000);
        await Assert.That(budget.TrySlowestMs(["fast", "unmeasured"], out _)).IsFalse();
    }

    [Test]
    public async Task A_kill_is_trusted_without_a_second_reading_only_when_seen_before_on_a_known_test()
    {
        var h = Written();
        var e = new HistoryEntry(
            HistoryVerdict.Killed,
            Killer: 3,
            Route: HistoryRoute.Warm,
            Covering: 1,
            Source: Reusable);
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
            foreach (var k in keys.Where(
                k => h.RecheckTurn(k, new HistoryEntry(HistoryVerdict.Survived, SeenRun: h.Runs))))
            {
                turns[k]++;
            }
            h = h.Next(new Dictionary<ulong, HistoryEntry>(), Reusable, RunHistory.Today(TimeProvider.System));
        }
        await Assert.That(turns.Values.All(t => t == 1)).IsTrue();
    }

    [Test]
    public async Task A_fingerprint_ignores_order_and_counts_the_outside_any_test_marker()
    {
        await Assert.That(RunHistory.Fingerprint(["b", "a"])).IsEqualTo(RunHistory.Fingerprint(["a", "b"]));
        await Assert.That(RunHistory.Fingerprint(["a", "*"])).IsNotEqualTo(RunHistory.Fingerprint(["a"]));
        // A line break inside a name doesn't move the boundary between names.
        await Assert.That(RunHistory.Fingerprint(["a\nb", "c"])).IsNotEqualTo(RunHistory.Fingerprint(["a", "b\nc"]));
    }

    [Test]
    public async Task What_decided_a_verdict_includes_the_code_of_the_mutants_own_member()
    {
        string[] tests = ["T1\0code", "T2\0code"];
        var before = RunHistory.Covering(tests, "aaaa");
        // An edit elsewhere in the member moves it, as a change to a covering test does; the same member doesn't.
        await Assert.That(RunHistory.Covering(tests, "bbbb")).IsNotEqualTo(before);
        await Assert.That(RunHistory.Covering(tests.Reverse(), "aaaa")).IsEqualTo(before);
        await Assert.That(RunHistory.Covering(tests, null)).IsNotEqualTo(before);
        // A front-end that hashes no member keys on its tests alone.
        await Assert.That(RunHistory.Covering(tests, null)).IsEqualTo(RunHistory.Fingerprint(tests));

        // So a verdict observed under one member isn't reused under another, and a change under an edited member is
        // a new streak, not a flip.
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: before,
            Source: Reusable);
        var h = new RunHistory();
        await Assert.That(h.CanReuse(survivor, before, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        await Assert.That(h.CanReuse(survivor, RunHistory.Covering(tests, "bbbb"), HistoryRoute.Warm, "xunit", 5))
            .IsFalse();
        var killedAfterEdit = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm,
            Covering: RunHistory.Covering(tests, "bbbb"), Source: Reusable);
        await Assert.That(RunHistory.Observe(survivor, killedAfterEdit).Flips).IsEqualTo(0);
    }

    [Test]
    public async Task A_catalog_row_carries_its_member_hash()
    {
        var dir = Scratch();
        try
        {
            var cat = Path.Combine(dir, "mutants.json");
            File.WriteAllText(cat, """
                [
                  { "Id": 1, "DeclaringType": "Lib.C", "MethodName": "M", "Category": "Equality", "Symbol": "== -> !=",
                    "Replacement": "a != b", "File": "/src/C.cs", "StartLine": 3, "StartColumn": 5, "EndLine": 3,
                    "EndColumn": 11, "LineText": "    a == b", "Member": "0123456789abcdef" },
                  { "Id": 2, "DeclaringType": "Lib.C", "MethodName": "N", "Category": "Equality", "Symbol": "== -> !=",
                    "Replacement": "a != b", "File": "/src/C.cs", "StartLine": 9, "StartColumn": 5, "EndLine": 9,
                    "EndColumn": 11, "LineText": "    a == b" }
                ]
                """);
            var rows = BuildTooling.LoadCatalog(cat);
            await Assert.That(rows[0].MemberHash).IsEqualTo("0123456789abcdef");
            // A catalog from an older front-end has none.
            await Assert.That(rows[1].MemberHash).IsNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_hang_that_rests_on_its_files_tests_is_kept_as_a_kill_no_run_reuses()
    {
        List<Mutant> catalog = [At(1, "a.cs", 1, 1, 2), At(2, "a.cs", 2, 1, 2)];
        var history = new LoadedHistory(
            "",
            new RunHistory(),
            catalog.ToDictionary(m => m.Id, m => (ulong)m.Id),
            [],
            "");
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Timeout);
        ledger.Record(2, MutantStatus.Timeout);

        var observed = HistoryReuse.ObserveVerdicts(history, catalog, ledger.Snapshot(catalog),
            new TestNames(new Dictionary<string, string>()), new Dictionary<int, HistoryRoute>(), _ => 0,
            new Dictionary<int, byte>(), new HashSet<int>(), _ => null, new HashSet<int>(), _ => 0, new HashSet<int>(),
            unnamedKills: new HashSet<int> { 2 });

        await Assert.That(observed[1].Entry.Verdict).IsEqualTo(HistoryVerdict.Hung);
        await Assert.That(observed[2].Entry.Verdict).IsEqualTo(HistoryVerdict.Killed);
        await Assert.That(observed[2].Entry.Killer).IsNull();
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
        // An exact name doesn't hide a parameterized test the same short name could mean.
        var both = new TestNames(new Dictionary<string, string> { ["a"] = "Rows", ["b"] = "Rows(1)" });
        await Assert.That(both.ResolvePrinted("Rows")).IsEquivalentTo(new[] { "a", "b" });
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
        await Assert.That(TrustNotes.For(null, scan, reuse: new ReuseSummary(0, 0, 3, 0))).IsEmpty();
        var note = TrustNotes.For(null, scan, reuse: new ReuseSummary(12, 4, 3, 1, Narrowed: 5)).Single();
        await Assert.That(note.Facts).IsEquivalentTo(new TrustFact[]
        {
            new("Not run", "12 survived, 4 hung"),
            new("Only new or changed tests run", "5 survived"),
            new("Spot-checked", "3 run again: 1 disagreed (no longer reused)"),
        });
        // A run whose reused keys were all off their re-run turn claims no agreement.
        var noRecheck = TrustNotes.For(null, scan, reuse: new ReuseSummary(1, 0, 0, 0)).Single();
        await Assert.That(noRecheck.Facts).Contains(new TrustFact("Spot-checked", "none run again this time"));
        // One run again that came to no verdict is not called agreement either.
        var undecided = TrustNotes.For(null, scan, reuse: new ReuseSummary(1, 0, 0, 0, Undecided: 2)).Single();
        await Assert.That(undecided.Facts)
            .Contains(new TrustFact("Spot-checked", "2 run again: no verdict to compare"));
    }
}

/// <summary>A flipped mutant is never reused again, so only a flip under unchanged covering tests counts: one
/// that came with a change to what decided the verdict is no sign of flakiness.</summary>
public class RunHistoryFlipTests
{
    [Test]
    public async Task A_hang_is_reused_only_under_the_same_timeout()
    {
        // Hung three runs in a row under a 10 s ceiling; raising --timeout to 30 s may let it finish and survive.
        var hung = new HistoryEntry(HistoryVerdict.Hung, Route: HistoryRoute.Warm, Covering: 1, Streak: 3,
            Source: Source with { TimeoutSec = 10 });
        var h = new RunHistory();
        await Assert.That(h.CanReuse(hung, 1, HistoryRoute.Warm, "xunit", 5, timeoutSec: 10)).IsTrue();
        await Assert.That(h.CanReuse(hung, 1, HistoryRoute.Warm, "xunit", 5, timeoutSec: 30)).IsFalse();
        // A survivor or a kill doesn't depend on the ceiling.
        var survived = hung with { Verdict = HistoryVerdict.Survived };
        await Assert.That(h.CanReuse(survived, 1, HistoryRoute.Warm, "xunit", 5, timeoutSec: 30)).IsTrue();
    }

    [Test]
    public async Task The_timeout_round_trips()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "history-timeout", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "h.bin");
            var h = new RunHistory();
            h.Entries[1] = new HistoryEntry(HistoryVerdict.Hung, Source: Source with { TimeoutSec = 25 });
            h.Write(path);
            await Assert.That(RunHistory.Load(path, TextWriter.Null).Entries[1].Source!.TimeoutSec).IsEqualTo(25);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static readonly HistorySource Source = new("", VerdictEpoch.Engine, "xunit", 5);

    [Test]
    public async Task A_survivor_killed_by_a_newly_added_test_has_not_flipped()
    {
        // Survived three runs with covering tests {A}; then a test B is added that kills it.
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Streak: 3,
            Source: Source);
        var killedByB = new HistoryEntry(HistoryVerdict.Killed, Killer: 42, Route: HistoryRoute.Warm, Covering: 2,
            Source: Source);
        var killed = RunHistory.Observe(survivor, killedByB);

        // The covering set changed with the verdict: nothing flaked, and a flip would bar it from reuse for good.
        await Assert.That(killed.Flips).IsEqualTo(0);
        // B goes again, and so does its kill: the survivor is as steady as it was.
        var back = RunHistory.Observe(killed, survivor with { Streak = 1 });
        await Assert.That(new RunHistory().CanReuse(back, 1, HistoryRoute.Warm, "xunit", 5)).IsTrue();
    }

    [Test]
    public async Task A_kill_contradicts_last_runs_survivor_only_under_the_same_tests_and_setup()
    {
        // A survivor's kill this run is read again in a fresh worker: a lane's leftovers can fail the next test.
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Flips: 1,
            Source: Source with { Setup = "s" });
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.Warm, "xunit", "s")).IsTrue();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 2, HistoryRoute.Warm, "xunit", "s")).IsFalse();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.WarmFirst, "xunit", "s")).IsFalse();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.Warm, "nunit", "s")).IsFalse();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.Warm, "xunit", "t")).IsFalse();
        await Assert.That(RunHistory.SurvivedLastRun(survivor with { Verdict = HistoryVerdict.Killed, Killer = 3 }, 1,
            HistoryRoute.Warm, "xunit", "s")).IsFalse();
    }

    [Test]
    public async Task A_streak_restarts_when_what_decided_it_changes()
    {
        var hung = new HistoryEntry(HistoryVerdict.Hung, Route: HistoryRoute.Warm, Covering: 1, Streak: 3,
            Source: Source with { TimeoutSec = 10, Setup = "s" });
        var again = hung with { Streak = 1 };
        await Assert.That(RunHistory.Observe(hung, again).Streak).IsEqualTo(4);
        // One hang under a larger ceiling is one observation there.
        var at30 = RunHistory.Observe(hung, again with { Source = hung.Source! with { TimeoutSec = 30 } });
        await Assert.That(at30.Streak).IsEqualTo(1);
        await Assert.That(new RunHistory().CanReuse(at30, 1, HistoryRoute.Warm, "xunit", 5, 30, "s")).IsFalse();
        // So do edited covering tests and another setup.
        await Assert.That(RunHistory.Observe(hung, again with { Covering = 2 }).Streak).IsEqualTo(1);
        await Assert.That(RunHistory.Observe(hung, again with { Source = hung.Source! with { Setup = "t" } }).Streak)
            .IsEqualTo(1);
    }

    [Test]
    public async Task Opposite_verdicts_under_another_setup_are_not_a_flip()
    {
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1,
            Source: Source with { Setup = "tf=net8.0" });
        var killed = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1,
            Source: Source with { Setup = "tf=net10.0" });
        await Assert.That(RunHistory.Observe(survivor, killed).Flips).IsEqualTo(0);
        await Assert.That(RunHistory.Observe(survivor, killed with { Source = survivor.Source }).Flips).IsEqualTo(1);
    }

    [Test]
    public async Task A_verdict_unobserved_for_two_rotations_is_rechecked_whatever_the_rotation()
    {
        // Alternating --filter scopes see only one parity of the shared run counter; age catches what the rotation
        // never reaches.
        var h = new RunHistory { Runs = 100 };
        const ulong key = 7; // 7 % 20 != 100 % 20
        await Assert.That(h.RecheckTurn(key, new HistoryEntry(HistoryVerdict.Survived, SeenRun: 90))).IsFalse();
        await Assert.That(h.RecheckTurn(key, new HistoryEntry(HistoryVerdict.Survived, SeenRun: 60))).IsTrue();
        await Assert.That(h.RecheckTurn(20, new HistoryEntry(HistoryVerdict.Survived, SeenRun: 99))).IsTrue();
        // A run stamps what it observes with its own number, and the number round-trips.
        var next = h.Next(new Dictionary<ulong, HistoryEntry> { [key] = new(HistoryVerdict.Survived) }, Source, 1);
        await Assert.That(next.Entries[key].SeenRun).IsEqualTo(100u);
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "history-seenrun", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "h.bin");
            next.Write(path);
            await Assert.That(RunHistory.Load(path, TextWriter.Null).Entries[key].SeenRun).IsEqualTo(100u);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task A_reused_verdict_ages_from_the_day_it_last_ran()
    {
        // A reused verdict isn't observed, so the next history keeps the day it last ran, and it falls due for a
        // refresh once that is more than RefreshDays ago.
        const int ran = 20_000;
        var h = new RunHistory();
        h.Entries[5] = new HistoryEntry(HistoryVerdict.Survived, SeenDay: ran);
        var later = ran + RunHistory.RefreshDays + 1;
        var next = h.Next(new Dictionary<ulong, HistoryEntry>(), Source, later);
        await Assert.That(next.Entries[5].SeenDay).IsEqualTo(ran);
        await Assert.That(RunHistory.DueRefresh(next.Entries[5], ran + RunHistory.RefreshDays)).IsFalse();
        await Assert.That(RunHistory.DueRefresh(next.Entries[5], later)).IsTrue();
        // An entry that never recorded a day says nothing about its age.
        await Assert.That(RunHistory.DueRefresh(new HistoryEntry(HistoryVerdict.Survived), later)).IsFalse();
    }

    [Test]
    public async Task A_cold_mutant_killed_after_the_suite_changed_has_not_flipped()
    {
        // Cold mutants share one covering key; the suite fingerprint is what says the tests changed.
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Cold, Covering: 9, Flips: 1,
            Source: Source with { Suite = 5 });
        var killed = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Cold, Covering: 9,
            Source: Source with { Suite = 6 });
        await Assert.That(RunHistory.Observe(survivor, killed).Flips).IsEqualTo(0);
        // Under the same suite it is a flip.
        await Assert.That(RunHistory.Observe(survivor, killed with { Source = Source with { Suite = 5 } }).Flips)
            .IsEqualTo(2);
        // A move between routes explains it too.
        var warm = killed with { Route = HistoryRoute.Warm, Source = Source with { Suite = 5 } };
        await Assert.That(RunHistory.Observe(survivor, warm).Flips).IsEqualTo(0);
    }

    [Test]
    public async Task Flips_seen_under_other_covering_tests_are_forgotten()
    {
        // Flipped twice under covering tests {A}; then a test is edited, and it survives steadily under {A'}.
        var flaky = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Flips: 2,
            Source: Source);
        var underEdited = flaky with { Covering = 2, Flips = 0 };
        var once = RunHistory.Observe(flaky, underEdited);

        // The flips said nothing about how {A'} decides it: it runs once under {A'}, then reuse may resume.
        await Assert.That(once.Flips).IsEqualTo(0);
        await Assert.That(new RunHistory().CanReuse(once, 2, HistoryRoute.Warm, "xunit", 5)).IsTrue();
        // Under the same tests, the flips stand.
        await Assert.That(RunHistory.Observe(flaky, flaky with { Flips = 0 }).Flips).IsEqualTo(2);
    }
}

/// <summary>One history file per target project serves every test project, target framework and configuration that
/// tests it, so a verdict is reused only under its own.</summary>
public class RunHistorySetupTests
{
    private static readonly string Unit = RunHistory.SetupOf(
        "../tests/Unit/Unit.csproj",
        ".NETCoreApp,Version=v10.0",
        "Debug");

    private static HistoryEntry Survivor(string setup) => new(HistoryVerdict.Survived, Route: HistoryRoute.Warm,
        Covering: 1, Source: new HistorySource("", VerdictEpoch.Engine, "xunit", 5, Setup: setup));

    [Test]
    public async Task A_verdict_is_reused_only_by_its_own_test_project_framework_configuration_and_optimization()
    {
        var h = new RunHistory();
        await Assert.That(h.CanReuse(Survivor(Unit), 1, HistoryRoute.Warm, "xunit", 5, setup: Unit)).IsTrue();
        foreach (var other in new[]
        {
            RunHistory.SetupOf("../tests/Integration/Integration.csproj", ".NETCoreApp,Version=v10.0", "Debug"),
            RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v8.0", "Debug"),
            RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Release"),
            RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug", optimized: true),
        })
        {
            await Assert.That(h.CanReuse(Survivor(Unit), 1, HistoryRoute.Warm, "xunit", 5, setup: other)).IsFalse();
        }
    }

    [Test]
    public async Task A_survivor_under_a_test_selection_is_reused_only_under_the_same_selection()
    {
        // A run that leaves tests out records its survivors against its selection, so repeating it reuses them
        // and a run of more (or other) tests doesn't.
        static string Setup(string? include, string? exclude) => RunHistory.SetupOf(
            "../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug", TestSelection.From(include, exclude));

        var h = new RunHistory();
        var selected = Setup(null, "*EndToEnd*,SlowTests");
        await Assert.That(h.CanReuse(Survivor(selected), 1, HistoryRoute.Warm, "xunit", 5, setup: selected)).IsTrue();
        await Assert.That(h.CanReuse(Survivor(selected), 1, HistoryRoute.Warm, "xunit", 5,
            setup: Setup(null, " SlowTests ,*EndToEnd*"))).IsTrue();
        foreach (var other in new[] { Unit, Setup(null, "*EndToEnd*"), Setup("*EndToEnd*,SlowTests", null) })
        {
            await Assert.That(h.CanReuse(Survivor(selected), 1, HistoryRoute.Warm, "xunit", 5, setup: other)).IsFalse();
            await Assert.That(h.CanReuse(Survivor(other), 1, HistoryRoute.Warm, "xunit", 5, setup: selected)).IsFalse();
        }

        // No selection leaves the setup's spelling unchanged, so older histories carry over.
        await Assert.That(Setup(null, null)).IsEqualTo(Unit);
    }

    [Test]
    public async Task An_optimized_target_is_its_own_setup_and_an_unoptimized_one_reads_as_before()
    {
        // Optimized code can decide a mutant differently (a recursion that overflows only unoptimized), so neither
        // build reuses the other's verdicts. --no-optimize spells the setup without the flag, so older histories carry
        // over to it.
        var optimized = RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug",
            optimized: true);
        await Assert.That(optimized).IsEqualTo(Unit + ";optimize");
        var h = new RunHistory();
        await Assert.That(h.CanReuse(Survivor(optimized), 1, HistoryRoute.Warm, "xunit", 5, setup: optimized)).IsTrue();
        await Assert.That(h.CanReuse(Survivor(Unit), 1, HistoryRoute.Warm, "xunit", 5, setup: optimized)).IsFalse();
        await Assert.That(h.CanReuse(Survivor(optimized), 1, HistoryRoute.Warm, "xunit", 5, setup: Unit)).IsFalse();
    }

    [Test]
    public async Task A_verdict_from_another_platform_is_not_reused()
    {
        string On(
            string platform) => RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug",
            platform: platform);

        var h = new RunHistory();
        await Assert.That(
                h.CanReuse(Survivor(On("linux-x64")), 1, HistoryRoute.Warm, "xunit", 5, setup: On("linux-x64")))
            .IsTrue();
        await Assert.That(
                h.CanReuse(Survivor(On("linux-x64")), 1, HistoryRoute.Warm, "xunit", 5, setup: On("macos-arm64")))
            .IsFalse();
        await Assert.That(RunHistory.Platform).Contains("-");
    }

    [Test]
    public async Task An_edit_to_the_suites_runner_settings_is_a_new_setup()
    {
        // testconfig.json's "xUnit" section and xunit.runner.json decide how the tests run (collections in
        // parallel or not), so a verdict decided under one version of them is not reused under another.
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "runner-settings", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Path.Combine(dir, "Unit.Tests.dll");

            string Setup() => RunHistory.SetupOf("../tests/Unit/Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug",
                runnerSettings: RunHistory.RunnerSettingsOf(dll));

            // No settings files: spelled as before, so older histories carry over.
            await Assert.That(Setup()).IsEqualTo(Unit);
            // A testconfig.json that isn't the suite's own isn't read, so it isn't keyed either.
            File.WriteAllText(Path.Combine(dir, "Other.Tests.testconfig.json"), "{}");
            await Assert.That(Setup()).IsEqualTo(Unit);

            File.WriteAllText(Path.Combine(dir, "Unit.Tests.testconfig.json"),
                """{ "xUnit": { "parallelizeTestCollections": false } }""");
            var serial = Setup();
            await Assert.That(serial).IsNotEqualTo(Unit);
            await Assert.That(Setup()).IsEqualTo(serial);

            File.WriteAllText(Path.Combine(dir, "Unit.Tests.testconfig.json"),
                """{ "xUnit": { "parallelizeTestCollections": true } }""");
            var parallel = Setup();
            await Assert.That(parallel).IsNotEqualTo(serial);

            File.WriteAllText(Path.Combine(dir, "xunit.runner.json"), """{ "maxParallelThreads": 1 }""");
            await Assert.That(Setup()).IsNotEqualTo(parallel);

            var h = new RunHistory();
            await Assert.That(
                h.CanReuse(Survivor(serial), 1, HistoryRoute.Warm, "xunit", 5, setup: parallel)).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task The_setup_round_trips_and_a_backslash_path_reads_the_same()
    {
        await Assert.That(RunHistory.SetupOf("..\\tests\\Unit\\Unit.csproj", ".NETCoreApp,Version=v10.0", "Debug"))
            .IsEqualTo(Unit);
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "history-setup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "h.bin");
            var h = new RunHistory();
            h.Entries[1] = Survivor(Unit);
            h.Write(path);
            await Assert.That(RunHistory.Load(path, TextWriter.Null).Entries[1].Source!.Setup).IsEqualTo(Unit);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public async Task The_target_framework_is_read_from_the_assembly_the_tests_load()
    {
        await Assert.That(RunHistory.TargetFrameworkOf(typeof(RunHistory).Assembly.Location))
            .StartsWith(".NETCoreApp,Version=v");
        await Assert.That(RunHistory.TargetFrameworkOf(Path.Combine(Path.GetTempPath(), "no-such.dll"))).IsEqualTo("");
    }
}
