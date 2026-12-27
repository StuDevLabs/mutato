using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The worker stdio protocol, round-tripped: every reply line a warm host emits is built by
/// a WorkerProtocol.Format* method and read back by the matching Parse — one producer, one
/// consumer, pinned here so they cannot drift. The RUN command gets the same treatment
/// (Format in the orchestrator, Parse in WarmHostLoop), including the two-level separator
/// scheme (tab between tests, U+001F between uid and its budget) that exists because TUnit
/// tree-node uids may contain spaces.
/// </summary>
public class WorkerProtocolTests
{
    private const char Us = (char)0x1F; // the uid⟷budget separator

    [Test]
    public async Task The_overstaying_test_round_trips()
    {
        // The watchdog names the test it ends a run on, uids with spaces included.
        var w = new StringWriter();
        WorkerProtocol.Overstay(w, 12, "a uid with spaces");
        var line = w.ToString().TrimEnd('\r', '\n');

        await Assert.That(line).IsEqualTo("OVS 12 a uid with spaces");
        await Assert.That(WorkerProtocol.ParseOverstay(line)).IsEqualTo("a uid with spaces");
        await Assert.That(WorkerProtocol.ParseOverstay("PRG 12 idle")).IsNull();
        await Assert.That(WorkerProtocol.ParseOverstay("OVS 12")).IsNull();
    }

    [Test]
    public async Task The_mutants_ticks_round_trip_and_read_as_a_rate()
    {
        // The worker reports how often the active mutant's code has run, on its own clock.
        var w = new StringWriter();
        WorkerProtocol.Ticks(w, 12, 1_000, 5_000_000);
        var line = w.ToString().TrimEnd('\r', '\n');

        await Assert.That(line).IsEqualTo("TCK 12 1000 5000000");
        await Assert.That(WorkerProtocol.ParseTicks(line)).IsEqualTo((12, 1_000L, 5_000_000L));
        await Assert.That(WorkerProtocol.ParseTicks("PRG 12 idle")).IsNull();
        await Assert.That(WorkerProtocol.ParseTicks("TCK 12 1000")).IsNull();

        var rate = new TickRate();
        rate.Read((12, 1_000, 5_000_000), now: 100);
        // One line is no rate yet.
        await Assert.That(rate.Fresh(now: 100, maxAgeMs: 500)).IsNull();
        rate.Read((12, 1_250, 5_500_000), now: 350);
        await Assert.That(rate.Fresh(now: 400, maxAgeMs: 500)).IsEqualTo(new MutantTicks(12, 2_000_000));
        // Stale once the worker stops saying: a run that ended ticks no more.
        await Assert.That(rate.Fresh(now: 900, maxAgeMs: 500)).IsNull();
        // Another mutant's count isn't this one's: it starts afresh.
        rate.Read((13, 1_500, 5_600_000), now: 600);
        await Assert.That(rate.Fresh(now: 600, maxAgeMs: 500)).IsNull();
        rate.Read((13, 1_750, 5_600_100), now: 850);
        await Assert.That(rate.Fresh(now: 850, maxAgeMs: 500)).IsEqualTo(new MutantTicks(13, 400));
        rate.Reset();
        await Assert.That(rate.Fresh(now: 850, maxAgeMs: 500)).IsNull();
    }

    [Test]
    public async Task Run_command_round_trips_through_format_and_parse()
    {
        var line = RunCommand.Format(7, 45_000, 1_500, 2.5,
            new[] { ("Namespace.Class.Test#0", 5_000), ("a uid with spaces", 250) });

        var cmd = RunCommand.Parse(line);
        await Assert.That(cmd).IsNotNull();
        await Assert.That(cmd!.MutantId).IsEqualTo(7);
        await Assert.That(cmd.TimeoutMs).IsEqualTo(45_000);
        // head[3] — inactivityMs — historically had four parsers and NO consumer; the single
        // parser reads it, and this assertion pins the slot so the wire format can't shift.
        await Assert.That(cmd.InactivityMs).IsEqualTo(1_500);
        await Assert.That(cmd.EnvelopeCeiling).IsEqualTo(2.5);
        await Assert.That(cmd.Tests.Count).IsEqualTo(2);
        await Assert.That(cmd.Tests[0]).IsEqualTo(("Namespace.Class.Test#0", 5_000));
        await Assert.That(cmd.Tests[1]).IsEqualTo(("a uid with spaces", 250));
    }

    [Test]
    public async Task Run_command_wire_shape_is_pinned()
    {
        // The exact bytes, not just the round trip: this test is the line's spec.
        var line = RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100) });
        await Assert.That(line).IsEqualTo($"RUN 3 30000 500 0\tA{Us}100");
    }

    [Test]
    public async Task Run_command_head_defaults_match_the_historical_parsers()
    {
        // A short head parses with the defaults every host hard-coded: 30s total, no
        // inactivity window, envelope guard off, no tests.
        var cmd = RunCommand.Parse("RUN 12");
        await Assert.That(cmd).IsNotNull();
        await Assert.That(cmd!.TimeoutMs).IsEqualTo(30_000);
        await Assert.That(cmd.InactivityMs).IsEqualTo(0);
        await Assert.That(cmd.EnvelopeCeiling).IsEqualTo(0);
        await Assert.That(cmd.Tests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Run_command_rejects_non_run_and_malformed_lines()
    {
        await Assert.That(RunCommand.Parse(null)).IsNull();
        await Assert.That(RunCommand.Parse("COVER /tmp/x")).IsNull();
        await Assert.That(RunCommand.Parse("RUN")).IsNull();
        await Assert.That(RunCommand.Parse("RUN notanumber 5")).IsNull();
        // A stray tab yields an empty uid — rejected, not passed downstream as a phantom
        // filter entry.
        await Assert.That(RunCommand.Parse("RUN 1 1000 0 0\t")).IsNull();
        await Assert.That(RunCommand.Parse($"RUN 1 1000 0 0\tA{Us}100\t\tB{Us}50")).IsNull();
    }

    [Test]
    public async Task Run_command_head_tolerates_repeated_spaces()
    {
        // Repeated spaces must not shift the head slots and silently swap real budgets for
        // the defaults.
        var cmd = RunCommand.Parse("RUN  5   1000 250  1.5");
        await Assert.That(cmd).IsNotNull();
        await Assert.That(cmd!.MutantId).IsEqualTo(5);
        await Assert.That(cmd.TimeoutMs).IsEqualTo(1_000);
        await Assert.That(cmd.InactivityMs).IsEqualTo(250);
        await Assert.That(cmd.EnvelopeCeiling).IsEqualTo(1.5);
    }

    [Test]
    public async Task Test_without_budget_parses_to_the_no_budget_sentinel()
    {
        var cmd = RunCommand.Parse("RUN 1 1000 0 0\tbudgetless-uid");
        await Assert.That(cmd!.Tests[0]).IsEqualTo(("budgetless-uid", RunCommand.NoBudget));
    }

    [Test]
    public async Task Res_round_trips_including_the_cancelled_flag()
    {
        var plain = RunResult.Parse(WorkerProtocol.FormatRes(9, 4, 1, cancelled: false));
        await Assert.That(plain).IsEqualTo(new RunResult(9, 4, 1, Cancelled: false));

        var cancelled = RunResult.Parse(WorkerProtocol.FormatRes(9, 0, 0, cancelled: true));
        await Assert.That(cancelled).IsEqualTo(new RunResult(9, 0, 0, Cancelled: true));

        // A guard kill rides the cancelled field as 2: not cancelled, and marked.
        var guardKill = RunResult.Parse(WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, guardKill: true));
        await Assert.That(guardKill).IsEqualTo(new RunResult(9, 0, 1, Cancelled: false, GuardKill: true));
    }

    [Test]
    public async Task Res_round_trips_the_carried_origin()
    {
        var r = RunResult.Parse(WorkerProtocol.FormatRes(9, 3, 1, cancelled: false, "T", "boom",
            carriedFrom: 4));
        await Assert.That(r).IsEqualTo(new RunResult(9, 3, 1, Cancelled: false, KilledBy: "T", Detail: "boom",
            CarriedFrom: 4));
    }

    [Test]
    public async Task Res_from_an_older_worker_parses_with_nothing_carried()
    {
        await Assert.That(RunResult.Parse("RES 9 3 1 0")).IsEqualTo(new RunResult(9, 3, 1, Cancelled: false));
    }

    [Test]
    public async Task Res_carries_the_first_failing_test_and_its_message()
    {
        // A uid may contain spaces (TUnit tree-node ids) and a message may contain anything —
        // the kill's provenance must survive the line intact, minus the separators.
        var line = WorkerProtocol.FormatRes(9, 3, 1, cancelled: false,
            killedBy: "Ns.Class.Test(a: 1)", detail: "Assert failed\tat line\r\nnext");
        var r = RunResult.Parse(line);
        await Assert.That(r).IsEqualTo(new RunResult(9, 3, 1, Cancelled: false,
            KilledBy: "Ns.Class.Test(a: 1)", Detail: "Assert failed at line  next"));
    }

    [Test]
    public async Task Res_truncates_a_long_failure_message()
    {
        var r = RunResult.Parse(WorkerProtocol.FormatRes(1, 0, 1, cancelled: false,
            killedBy: "T", detail: new string('x', 5000)));
        await Assert.That(r!.Value.Detail!.Length).IsLessThanOrEqualTo(WorkerProtocol.MaxDetailChars);
        await Assert.That(r.Value.Detail).EndsWith("…");
    }

    [Test]
    public async Task Res_says_a_failure_named_a_snapshot_file_even_past_the_detail_cap()
    {
        // Shouldly's message reaches the path only after its instructions.
        var message = "ShouldMatchApprovedException: " + new string('x', 400) + " cp \"/src/T.Run.received.txt\"";
        var r = RunResult.Parse(WorkerProtocol.FormatRes(1, 0, 1, cancelled: false, "T", message))!.Value;

        await Assert.That(r.Detail).DoesNotContain(".received.");
        await Assert.That(r.Collision).IsEqualTo("T.Run.received.txt");
        await Assert.That(
                RunResult.Parse(WorkerProtocol.FormatRes(1, 0, 1, cancelled: false, "T", "boom"))!.Value.Collision)
            .IsNull();
    }

    [Test]
    [Arguments("Could not find file '/src/T.Run.received.txt'.", "T.Run.received.txt")] // Shouldly, collided
    [Arguments("cp \"/src/T.Run.received.cs\" \"/src/T.Run.approved.cs\"", "T.Run.received.cs")] // Shouldly, mismatch
    [Arguments("NotEqual: ¶   - Received: T.Run_a=1.DotNet10_0.received.txt ¶ Verified: x", "T.Run_a=1.DotNet10_0.received.txt")] // Verify
    [Arguments("received 3 items", null)]
    [Arguments("cleanup failure — IOException: /src/T.Run.received.txt is locked", null)] // charged to an unrelated test
    public async Task A_snapshot_file_is_found_by_its_name_alone(string message, string? expected) =>
        await Assert.That(SnapshotFiles.NameIn(message)).IsEqualTo(expected);

    [Test]
    [Arguments("IOException: Failed to bind to address http://127.0.0.1:5000: address already in use.", true)] // Kestrel
    [Arguments("SocketException (98): Address already in use", true)] // Linux, macOS
    [Arguments("Only one usage of each socket address (protocol/network address/port) is normally permitted.", true)] // Windows
    [Arguments("Failed to listen on prefix 'http://+:80/' because it conflicts with an existing registration on the machine.", true)]
    [Arguments("Unhandled exception. System.InvalidOperationException: bind failed", true)] // a server's own bind(2)
    [Arguments("cleanup failure — IOException: address already in use", false)] // charged to an unrelated test
    [Arguments("Assert.Equal() Failure: the address is already taken", false)]
    [Arguments(null, false)]
    public async Task A_port_in_use_is_a_collision(string? message, bool collision) =>
        await Assert.That(Collisions.NameIn(message)).IsEqualTo(collision ? Collisions.Port : null);

    [Test]
    public async Task A_port_in_use_named_past_the_detail_cap_still_marks_the_kill()
    {
        var detail = new string('x', WorkerProtocol.MaxDetailChars) + " address already in use";
        var warm = RunResult.Parse(WorkerProtocol.FormatRes(1, 0, 1, cancelled: false, "T", detail))!.Value;

        await Assert.That(warm.Collision).IsEqualTo(Collisions.Port);
        await Assert.That(ColdVerdict.ParseKilledBy(ColdVerdict.FormatKilledBy("T", detail))!.Value.Collision)
            .IsEqualTo(Collisions.Port);
    }

    [Test]
    public async Task Leftovers_are_only_the_snapshot_files_a_run_added_outside_build_output()
    {
        var root = Directory.CreateTempSubdirectory("mutato-snapshots").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            var existing = Path.Combine(root, "A.received.txt");
            File.WriteAllText(existing, "the user's");
            var before = SnapshotFiles.Present(root);

            var added = Path.Combine(root, "B.received.txt");
            var approved = Path.Combine(root, "B.approved.txt");
            var built = Path.Combine(root, "bin", "C.received.txt");
            foreach (var file in new[] { added, approved, built })
            {
                File.WriteAllText(file, "");
            }

            await Assert.That(SnapshotFiles.RemoveLeftovers(root, before)).IsEqualTo(1);
            await Assert.That(File.Exists(added)).IsFalse();
            await Assert.That(File.Exists(existing)).IsTrue();
            await Assert.That(File.Exists(approved)).IsTrue();
            await Assert.That(File.Exists(built)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task VerifiedChanges_names_rewritten_added_and_removed_verified_files_outside_build_output()
    {
        var root = Directory.CreateTempSubdirectory("mutato-verified").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            var verified = Path.Combine(root, "T.Run.verified.txt");
            File.WriteAllText(verified, "approved");
            var before = SnapshotFiles.VerifiedStamps(root);

            await Assert.That(SnapshotFiles.VerifiedChanges(root, before)).IsEmpty();

            // Build output does not count.
            File.WriteAllText(Path.Combine(root, "bin", "Ignored.verified.txt"), "ignored");
            await Assert.That(SnapshotFiles.VerifiedChanges(root, before)).IsEmpty();

            // Rewriting a verified snapshot is detected.
            File.WriteAllText(verified, "mutated-output");
            await Assert.That(SnapshotFiles.VerifiedChanges(root, before)).IsEquivalentTo([verified]);

            var added = Path.Combine(root, "T.Other.verified.txt");
            File.WriteAllText(added, "mutated-output");
            File.Delete(verified);
            await Assert.That(SnapshotFiles.VerifiedChanges(root, before)).IsEquivalentTo([verified, added]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task HasOtherApprovalAssembly_detects_non_verify_approval_dlls_in_test_dir()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-approval-dlls").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "Verify.dll"), "");
            await Assert.That(SnapshotFiles.HasOtherApprovalAssembly(dir)).IsFalse();

            File.WriteAllText(Path.Combine(dir, "Shouldly.dll"), "");
            await Assert.That(SnapshotFiles.HasOtherApprovalAssembly(dir)).IsTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Underran_flags_only_a_completed_zero_failure_shortfall()
    {
        // The load-bearing gate: a zero-failure run that matched fewer tests
        // than covered the mutant is the exact shape of a false Survived.
        await Assert.That(new RunResult(1, 2, 0, false).UnderRan(3)).IsTrue();
        await Assert.That(new RunResult(1, 3, 0, false).UnderRan(3)).IsFalse(); // all ran
        await Assert.That(new RunResult(1, 2, 1, false).UnderRan(3)).IsFalse(); // a failure decides
        await Assert.That(new RunResult(1, 2, 0, true).UnderRan(3)).IsFalse(); // cancelled ≠ completed
    }

    [Test]
    public async Task A_credited_skip_counts_as_ran()
    {
        // Tests that run the code, then Assert.Ignore, cover the mutant and can
        // never pass. The worker reports only the skips of tests the baseline skipped too, each once.
        await Assert.That(new RunResult(1, 1119, 0, false, Skipped: 84).UnderRan(1203)).IsFalse();
        await Assert.That(new RunResult(1, 0, 0, false, Skipped: 1).UnderRan(1)).IsFalse(); // covered by a skip alone
        // A worker that ran nothing has no skips to credit either.
        await Assert.That(new RunResult(1, 0, 0, false).UnderRan(3)).IsTrue();
        await Assert.That(new RunResult(1, 1119, 0, false, Skipped: 84).Ran).IsEqualTo(1203);
    }

    [Test]
    public async Task Run_command_marks_the_tests_the_baseline_skipped()
    {
        var line = RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100), ("B", 200) },
            new HashSet<string> { "B", "not covering" });
        await Assert.That(line).IsEqualTo($"RUN 3 30000 500 0\tA{Us}100\tB{Us}200{Us}s");

        var cmd = RunCommand.Parse(line)!;
        await Assert.That(cmd.Tests).IsEquivalentTo(new[] { ("A", 100), ("B", 200) });
        await Assert.That(cmd.SkippedInBaseline).IsEquivalentTo(new[] { "B" });
        await Assert.That(RunCommand.Parse($"RUN 3 30000 500 0\tA{Us}100")!.SkippedInBaseline).IsEmpty();
    }

    [Test]
    public async Task Res_skip_count_rides_last_with_placeholders_before_it()
    {
        var full = WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, runMs: 12.34, testMs: 5.5, messageHash: "abc",
            skipped: 4);
        await Assert.That(full).IsEqualTo("RES 9 3 0 0 0 12.3 5.5 abc 4");
        await Assert.That(RunResult.Parse(full)!.Value.Skipped).IsEqualTo(4);

        var noHash = WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, runMs: 1, testMs: 2, skipped: 4);
        await Assert.That(noHash).IsEqualTo("RES 9 3 0 0 0 1.0 2.0 - 4");
        await Assert.That(RunResult.Parse(noHash)!.Value.MessageHash).IsNull();
        await Assert.That(RunResult.Parse(noHash)!.Value.Skipped).IsEqualTo(4);

        var untimed = WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, skipped: 4);
        await Assert.That(untimed).IsEqualTo("RES 9 3 0 0 0 - - - 4");
        await Assert.That(RunResult.Parse(untimed)!.Value).IsEqualTo(new RunResult(9, 3, 0, false, Skipped: 4));

        // No skips: the line is what it always was.
        await Assert.That(WorkerProtocol.FormatRes(9, 3, 0, cancelled: false)).IsEqualTo("RES 9 3 0 0 0");
        await Assert.That(RunResult.Parse("RES 9 3 0 0 0 1.0 2.0 abc")!.Value.Skipped).IsEqualTo(0);

        // The passed tests ride last: the covering tests with a pass, each once, which is what Ran counts.
        var counted = WorkerProtocol.FormatRes(9, 5, 0, cancelled: false, runMs: 1, testMs: 2, passedTests: 2);
        await Assert.That(counted).IsEqualTo("RES 9 5 0 0 0 1.0 2.0 - - 2");
        var parsed = RunResult.Parse(counted)!.Value;
        await Assert.That((parsed.Passed, parsed.PassedTests, parsed.Skipped, parsed.Ran)).IsEqualTo((5, 2, 0, 2));
        // A line without them (no worker run writes one) falls back to the passing results.
        await Assert.That(RunResult.Parse("RES 9 5 0 0 0 1.0 2.0 - 1")!.Value.Ran).IsEqualTo(6);
    }

    /// <summary>The reach of the active mutant's own point rides last: U when it never ran, P&lt;n&gt; when n passing
    /// tests ran without it. A line without it, from a worker that doesn't track it, reads as reached, so an unknown
    /// reach never sends a survivor to a second reading.</summary>
    [Test]
    public async Task Reach_rides_last_and_an_absent_one_reads_as_reached()
    {
        var never = WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, runMs: 1, testMs: 2, passedTests: 3,
            reach: Reach.Never);
        await Assert.That(never).IsEqualTo("RES 9 3 0 0 0 1.0 2.0 - - 3 U");
        await Assert.That(RunResult.Parse(never)!.Value.Reach.NeverRan).IsTrue();
        await Assert.That(RunResult.Parse(never)!.Value.PassedTests).IsEqualTo(3);

        var partial = WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, runMs: 1, testMs: 2, passedTests: 3,
            reach: new Reach(2));
        await Assert.That(partial).IsEqualTo("RES 9 3 0 0 0 1.0 2.0 - - 3 P2");
        await Assert.That(RunResult.Parse(partial)!.Value.Reach).IsEqualTo(new Reach(2));

        // Reached: nothing is written.
        await Assert.That(WorkerProtocol.FormatRes(9, 3, 0, cancelled: false, runMs: 1, testMs: 2, passedTests: 3,
            reach: Reach.Ran)).IsEqualTo("RES 9 3 0 0 0 1.0 2.0 - - 3");
        await Assert.That(RunResult.Parse("RES 9 3 0 0 0 1.0 2.0 - - 3")!.Value.Reach).IsEqualTo(Reach.Ran);
        await Assert.That(RunResult.Parse("RES 9 3 0 0 0 1.0 2.0 - - 3 P0")!.Value.Reach).IsEqualTo(Reach.Ran);
        await Assert.That(RunResult.Parse("RES 9 3 0 0 0 1.0 2.0 - - 3 Px")!.Value.Reach).IsEqualTo(Reach.Ran);
    }

    /// <summary>How a worker reads its run's reach. A split where no passed test is in the set reads as reached
    /// (the host names tests differently in the two places), unless the hit cap bound: then the set is only what the
    /// first hits ran in, and hits outside any test can fill it, so the passed tests outside it may not have run the
    /// point. Revert check: without the cap term, the capped zero-match case reads Ran.</summary>
    [Test]
    public async Task Reach_of_a_capped_run_is_a_lower_bound()
    {
        await Assert.That(Reach.Of(reached: false, (0, 3), capped: false)).IsEqualTo(Reach.Never);
        await Assert.That(Reach.Of(reached: true, null, capped: false)).IsEqualTo(Reach.Ran);
        await Assert.That(Reach.Of(reached: true, (3, 0), capped: false)).IsEqualTo(Reach.Ran);
        await Assert.That(Reach.Of(reached: true, (3, 0), capped: true)).IsEqualTo(Reach.Ran);
        await Assert.That(Reach.Of(reached: true, (1, 2), capped: false)).IsEqualTo(new Reach(2));
        await Assert.That(Reach.Of(reached: true, (0, 3), capped: false)).IsEqualTo(Reach.Ran);
        await Assert.That(Reach.Of(reached: true, (0, 3), capped: true)).IsEqualTo(new Reach(3));
    }

    [Test]
    public async Task Covered_and_rechecked_round_trip_and_stay_distinct()
    {
        var covered = CoverageResult.Parse(WorkerProtocol.FormatCovered(120, 400, 2));
        await Assert.That(covered).IsEqualTo(new CoverageResult(120, 400, 2));

        var rechecked = RecheckResult.Parse(WorkerProtocol.FormatRechecked(110, 400, 0));
        await Assert.That(rechecked).IsEqualTo(new RecheckResult(110, 400, 0));

        // After RECHECKPART: what its tests passed in the coverage pass, which is all it is held to.
        var part = RecheckResult.Parse(WorkerProtocol.FormatRechecked(3, 12, 0, expected: 12));
        await Assert.That(part).IsEqualTo(new RecheckResult(3, 12, 0, 12));
        await Assert.That(part!.Value.Reproduced(400)).IsTrue();
        await Assert.That(new RecheckResult(3, 11, 0, 12).Reproduced(400)).IsFalse();
        await Assert.That(new RecheckResult(3, 12, 1, 12).Reproduced(400)).IsFalse();
        await Assert.That(new RecheckResult(110, 399, 0).Reproduced(400)).IsFalse();

        // A COVERED line must never parse as RECHECKED (and vice versa) — the authoritative
        // pass and the throwaway comparison pass are deliberately unconfusable.
        await Assert.That(RecheckResult.Parse(WorkerProtocol.FormatCovered(1, 2, 3))).IsNull();
        await Assert.That(CoverageResult.Parse(WorkerProtocol.FormatRechecked(1, 2, 3))).IsNull();
    }

    [Test]
    public async Task Rechecked_minus_one_means_unsupported()
    {
        var r = RecheckResult.Parse(WorkerProtocol.FormatRechecked(-1, 0, 0));
        await Assert.That(r!.Value.Unsupported).IsTrue();
    }

    [Test]
    public async Task Ready_line_carries_the_case_count_and_prg_capability()
    {
        await Assert.That(WorkerProtocol.FormatReady(42)).IsEqualTo("READY 42 PRG");
    }

    [Test]
    public async Task Ready_says_which_host_the_worker_built_and_why()
    {
        await Assert.That(ReadyLine.Parse("READY 42 PRG")).IsEqualTo(new ReadyLine(42, true, null, null));
        await Assert.That(ReadyLine.Parse(WorkerProtocol.FormatReady(0, "mtp", "uses\tthe\nengine")))
            .IsEqualTo(new ReadyLine(0, true, "mtp", "uses the engine"));
        await Assert.That(ReadyLine.Parse("READY 3")).IsEqualTo(new ReadyLine(3, false, null, null));
    }

    [Test]
    public async Task Res_timing_rides_after_the_counts_and_is_optional()
    {
        var line = WorkerProtocol.FormatRes(9, 3, 1, cancelled: false, "T x", "boom", 0, 12.34, 5.5, "abc");
        await Assert.That(line).StartsWith("RES 9 3 1 0 0 12.3 5.5 abc\t");
        var r = RunResult.Parse(line)!.Value;
        await Assert.That(r.RunMs).IsEqualTo(12.3);
        await Assert.That(r.TestMs).IsEqualTo(5.5);
        await Assert.That(r.MessageHash).IsEqualTo("abc");
        await Assert.That(r.KilledBy).IsEqualTo("T x");

        await Assert.That(RunResult.Parse("RES 9 3 1 0 0")!.Value.RunMs).IsNull();
        await Assert.That(RunResult.Parse("RES 9 3 1 0 0 1.0 2.0")!.Value.MessageHash).IsNull();
    }

    [Test]
    public async Task Run_command_and_res_round_trip_inline_clean_replay()
    {
        var line = RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100) }, cleanReplay: true);
        await Assert.That(line).IsEqualTo($"RUN 3 30000 500 0 r\tA{Us}100");
        var cmd = RunCommand.Parse(line)!;
        await Assert.That(cmd.CleanReplay).IsTrue();
        await Assert.That(cmd.Tests).IsEquivalentTo(new[] { ("A", 100) });
        await Assert.That(RunCommand.Parse($"RUN 3 30000 500 0\tA{Us}100")!.CleanReplay).IsFalse();

        var passed = WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, "A", "boom", runMs: 12.3, testMs: 5.5,
            messageHash: "abc", cleanReplay: new CleanReplayOutcome(Passed: true, Ms: 1.4));
        await Assert.That(passed).StartsWith("RES 9 0 1 0 0 12.3 5.5 abc - - - P1.4\t");
        var parsedPassed = RunResult.Parse(passed)!.Value;
        await Assert.That(parsedPassed.CleanReplay).IsEqualTo(new CleanReplayOutcome(Passed: true, Ms: 1.4));
        await Assert.That(parsedPassed.KilledBy).IsEqualTo("A");

        var failed = WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, "A", "boom", runMs: 12.3, testMs: 5.5,
            cleanReplay: new CleanReplayOutcome(Passed: false, Ms: 0.7));
        await Assert.That(RunResult.Parse(failed)!.Value.CleanReplay)
            .IsEqualTo(new CleanReplayOutcome(Passed: false, Ms: 0.7));

        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc")!.Value.CleanReplay).IsNull();
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - -")!.Value.CleanReplay).IsNull();
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - X1.0")!.Value.CleanReplay).IsNull();
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - P0.0")!.Value.CleanReplay)
            .IsEqualTo(new CleanReplayOutcome(Passed: true, Ms: 0.0));
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - P1e9999")!.Value.CleanReplay).IsNull();
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - PInfinity")!.Value.CleanReplay).IsNull();
        await Assert.That(RunResult.Parse("RES 9 0 1 0 0 12.3 5.5 abc - - - PNaN")!.Value.CleanReplay).IsNull();
    }

    [Test]
    public async Task Res_round_trips_worker_exiting_marker_and_omits_it_when_false()
    {
        var normal = WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, "A", "boom", runMs: 12.3, testMs: 5.5,
            messageHash: "abc");
        await Assert.That(normal).StartsWith("RES 9 0 1 0 0 12.3 5.5 abc\t");
        await Assert.That(RunResult.Parse(normal)!.Value.WorkerExiting).IsFalse();

        var exiting = WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, "A", "boom", runMs: 12.3, testMs: 5.5,
            messageHash: "abc", workerExiting: true);
        await Assert.That(exiting).StartsWith("RES 9 0 1 0 0 12.3 5.5 abc - - - - X\t");
        var parsed = RunResult.Parse(exiting)!.Value;
        await Assert.That(parsed.WorkerExiting).IsTrue();
        await Assert.That(parsed.CleanReplay).IsNull();
        await Assert.That(parsed.KilledBy).IsEqualTo("A");
        await Assert.That(parsed.Detail).IsEqualTo("boom");

        var exitingWithReplay = WorkerProtocol.FormatRes(9, 0, 1, cancelled: false, "A", "boom", runMs: 12.3,
            testMs: 5.5, cleanReplay: new CleanReplayOutcome(Passed: false, Ms: 1.5), workerExiting: true);
        var parsedReplay = RunResult.Parse(exitingWithReplay)!.Value;
        await Assert.That(parsedReplay.WorkerExiting).IsTrue();
        await Assert.That(parsedReplay.CleanReplay).IsEqualTo(new CleanReplayOutcome(Passed: false, Ms: 1.5));
    }
}
