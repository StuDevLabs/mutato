using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;
using Mutato.HostContract;

namespace Agent.Tests;

/// <summary>
/// The warm protocol loop driven against a fake ITestHost — the first in-process coverage
/// this family has ever had. Pins the loop's own responsibilities: READY, budget/uid
/// decoding, first-failure bail semantics, the MTP-style dropped-failure re-run, the
/// per-test overstay watchdog's cooperative cancel, RECHECK-unsupported, and teardown
/// (deadline/envelope reset). NotInParallel: the loop drives the real MutantContext
/// process-global state cells.
/// </summary>
[NotInParallel]
public class WarmHostLoopTests
{
    private sealed class FakeHost : ITestHost
    {
        public int ActiveIdWhenPrepared = -1;
        public int ActiveIdWhenRun = -1;
        public readonly List<int> PreparedActiveIds = new();
        public int ThreadResets;
        public bool SupportsThreadReset;

        public void PrepareRun()
        {
            ActiveIdWhenPrepared = MutantContext.ActiveId;
            PreparedActiveIds.Add(MutantContext.ActiveId);
        }

        public bool ResetExecutionThread()
        {
            if (!SupportsThreadReset)
            {
                return false;
            }

            ThreadResets++;
            return true;
        }

        public int TestCount
        {
            get; init;
        }
        public bool CanRecheck
        {
            get; init;
        } = true;
        public bool FailFastMayDropFailure
        {
            get; init;
        }
        public Func<RunSink, CancellationToken, Task>? OnRunAll;
        public Func<IReadOnlyList<string>, int, bool, RunSink, CancellationToken, Task<HostRunOutcome>>? OnRunTests;
        public readonly List<(string[] Uids, int TimeoutMs, bool FailFast)> Calls = new();

        /// <summary>Fixture scope id -> the tests sharing that fixture.</summary>
        public readonly Dictionary<string, string[]> Fixtures = new();

        public IReadOnlyList<string>? TestsSharingFixture(string scope) => Fixtures.GetValueOrDefault(scope);

        public Task RunAllAsync(RunSink sink, CancellationToken ct) =>
            OnRunAll?.Invoke(sink, ct) ?? Task.CompletedTask;

        public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
            RunSink sink, CancellationToken ct)
        {
            Calls.Add((uids.ToArray(), timeoutMs, failFast));
            ActiveIdWhenRun = MutantContext.ActiveId;
            return OnRunTests?.Invoke(uids, timeoutMs, failFast, sink, ct) ?? Task.FromResult(default(HostRunOutcome));
        }
    }

    /// <summary>Serves on a fake clock that nothing advances: no budget, watchdog or heartbeat interval runs out
    /// unless a test moves it.</summary>
    private static Task<string[]> Serve(FakeHost host, params string[] commands) =>
        Serve(host, new FakeTimeProvider(), commands);

    private static async Task<string[]> Serve(FakeHost host, TimeProvider time, StringWriter output,
        Action<int>? exit, params string[] commands)
    {
        var input = new StringReader(string.Join(Environment.NewLine, commands));
        await WarmHostLoop.ServeAsync(host, input, TextWriter.Synchronized(output), time, exit: exit);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private static Task<string[]> Serve(FakeHost host, TimeProvider time, Action<int>? exit,
        params string[] commands) =>
        Serve(host, time, new StringWriter(), exit, commands);

    private static Task<string[]> Serve(FakeHost host, TimeProvider time, params string[] commands) =>
        Serve(host, time, exit: null, commands);

    /// <summary>A fake clock moved one watchdog beat at a time, each once the loop's watchdog waits on it, so a
    /// test's budget runs out on the loop's own clock after a known number of beats.</summary>
    private sealed class WatchdogClock(bool advanceGrace = false, Task? beforeGrace = null) : FakeTimeProvider
    {
        private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(WarmHostLoop.OverstayGraceMs);
        private readonly SemaphoreSlim waiting = new(0);
        private TimeSpan nextStep = Beat;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == Beat || (advanceGrace && dueTime == Grace))
            {
                nextStep = dueTime;
                waiting.Release();
            }

            return timer;
        }

        public async Task<T> Drive<T>(Task<T> work)
        {
            while (true)
            {
                var beat = waiting.WaitAsync();
                if (await Task.WhenAny(beat, work) == work)
                {
                    return await work;
                }

                if (nextStep == Grace && beforeGrace is not null)
                {
                    await beforeGrace;
                }

                Advance(nextStep);
            }
        }
    }

    /// <summary>RES lines with the worker's own timing taken out, which differs from run to run.</summary>
    private static string[] WithoutTiming(string[] lines) => lines.Select(l =>
    {
        if (!l.StartsWith("RES ", StringComparison.Ordinal))
        {
            return l;
        }

        var parts = l.Split('\t', 2);
        return string.Join(' ', parts[0].Split(' ').Take(6)) + (parts.Length > 1 ? "\t" + parts[1] : "");
    }).ToArray();

    [Test]
    public async Task Ready_line_reports_the_host_case_count()
    {
        var lines = await Serve(new FakeHost { TestCount = 42 }, "BYE");
        await Assert.That(lines[0]).IsEqualTo("READY 42 PRG");
    }

    [Test]
    public async Task A_run_reports_its_time_and_a_hash_of_the_full_message()
    {
        var message = new string('m', WorkerProtocol.MaxDetailChars + 50);
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: false, 7.5, message);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host, RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        var r = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(r.RunMs!.Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(r.TestMs).IsEqualTo(7.5);
        await Assert.That(r.MessageHash).IsEqualTo(WorkerProtocol.MessageHash(message));
    }

    [Test]
    public async Task Run_decodes_budgets_and_uids_and_emits_the_sink_verdict()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: true, 1.0, null);
                sink.Result(uids[1], passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(7, 45_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That(host.Calls[0].Uids).IsEquivalentTo(new[] { "A", "B" });
        await Assert.That(host.Calls[0].TimeoutMs).IsEqualTo(45_000);
        await Assert.That(host.Calls[0].FailFast).IsTrue();
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(7, 2, 0, cancelled: false));
    }

    [Test]
    public async Task A_host_prepares_before_the_mutant_is_armed()
    {
        // A finalizer the direct host's collection runs must not execute the next mutant's code.
        var host = new FakeHost();
        await Serve(host, RunCommand.Format(7, 45_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(host.ActiveIdWhenPrepared).IsEqualTo(0);
        await Assert.That(host.ActiveIdWhenRun).IsEqualTo(7);
    }

    private const string PortTaken = "SocketException: Address already in use";

    // Port-collision runs wait between tries, so they go by the real clock.
    private static Task<string[]> ServeRetrying(FakeHost host, params string[] tests) =>
        Serve(host, TimeProvider.System,
            RunCommand.Format(3, 30_000, 5_000, 0, tests.Select(t => (t, 5_000)).ToArray()), "BYE");

    private static RunResult ResultIn(string[] lines) =>
        RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;

    [Test]
    public async Task A_test_that_found_its_port_taken_is_run_again_and_its_pass_counts()
    {
        var run = 0;
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, ct) =>
            {
                run++;
                foreach (var uid in uids)
                {
                    sink.Result(uid, passed: run > 1 || uid != "A", 1.0, run == 1 && uid == "A" ? PortTaken : null);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var r = ResultIn(await ServeRetrying(host, "A", "B"));

        await Assert.That(host.Calls[1].Uids).IsEquivalentTo(["A"]);
        await Assert.That(host.Calls.Count).IsEqualTo(2);
        await Assert.That(host.ActiveIdWhenRun).IsEqualTo(3).Because("the mutant is still what is being tested");
        await Assert.That((r.Failed, r.Cancelled, r.PassedTests)).IsEqualTo((0, false, 2));
        await Assert.That(r.UnderRan(2)).IsFalse();
    }

    // A framework that stops at a failure by itself (MTP's exit code says it saw one) leaves the rest unrun.
    [Test]
    public async Task A_collision_that_stopped_the_framework_runs_the_tests_it_left_out()
    {
        var run = 0;
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, ct) =>
            {
                if (++run == 1)
                {
                    sink.Result(uids[0], passed: false, 1.0, PortTaken);
                    return Task.FromResult(new HostRunOutcome(FrameworkSawFailure: true));
                }
                foreach (var uid in uids)
                {
                    sink.Result(uid, passed: true, 1.0, null);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var r = ResultIn(await ServeRetrying(host, "A", "B"));

        await Assert.That(host.Calls[1].Uids).IsEquivalentTo(["A", "B"]);
        await Assert.That((r.Failed, r.PassedTests)).IsEqualTo((0, 2));
    }

    [Test]
    public async Task A_port_still_taken_after_every_try_is_a_kill_that_says_so()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: false, 1.0, PortTaken);
                return Task.FromResult(new HostRunOutcome(FrameworkSawFailure: true));
            },
        };
        var r = ResultIn(await ServeRetrying(host, "A"));

        await Assert.That(host.Calls.Count).IsEqualTo(1 + WarmHostLoop.CollisionRetries);
        await Assert.That((r.Failed, r.Cancelled, r.KilledBy, r.Collision)).IsEqualTo((1, false, "A", Collisions.Port));
    }

    [Test]
    public async Task A_real_failure_beside_a_collision_is_the_kill()
    {
        var host = new FakeHost
        {
            OnRunTests = (_, _, _, sink, ct) =>
            {
                sink.Result("A", passed: false, 1.0, PortTaken);
                var goesOn = !ct.IsCancellationRequested;
                sink.Result("B", passed: false, 1.0, goesOn ? "Expected 1 but was 2" : "cancelled");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var r = ResultIn(await ServeRetrying(host, "A", "B"));

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That((r.Failed, r.KilledBy, r.Detail, r.Collision))
            .IsEqualTo((1, "B", "Expected 1 but was 2", null));
    }

    // Such a host may have dropped another failure on the way, so its first one always ends the run.
    [Test]
    public async Task A_host_that_can_drop_a_failure_does_not_retry_a_collision()
    {
        var host = new FakeHost
        {
            FailFastMayDropFailure = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: false, 1.0, PortTaken);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var r = ResultIn(await ServeRetrying(host, "A", "B"));

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That((r.Failed, r.Collision)).IsEqualTo((1, Collisions.Port));
    }

    [Test]
    public async Task First_failure_bails_by_cancelling_the_token_and_scores_a_normal_kill()
    {
        bool tokenCancelledAfterFailure = false;
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, ct) =>
            {
                sink.Result(uids[0], passed: false, 1.0, "boom");
                tokenCancelledAfterFailure = ct.IsCancellationRequested;
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        // The bail cancels the run — but a bail is a normal kill, not a coop-timeout, so the
        // RES cancelled flag stays 0.
        await Assert.That(tokenCancelledAfterFailure).IsTrue();
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(3, 0, 1, cancelled: false, "A", "boom"));
    }

    // A guard that threw before the first failure means the deadline ended the run, whatever the host's
    // failure text says (the TUnit direct host and VSTest give only the exception's message). The worker marks
    // that kill; an assertion failure (above) stays unmarked.
    [Test]
    public async Task A_failure_after_a_guard_threw_is_marked_a_guard_kill()
    {
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, _) =>
            {
                Mutato.MutantContext.ArmDeadline(1);
                await Task.Delay(20);
                try
                {
                    Mutato.MutantContext.Checkpoint();
                }
                catch (Exception e) when (e.GetType().Name == "MutationTimeoutException") { }

                sink.Result(uids[0], passed: false, 1.0, "Mutation exceeded the cooperative time budget.");
                return default;
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(4, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(WithoutTiming(lines)).Contains(WorkerProtocol.FormatRes(4, 0, 1, cancelled: false, "A",
            "Mutation exceeded the cooperative time budget.", guardKill: true));
    }

    // MTP can report a failure by exit code alone, with the message dropped: no result reaches the sink and
    // nothing bails. A guard that fired in that run is still the deadline's, so the kill is still marked.
    [Test]
    public async Task A_framework_only_failure_after_a_guard_threw_is_marked_a_guard_kill()
    {
        var host = new FakeHost
        {
            OnRunTests = async (_, _, _, _, _) =>
            {
                Mutato.MutantContext.ArmDeadline(1);
                await Task.Delay(20);
                try
                {
                    Mutato.MutantContext.Checkpoint();
                }
                catch (Exception e) when (e.GetType().Name == "MutationTimeoutException") { }

                return new HostRunOutcome(FrameworkSawFailure: true);
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(12, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(WithoutTiming(lines))
            .Contains(WorkerProtocol.FormatRes(12, 0, 1, cancelled: false, guardKill: true));
    }

    [Test]
    public async Task Res_names_the_first_failing_test_not_a_later_one()
    {
        // Two failures land before the bail takes effect: the kill belongs to the first.
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: true, 1.0, null);
                sink.Result(uids[1], passed: false, 1.0, "B — Too many concurrent Worlds");
                sink.Result(uids[2], passed: false, 1.0, "C — later");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(4, 30_000, 500, 0, new[] { ("A", 100), ("B", 100), ("C", 100) }), "BYE");

        var res = lines.Select(RunResult.Parse).Single(r => r is not null)!.Value;
        await Assert.That(res.KilledBy).IsEqualTo("B");
        await Assert.That(res.Detail).IsEqualTo("B — Too many concurrent Worlds");
    }

    [Test]
    public async Task A_zero_failure_early_end_is_rerun_plain_when_the_host_may_drop_failures()
    {
        // The TUnit --fail-fast race: session torn down before the failing result reaches the
        // sink. First (fail-fast) call reports 1 of 2 requested passes and no failure — the
        // loop must re-run once WITHOUT fail-fast for the definitive verdict.
        var host = new FakeHost
        {
            FailFastMayDropFailure = true,
            OnRunTests = (uids, _, failFast, sink, _) =>
            {
                if (failFast)
                {
                    sink.Result(uids[0], passed: true, 1.0, null);
                }
                else
                {
                    sink.Result(uids[0], passed: true, 1.0, null);
                    sink.Result(uids[1], passed: true, 1.0, null);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(5, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(2);
        await Assert.That(host.Calls[0].FailFast).IsTrue();
        await Assert.That(host.Calls[1].FailFast).IsFalse();
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(5, 2, 0, cancelled: false));
    }

    [Test]
    public async Task A_run_reports_its_skips_and_a_skip_is_not_a_dropped_failure()
    {
        // A covering test that skips itself reports a result, so it's no sign that fail-fast dropped one.
        // B skipped in the baseline too, so its skip counts, once however many rows it skips.
        var host = new FakeHost
        {
            FailFastMayDropFailure = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: true, 1.0, null);
                sink.NonVerdict(uids[1], 1.0);
                sink.NonVerdict(uids[1], 1.0);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(5, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }, new HashSet<string> { "B" }),
            "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        var r = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((r.Passed, r.Failed, r.Skipped)).IsEqualTo((1, 0, 1));
        await Assert.That(r.UnderRan(2)).IsFalse();
    }

    /// <summary>Runs A and B (B skipped in the baseline) with the given results, and returns the RES.</summary>
    private static async Task<RunResult> RunAB(Action<RunSink> results, bool mayDropFailure = false,
        List<bool>? failFastCalls = null)
    {
        var host = new FakeHost
        {
            FailFastMayDropFailure = mayDropFailure,
            OnRunTests = (_, _, failFast, sink, _) =>
            {
                failFastCalls?.Add(failFast);
                results(sink);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(5, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }, new HashSet<string> { "B" }),
            "BYE");
        return RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
    }

    [Test]
    public async Task Each_covering_test_counts_once_across_its_passes_and_skips()
    {
        // A skips (no credit: it passed in the baseline). B, a theory the baseline skipped, reports a
        // passing row and a skipped row, in either order: it is one test, and A still didn't run.
        var passThenSkip = await RunAB(s =>
        {
            s.NonVerdict("A", 1);
            s.Result("B", passed: true, 1, null);
            s.NonVerdict("B", 1);
        });
        var skipThenPass = await RunAB(s =>
        {
            s.NonVerdict("A", 1);
            s.NonVerdict("B", 1);
            s.Result("B", passed: true, 1, null);
        });
        foreach (var r in new[] { passThenSkip, skipThenPass })
        {
            await Assert.That((r.PassedTests, r.Skipped, r.Ran)).IsEqualTo((1, 0, 1));
            await Assert.That(r.UnderRan(2)).IsTrue();
        }

        // Repeated passes: three passing rows of A don't stand in for B, which reported nothing.
        var rows = await RunAB(s =>
        {
            s.Result("A", passed: true, 1, null);
            s.Result("A", passed: true, 1, null);
            s.Result("A", passed: true, 1, null);
        });
        await Assert.That((rows.Passed, rows.PassedTests, rows.Ran)).IsEqualTo((3, 1, 1));
        await Assert.That(rows.UnderRan(2)).IsTrue();

        // A passes and B skips: both accounted for.
        var complete = await RunAB(s =>
        {
            s.Result("A", passed: true, 1, null);
            s.NonVerdict("B", 1);
        });
        await Assert.That(complete.UnderRan(2)).IsFalse();
    }

    [Test]
    public async Task Fail_fast_reruns_when_a_test_is_unaccounted_for_however_many_rows_skipped()
    {
        // B's two skipped rows are one test; A reported nothing, which may be a failure fail-fast
        // dropped, so the run is repeated without it.
        var calls = new List<bool>();
        await RunAB(s =>
        {
            s.NonVerdict("B", 1);
            s.NonVerdict("B", 1);
        }, mayDropFailure: true, failFastCalls: calls);
        await Assert.That(calls).IsEquivalentTo(new[] { true, false });
    }

    [Test]
    public async Task A_skip_counts_only_for_the_test_the_baseline_skipped()
    {
        // A passed in the baseline and B skipped. Under the mutant A skips and B passes: one pass and
        // one skip, the same counts as a valid run, but A's skip is no proof that A ran, and B's pass doesn't stand
        // in for it. The skip is credited per test, so the run is short.
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.NonVerdict(uids[0], 1.0);
                sink.Result(uids[1], passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(5, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }, new HashSet<string> { "B" }),
            "BYE");

        var r = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((r.Passed, r.Skipped)).IsEqualTo((1, 0));
        await Assert.That(r.UnderRan(2)).IsTrue();
    }

    [Test]
    public async Task No_rerun_when_the_framework_already_saw_the_failure()
    {
        // rc==2 with the failing message dropped: trust the framework — score a kill, no rerun.
        var host = new FakeHost
        {
            FailFastMayDropFailure = true,
            OnRunTests = (_, _, _, _, _) => Task.FromResult(new HostRunOutcome(FrameworkSawFailure: true)),
        };
        var lines = await Serve(host,
            RunCommand.Format(6, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(6, 0, 1, cancelled: false));
    }

    [Test]
    public async Task The_hosts_cancelled_override_outranks_the_loops_token()
    {
        // MTP's exit code 3 (its own --timeout fired) must read as a coop-timeout even though
        // the loop's token never tripped.
        var host = new FakeHost
        {
            OnRunTests = (_, _, _, _, _) => Task.FromResult(new HostRunOutcome(CancelledOverride: true)),
        };
        var lines = await Serve(host,
            RunCommand.Format(8, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(8, 0, 0, cancelled: true));
    }

    // A host that links its own token to the loop's can end the run before the cancel gets that far.
    [Test]
    public async Task An_overstaying_case_is_cancelled_whatever_its_host_says()
    {
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, ct) =>
            {
                sink.CaseStarting(uids[0], uids[0]);
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1, CancellationToken.None);
                }

                sink.Result(uids[0], passed: true, 1.0, null);
                sink.CaseFinished(uids[0]);
                return new HostRunOutcome(CancelledOverride: false);
            },
        };
        var clock = new WatchdogClock();
        var lines = await clock.Drive(Serve(host, clock,
                RunCommand.Format(10, 30_000, 500, 0, new[] { ("Hang", 150) }), "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((res.MutantId, res.Failed, res.Cancelled)).IsEqualTo((10, 0, true));
    }

    [Test]
    public async Task An_overstaying_case_gets_the_watchdogs_cooperative_cancel()
    {
        // The case declares a 150 ms budget and hangs: the watchdog must cancel the loop's
        // token (the cooperative kill). The host returns promptly on cancellation, so the
        // post-grace hard exit never fires and the verdict is a cancelled (coop-timeout) kill.
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, ct) =>
            {
                sink.CaseStarting(uids[0], uids[0]);
                // Released off the watchdog's thread: run inline from the cancel, the rest of this run (and this test)
                // finishes inside Poison, before its ArmDeadline(1), which then lands on the next test's deadline.
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => released.TrySetResult());
                await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
                sink.CaseFinished(uids[0]);
                return default;
            },
        };
        var clock = new WatchdogClock();
        var lines = await clock.Drive(Serve(host, clock,
                RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(9, 0, 0, cancelled: true));
    }

    [Test]
    public async Task A_poisoned_run_leaves_no_deadline_armed_after_it()
    {
        // The poison cancels the loop's token, and a host's callback on it can finish the whole run inline: release the
        // test, return, disarm. Its woven deadline is fired first, so nothing re-arms after the run is over, when the
        // next run's deadline may be the armed one (in this suite, the next test's: it fired at once).
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, ct) =>
            {
                sink.CaseStarting(uids[0], uids[0]);
                var released = new TaskCompletionSource();
                using var reg = ct.Register(() => released.TrySetResult());
                await released.Task;
                sink.CaseFinished(uids[0]);
                return default;
            },
        };
        var clock = new WatchdogClock();
        await clock.Drive(Serve(host, clock, RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));
        // Let the watchdog's poison return from the cancel it ran the run's end inside.
        await Task.Delay(100);

        await Assert.That(MutantContext.DeadlineToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task A_wait_entered_before_the_host_reports_its_first_case_is_still_guarded()
    {
        // xUnit reports a case starting from its own message thread, so a test can be in its body, and in a guarded wait,
        // before the loop hears of it (a TimeoutAfter-style wait). The budget counts only test time and starts at
        // that report, but the deadline token a wait captures must already be the run's, or no budget, overstay or bail
        // ever unwinds it and the worker is hard-killed.
        var captured = default(CancellationToken);
        var fired = false;
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, ct) =>
            {
                captured = MutantContext.DeadlineToken;
                sink.CaseStarting(uids[0], uids[0]);
                var released = new TaskCompletionSource();
                using var reg = captured.Register(() => released.TrySetResult());
                fired = await Task.WhenAny(released.Task, Task.Delay(10_000)) == released.Task;
                sink.CaseFinished(uids[0]);
                return default;
            },
        };
        var clock = new WatchdogClock();
        var lines = await clock.Drive(Serve(host, clock,
                RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(captured.CanBeCanceled).IsTrue();
        await Assert.That(fired).IsTrue();
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(9, 0, 0, cancelled: true));
    }

    [Test]
    public async Task Run_arms_the_envelope_for_the_duration_and_resets_it_after()
    {
        double duringRun = -1;
        var host = new FakeHost
        {
            OnRunTests = (_, _, _, _, _) =>
            {
                duringRun = MutantContext.EnvelopeCeiling;
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        await Serve(host,
            RunCommand.Format(4, 30_000, 500, 123.5, new[] { ("A", 100) }), "BYE");

        await Assert.That(duringRun).IsEqualTo(123.5);
        await Assert.That(MutantContext.EnvelopeCeiling).IsEqualTo(0); // teardown, even mid-protocol
    }

    [Test]
    public async Task Recheck_records_which_mutants_ran_without_asking_which_test_ran_them()
    {
        var covFile = Path.GetTempFileName();
        var original = MutantContext.CurrentTestResolver;
        var resolved = 0;
        Func<string?> resolver = () =>
        {
            resolved++;
            return "some-test";
        };
        try
        {
            MutantContext.CurrentTestResolver = resolver;
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    MutantContext.Hit(7);
                    MutantContext.Hit(7);
                    MutantContext.Hit(5000);
                    sink.Result("some-test", true, 1, null);
                    return Task.CompletedTask;
                }
            };

            var lines = await Serve(host, "RECHECK " + covFile, "BYE");

            await Assert.That(lines).Contains(WorkerProtocol.FormatRechecked(2, 1, 0));
            await Assert.That(resolved).IsEqualTo(0);
            await Assert.That(File.ReadAllLines(covFile).Select(l => l.Split('\t')[0]).Order().ToArray())
                .IsEquivalentTo(new[] { "5000", "7" });
            await Assert.That(MutantContext.SeenOnly).IsFalse();
        }
        finally
        {
            MutantContext.CurrentTestResolver = original;
            MutantContext.ClearCoverage();
            File.Delete(covFile);
        }
    }

    [Test]
    public async Task Recheck_on_a_host_without_one_answers_unsupported_not_silence()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost { CanRecheck = false };
            var lines = await Serve(host, "RECHECK " + covFile, "BYE");
            await Assert.That(lines).Contains(WorkerProtocol.FormatRechecked(-1, 0, 0));
        }
        finally
        {
            File.Delete(covFile);
        }
    }

    /// <summary>RECHECKPART runs the listed tests and no others, and says how many results those passed in the coverage
    /// pass, so a suite's other tests can't make the pass look short.</summary>
    [Test]
    public async Task A_partial_recheck_runs_only_the_listed_tests_and_answers_what_they_should_have_passed()
    {
        var covFile = Path.GetTempFileName();
        var recheckFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    sink.Result("A", true, 1, null);
                    sink.Result("A", true, 1, null); // a second row
                    sink.Result("B", true, 1, null);
                    sink.Result("C", true, 1, null);
                    return Task.CompletedTask;
                },
                OnRunTests = (uids, _, _, sink, _) =>
                {
                    MutantContext.Hit(7);
                    foreach (var uid in uids)
                    {
                        sink.Result(uid, true, 1, null);
                    }
                    return Task.FromResult(default(HostRunOutcome));
                },
            };
            WorkerProtocol.WritePart(recheckFile, ["A", "B"]);

            var lines = await Serve(host, "COVER " + covFile, "RECHECKPART " + recheckFile, "BYE");

            await Assert.That(host.Calls.Single().Uids).IsEquivalentTo(new[] { "A", "B" });
            await Assert.That(host.Calls.Single().FailFast).IsFalse();
            await Assert.That(host.ActiveIdWhenRun).IsEqualTo(0);
            // A passed one of its two rows this time: 2 of the 3 results A and B passed first.
            var reply = lines.Select(RecheckResult.Parse).Single(r => r is not null)!.Value;
            await Assert.That(reply).IsEqualTo(new RecheckResult(1, Passed: 2, Failed: 0, Expected: 3));
            await Assert.That(File.ReadAllLines(recheckFile).Select(l => l.Split('\t')[0]).ToArray())
                .IsEquivalentTo(new[] { "7" });
        }
        finally
        {
            MutantContext.ClearCoverage();
            foreach (var f in new[] { "", ".time", ".names", ".classes", ".skip", ".part" })
            {
                File.Delete(covFile + f);
                File.Delete(recheckFile + f);
            }
        }
    }

    [Test]
    public async Task Cover_writes_the_coverage_file_and_timing_sidecar()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    sink.CaseStarting("A", "A");
                    sink.Result("A", passed: true, 12.0, null);
                    sink.CaseFinished("A");
                    return Task.CompletedTask;
                },
            };
            var lines = await Serve(host, "COVER " + covFile, "BYE");

            await Assert.That(lines).Contains(WorkerProtocol.FormatCovered(0, 1, 0));
            await Assert.That(File.Exists(covFile)).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(covFile + ".time")).Contains("A");
        }
        finally
        {
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>A test's arguments, and so its name and its failure's message, can hold a lone surrogate, which the
    /// default UTF-8 throws on: the coverage pass would die writing them out. Names and messages go on escaped; what
    /// reaches a writer unescaped (here a class name) is written with a replacement character.</summary>
    [Test]
    public async Task Cover_writes_out_a_lone_surrogate_in_a_name_a_message_and_a_class()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    sink.CaseStarting("A", "Length(\uD800)", "T.Odd\uDC00");
                    sink.Result("A", passed: false, 1.0, "Expected \uD800");
                    sink.CaseFinished("A");
                    return Task.CompletedTask;
                },
            };
            var lines = await Serve(host, "COVER " + covFile, "BYE");

            await Assert.That(lines).Contains(WorkerProtocol.FormatCovered(0, 0, 1));
            await Assert.That(await File.ReadAllLinesAsync(covFile + ".names")).IsEquivalentTo(new[]
            {
                "A\t" + @"Length(\\uD800)"
            });
            await Assert.That(await File.ReadAllLinesAsync(covFile + ".fail")).IsEquivalentTo(new[]
            {
                @"Expected \uD800"
            });
            await Assert.That(await File.ReadAllLinesAsync(covFile + ".classes")).IsEquivalentTo(new[]
            {
                $"A\tT.Odd{(char)0xFFFD}"
            });
        }
        finally
        {
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".names",
                covFile + ".classes",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail",
                covFile + ".failed"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>The tests that ran in the coverage pass but never passed or failed: a mutant run's skips
    /// count as having run for these alone. A theory with one row passed and one skipped passed.</summary>
    [Test]
    public async Task Cover_lists_the_tests_that_only_skipped()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    sink.Result("A", passed: true, 1.0, null);
                    sink.NonVerdict("B", 1.0);
                    sink.Result("C", passed: true, 1.0, null);
                    sink.NonVerdict("C", 1.0);
                    sink.NonVerdict("D", 1.0);
                    sink.Result("D", passed: true, 1.0, null);
                    return Task.CompletedTask;
                },
            };
            await Serve(host, "COVER " + covFile, "BYE");

            await Assert.That(await File.ReadAllLinesAsync(covFile + ".skip")).IsEquivalentTo(new[] { "B" });
        }
        finally
        {
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".names",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>The class of each case whose host could say it, for the run to suggest an
    /// <c>--exclude-test-class</c> for the tests that dominate warm time. A case whose host didn't is left out.
    /// </summary>
    [Test]
    public async Task Cover_writes_the_class_of_each_case_its_host_named()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost
            {
                OnRunAll = (sink, _) =>
                {
                    sink.CaseStarting("A", "Stress", "Markdig.Tests.TestStress");
                    sink.Result("A", passed: true, 12.0, null);
                    sink.CaseFinished("A");
                    sink.CaseStarting("B", "B");
                    sink.Result("B", passed: true, 1.0, null);
                    sink.CaseFinished("B");
                    return Task.CompletedTask;
                },
            };
            await Serve(host, "COVER " + covFile, "BYE");

            await Assert.That(await File.ReadAllLinesAsync(covFile + ".classes"))
                .IsEquivalentTo(new[] { "A\tMarkdig.Tests.TestStress" });
        }
        finally
        {
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".names",
                covFile + ".classes",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>A serial host names the test it is running, so a hit where the test's async flow
    /// doesn't reach (tests under ExecutionContext.SuppressFlow) belongs to that test, marked as
    /// off-flow. With no test running it stays "*", which still owes a cold run.</summary>
    [Test]
    public async Task Cover_attributes_a_hit_off_the_tests_flow_to_the_running_test()
    {
        var covFile = Path.GetTempFileName();

        static Task OffFlow(int mutantId)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(() => MutantContext.Hit(mutantId));
            }
        }

        try
        {
            var host = new FakeHost
            {
                OnRunAll = async (sink, _) =>
                {
                    MutantContext.CurrentTest.Value = "A";
                    MutantContext.RunningTest = "A";
                    MutantContext.Hit(12);
                    await OffFlow(11);
                    await OffFlow(12);
                    await OffFlow(14);
                    await OffFlow(15);
                    MutantContext.Hit(15);
                    MutantContext.RunningTest = null;
                    MutantContext.CurrentTest.Value = null;
                    await OffFlow(13);
                    await OffFlow(14);
                    sink.Result("A", passed: true, 1, null);
                },
            };
            await Serve(host, "COVER " + covFile, "BYE");

            // Each line is a mutant id and the uids that hit it; "*" is a hit with no test running, "~" marks off-flow
            // and "~A" that A only ever reached it that way.
            var hits = File.ReadLines(covFile)
                .Select(l => l.Split('\t'))
                .ToDictionary(
                    sp => int.Parse(sp[0]),
                    sp => string.Join(",", sp.Skip(1).Where(u => u.Length > 0).Order()));
            const string offFlow = MutantContext.OffFlow;
            var onlyOff = MutantContext.OffFlowOnly("A");
            await Assert.That(hits[11]).IsEqualTo(string.Join(",", new[] { "A", offFlow, onlyOff }.Order()));
            // On its own flow too, whichever came first.
            await Assert.That(hits[12]).IsEqualTo(string.Join(",", new[] { "A", offFlow }.Order()));
            await Assert.That(hits[15]).IsEqualTo(string.Join(",", new[] { "A", offFlow }.Order()));
            await Assert.That(hits[13]).IsEqualTo("*");
            // Hit both ways: it keeps the "*" that owes a cold run, as well as the off-flow mark.
            await Assert.That(hits[14]).IsEqualTo(string.Join(",", new[] { "*", "A", offFlow, onlyOff }.Order()));
        }
        finally
        {
            MutantContext.RunningTest = null;
            MutantContext.ClearCoverage();
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>xUnit builds a class or collection fixture before the tests that share it, with no test case running,
    /// and builds it again for every run of them. A hit while it is built belongs to each of those tests: the coverage
    /// file names them, and what the fixture declares joins their envelopes. A scope the host can't name tests for is
    /// a hit outside any test.</summary>
    [Test]
    public async Task Cover_credits_a_hit_while_a_fixture_is_built_to_the_tests_sharing_it()
    {
        var covFile = Path.GetTempFileName();
        const string fixture = FixtureScope.Prefix + "1";
        const string unknown = FixtureScope.Prefix + "2";
        try
        {
            var host = new FakeHost
            {
                Fixtures = { [fixture] = ["FixtureA", "FixtureB"] },
                OnRunAll = (sink, _) =>
                {
                    MutantContext.CurrentTest.Value = fixture;
                    MutantContext.Hit(31);
                    MutantContext.Hit(32);
                    MutantContext.DeclareOperationSize(40);
                    MutantContext.CurrentTest.Value = unknown;
                    MutantContext.Hit(33);
                    MutantContext.CurrentTest.Value = "FixtureA";
                    MutantContext.Hit(32);
                    MutantContext.DeclareOperationSize(10);
                    MutantContext.CurrentTest.Value = null;
                    sink.Result("FixtureA", passed: true, 1, null);
                    sink.Result("FixtureB", passed: true, 1, null);
                    return Task.CompletedTask;
                },
            };
            await Serve(host, "COVER " + covFile, "BYE");

            var hits = File.ReadLines(covFile)
                .Select(l => l.Split('\t'))
                .ToDictionary(
                    sp => int.Parse(sp[0]),
                    sp => string.Join(",", sp.Skip(1).Where(u => u.Length > 0).Order()));
            await Assert.That(hits[31]).IsEqualTo("FixtureA,FixtureB");
            await Assert.That(hits[32]).IsEqualTo("FixtureA,FixtureB");
            await Assert.That(hits[33]).IsEqualTo("*");
            var budgets = File.ReadLines(covFile + ".budget").ToHashSet();
            await Assert.That(budgets).Contains("FixtureA\t40.0");
            await Assert.That(budgets).Contains("FixtureB\t40.0");
            await Assert.That(budgets.Any(l => l.StartsWith(FixtureScope.Prefix, StringComparison.Ordinal))).IsFalse();
        }
        finally
        {
            MutantContext.CurrentTest.Value = null;
            MutantContext.ClearCoverage();
            foreach (var f in new[]
            {
                covFile,
                covFile + ".time",
                covFile + ".skip",
                covFile + ".budget",
                covFile + ".fail"
            })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>A mutant's point reached while the fixture its tests share is built is reached in each of them: their
    /// run built the fixture with the mutant active. Counting it only for the test that also called the point would
    /// read the other passed tests as runs that never reached it, and send the survivor to a fresh worker.</summary>
    [Test]
    public async Task Run_counts_a_point_reached_while_a_fixture_is_built_as_reached_in_the_tests_sharing_it()
    {
        const string fixture = FixtureScope.Prefix + "1";
        var host = new FakeHost
        {
            Fixtures = { [fixture] = ["A", "B"] },
            OnRunTests = (_, _, _, sink, _) =>
            {
                MutantContext.CurrentTest.Value = fixture;
                _ = MutantContext.IsActive(7);
                MutantContext.CurrentTest.Value = "A";
                _ = MutantContext.IsActive(7);
                MutantContext.CurrentTest.Value = null;
                sink.Result("A", passed: true, 1.0, null);
                sink.Result("B", passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host, RunCommand.Format(7, 30_000, 500, 0, new[] { ("A", 500), ("B", 500) }), "BYE");

        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(res.Passed).IsEqualTo(2);
        await Assert.That(res.Reach).IsEqualTo(Reach.Ran);
    }

    [Test]
    public async Task Stats_answers_with_numeric_fields_and_the_loop_keeps_serving()
    {
        // The diagnostic probe the rerun-drift harness interleaves with reps. Two ways it
        // can silently ruin a bench: no reply at all (the harness blocks) or a reply the harness
        // parses into missing columns. Both are pinned here, along with the loop surviving it.
        var lines = await Serve(new FakeHost { TestCount = 1 }, "STATS", "STATS", "BYE");

        var stats = lines.First(l => l.StartsWith("STATS ", StringComparison.Ordinal));
        var fields = stats.Split(' ').Skip(1)
            .Select(kv => kv.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1]);
        foreach (var key in new[] { "asm", "alc", "heap", "gc0", "gc2" })
        {
            await Assert.That(fields.ContainsKey(key)).IsTrue();
            await Assert.That(long.TryParse(fields[key], out var v) && v >= 0).IsTrue();
        }

        // The two counters that must be positive in any live worker — a zero here would mean the
        // harness is charting a field the loop isn't actually reading.
        await Assert.That(long.Parse(fields["asm"])).IsGreaterThan(0);
        await Assert.That(long.Parse(fields["alc"])).IsGreaterThan(0);

        // ...and STATS is not a terminator: the next command still gets served.
        await Assert.That(lines.Count(l => l.StartsWith("STATS ", StringComparison.Ordinal))).IsEqualTo(2);
    }

    [Test]
    public async Task Res_names_the_mutant_whose_cached_exception_failed_a_later_run()
    {
        // A Lazy<T> caches its factory's exception and rethrows the SAME object on every later
        // access. Mutant 11 breaks the factory (a real kill); mutant 12 then fails on 11's
        // exception, which is a carried verdict, not 12's.
        CarriedExceptions.Install();
        var cached = new Lazy<int>(() => throw new InvalidOperationException("factory broke"));
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                try
                {
                    _ = cached.Value;
                    sink.Result(uids[0], passed: true, 1.0, null);
                }
                catch (InvalidOperationException e)
                {
                    sink.Result(uids[0], passed: false, 1.0, e.Message);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(11, 30_000, 500, 0, new[] { ("A", 100) }),
            RunCommand.Format(12, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(11, 0, 1, cancelled: false, "A", "factory broke"));
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(12, 0, 1, cancelled: false, "A", "factory broke", carriedFrom: 11));
    }

    [Test]
    public async Task A_retry_of_the_same_mutant_failing_on_its_own_cached_exception_is_carried()
    {
        // A requeued timeout can land back on the same worker. Its first attempt's cached failure
        // must not confirm the kill just because the mutant id matches.
        CarriedExceptions.Install();
        var cached = new Lazy<int>(() => throw new InvalidOperationException("factory broke"));
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                try
                {
                    _ = cached.Value;
                    sink.Result(uids[0], passed: true, 1.0, null);
                }
                catch (InvalidOperationException e)
                {
                    sink.Result(uids[0], passed: false, 1.0, e.Message);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var run = RunCommand.Format(31, 30_000, 500, 0, new[] { ("A", 100) });
        var lines = await Serve(host, run, run, "BYE");

        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(31, 0, 1, cancelled: false, "A", "factory broke"));
        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(31, 0, 1, cancelled: false, "A", "factory broke", carriedFrom: 31));
    }

    [Test]
    public async Task A_fresh_exception_of_the_same_type_and_message_is_not_carried()
    {
        CarriedExceptions.Install();
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                try
                {
                    throw new InvalidOperationException("same text");
                }
                catch (InvalidOperationException e)
                {
                    sink.Result(uids[0], passed: false, 1.0, e.Message);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(21, 30_000, 500, 0, new[] { ("A", 100) }),
            RunCommand.Format(22, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(WithoutTiming(lines)).Contains(
            WorkerProtocol.FormatRes(22, 0, 1, cancelled: false, "A", "same text"));
    }

    [Test]
    public async Task Inline_clean_replay_runs_the_killer_with_mutant_zero_and_keeps_timings_separate()
    {
        var clock = new FakeTimeProvider();
        var activeIds = new List<int>();
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, _) =>
            {
                activeIds.Add(MutantContext.ActiveId);
                if (MutantContext.ActiveId == 7)
                {
                    sink.Result(uids[0], passed: true, 1.5, null);
                    sink.Result(uids[1], passed: false, 2.5, "B — boom");
                }
                else
                {
                    clock.Advance(TimeSpan.FromMilliseconds(30));
                    sink.Result(uids[0], passed: true, 10.0, null);
                }
                return default;
            },
        };
        var lines = await Serve(host, clock,
            RunCommand.Format(7, 30_000, 500, 0, new[] { ("A", 500), ("B", 500) }, cleanReplay: true), "BYE");

        await Assert.That(host.PreparedActiveIds).IsEquivalentTo(new[] { 0, 0 });
        await Assert.That(host.Calls.Count).IsEqualTo(2);
        await Assert.That(host.Calls[1].Uids).IsEquivalentTo(new[] { "B" });
        await Assert.That(activeIds).IsEquivalentTo(new[] { 7, 0 });

        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((res.Passed, res.Failed, res.KilledBy)).IsEqualTo((1, 1, "B"));
        await Assert.That(res.RunMs!.Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(res.TestMs).IsEqualTo(4.0);
        await Assert.That(res.CleanReplay).IsNotNull();
        await Assert.That(res.CleanReplay!.Value.Passed).IsTrue();
        await Assert.That(res.CleanReplay.Value.Ms).IsEqualTo(30.0);
    }

    [Test]
    public async Task Inline_clean_replay_reports_failure_when_the_killer_fails_unmutated_or_underruns()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: false, 1.0, "still broken");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(8, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");

        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(res.CleanReplay).IsNotNull();
        await Assert.That(res.CleanReplay!.Value.Passed).IsFalse();

        // An unmutated replay that reports no verdict under-runs and reads as failed too.
        var underrunHost = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                if (MutantContext.ActiveId == 9)
                {
                    sink.Result(uids[0], passed: false, 1.0, "boom");
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var underrunLines = await Serve(underrunHost,
            RunCommand.Format(9, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var underrunRes = RunResult.Parse(
            underrunLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(underrunRes.CleanReplay).IsNotNull();
        await Assert.That(underrunRes.CleanReplay!.Value.Passed).IsFalse();
    }

    [Test]
    public async Task Inline_clean_replay_is_skipped_for_survivors_guard_kills_and_carried_failures()
    {
        // Survivor: no replay.
        var survivorHost = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var survivorLines = await Serve(survivorHost,
            RunCommand.Format(10, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        await Assert.That(survivorHost.Calls.Count).IsEqualTo(1);
        await Assert.That(RunResult.Parse(survivorLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!
            .Value.CleanReplay).IsNull();

        // Guard kill: no replay.
        var guardHost = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, _) =>
            {
                MutantContext.ArmDeadline(1);
                await Task.Delay(20);
                try
                {
                    MutantContext.Checkpoint();
                }
                catch (Exception e) when (e.GetType().Name == "MutationTimeoutException") { }
                sink.Result(uids[0], passed: false, 1.0, "deadline");
                return default;
            },
        };
        var guardLines = await Serve(guardHost,
            RunCommand.Format(11, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        await Assert.That(guardHost.Calls.Count).IsEqualTo(1);
        await Assert.That(RunResult.Parse(guardLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!
            .Value.CleanReplay).IsNull();

        // Carried exception: no replay on the second mutant.
        CarriedExceptions.Install();
        var cached = new Lazy<int>(() => throw new InvalidOperationException("cached"));
        var carriedHost = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                try
                {
                    _ = cached.Value;
                    sink.Result(uids[0], passed: true, 1.0, null);
                }
                catch (InvalidOperationException e)
                {
                    sink.Result(uids[0], passed: false, 1.0, e.Message);
                }
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var carriedLines = await Serve(carriedHost,
            RunCommand.Format(41, 30_000, 500, 0, new[] { ("A", 500) }),
            RunCommand.Format(42, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var second = carriedLines.Select(RunResult.Parse).Where(r => r is not null).Last()!.Value;
        await Assert.That(second.CarriedFrom).IsEqualTo(41);
        await Assert.That(second.CleanReplay).IsNull();
        await Assert.That(carriedHost.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Inline_clean_replay_thread_reset_requires_clean_control_and_clean_kill_confirmation()
    {
        // Thread-local poisoning caused by THIS mutant: fails on dirty thread, passes unmutated on a fresh thread,
        // and still fails cleanly with the mutant active on another fresh thread -> accepted and thread retired.
        FakeHost ownPoisonHost = null!;
        ownPoisonHost = new FakeHost
        {
            SupportsThreadReset = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                var passes = MutantContext.ActiveId == 0 && ownPoisonHost.ThreadResets > 0;
                sink.Result(uids[0], passed: passes, 1.0, passes ? null : "broken");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var ownLines = await Serve(ownPoisonHost,
            RunCommand.Format(51, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var ownRes = RunResult.Parse(ownLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(ownPoisonHost.ThreadResets).IsEqualTo(3);
        await Assert.That(ownPoisonHost.Calls.Count).IsEqualTo(4);
        await Assert.That(ownRes.CleanReplay!.Value.Passed).IsTrue();

        // Thread-local poisoning left by an EARLIER mutant: deciding run and first replay fail on the dirty thread,
        // fresh unmutated control passes, and fresh mutated confirmation ALSO passes -> rejected as failed replay so
        // the sweep replaces the worker and re-decides the mutant.
        FakeHost earlierPoisonHost = null!;
        earlierPoisonHost = new FakeHost
        {
            SupportsThreadReset = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                var passes = earlierPoisonHost.ThreadResets > 0;
                sink.Result(uids[0], passed: passes, 1.0, passes ? null : "stale tls");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var earlierLines = await Serve(earlierPoisonHost,
            RunCommand.Format(53, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var earlierRes = RunResult.Parse(earlierLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!
            .Value;
        await Assert.That(earlierPoisonHost.ThreadResets).IsEqualTo(2);
        await Assert.That(earlierPoisonHost.Calls.Count).IsEqualTo(4);
        await Assert.That(earlierRes.CleanReplay!.Value.Passed).IsFalse();

        // Process-wide poisoning: fails even unmutated on a fresh thread, so confirmation is skipped and replay fails.
        var staticHost = new FakeHost
        {
            SupportsThreadReset = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: false, 1.0, "poisoned static");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var staticLines = await Serve(staticHost,
            RunCommand.Format(52, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var staticRes = RunResult.Parse(staticLines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That(staticHost.ThreadResets).IsEqualTo(1);
        await Assert.That(staticHost.Calls.Count).IsEqualTo(3);
        await Assert.That(staticRes.CleanReplay!.Value.Passed).IsFalse();
    }

    [Test]
    public async Task Inline_clean_replay_exception_still_emits_the_deciding_res_with_failed_replay()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                if (MutantContext.ActiveId == 60)
                {
                    sink.Result(uids[0], passed: false, 1.0, "boom");
                    return Task.FromResult(default(HostRunOutcome));
                }

                throw new InvalidOperationException("replay crashed");
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(60, 30_000, 500, 0, new[] { ("A", 500) }, cleanReplay: true), "BYE");
        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((res.MutantId, res.Failed, res.KilledBy)).IsEqualTo((60, 1, "A"));
        await Assert.That(res.CleanReplay).IsNotNull();
        await Assert.That(res.CleanReplay!.Value.Passed).IsFalse();
    }

    [Test]
    public async Task Inline_clean_replay_caps_its_timeout_to_the_inactivity_window()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.Result(uids[0], passed: MutantContext.ActiveId == 0, 1.0,
                    MutantContext.ActiveId == 0 ? null : "boom");
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        await Serve(host,
            RunCommand.Format(61, 10_000, 1_500, 0, new[] { ("A", 8_000) }, cleanReplay: true), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(2);
        await Assert.That(host.Calls[0].TimeoutMs).IsEqualTo(10_000);
        await Assert.That(host.Calls[1].TimeoutMs).IsEqualTo(1_500);
    }

    /// <summary>A host that hands back a cancelled run before its framework has delivered every message: the
    /// stragglers reach the old run's sink while the next run is going. The orchestrator reads any <c>PRG</c> as news of
    /// the run it is waiting on, so nothing about a run may follow its <c>RES</c>.</summary>
    [Test]
    public async Task A_host_reporting_after_its_cancelled_run_returned_writes_nothing_after_the_result()
    {
        var time = new FakeTimeProvider();
        RunSink? cancelledRun = null;
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, ct) =>
            {
                if (cancelledRun is null)
                {
                    cancelledRun = sink;
                    var returned = new TaskCompletionSource<HostRunOutcome>();
                    ct.Register(() => returned.TrySetResult(default));
                    sink.CaseStarting("A", "A");
                    sink.Result("A", passed: false, 1.0, "boom");
                    sink.CaseFinished("A");
                    return returned.Task;
                }

                // Past both heartbeat intervals, so neither is held back by the last beat.
                time.Advance(TimeSpan.FromSeconds(1));
                cancelledRun.CaseStarting("B", "B");
                time.Advance(TimeSpan.FromSeconds(1));
                cancelledRun.Result("B", passed: true, 1.0, null);
                cancelledRun.CaseFinished("B");
                sink.Result(uids[0], passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host, time,
            RunCommand.Format(1, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }),
            RunCommand.Format(2, 30_000, 500, 0, new[] { ("C", 100) }),
            "BYE");

        var afterFirst = lines.SkipWhile(l => !l.StartsWith("RES 1 ", StringComparison.Ordinal)).Skip(1).ToArray();
        await Assert.That(afterFirst.Where(l => l == "PRG 1" || l.StartsWith("PRG 1 ", StringComparison.Ordinal)))
            .IsEmpty();
        await Assert.That(afterFirst.Any(l => l.StartsWith("RES 2 ", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Overstay_after_clean_kill_emits_res_with_worker_exiting_instead_of_discarding_kill()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, _) =>
            {
                sink.CaseStarting("A", "A");
                sink.CaseStarting("B", "B");
                sink.Result("A", passed: false, 2.0, "A — boom");
                sink.CaseFinished("A");
                ready.TrySetResult();
                // Sibling B ignores cancellation and stays stuck until the fake exit releases it.
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return default;
            },
        };
        var clock = new WatchdogClock(advanceGrace: true);
        var serve = Serve(host, clock, code => exited.TrySetResult(code),
            RunCommand.Format(17, 60_000, 1_500, 0, new[] { ("A", 150), ("B", 150) }, cleanReplay: true),
            "BYE");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var lines = await clock.Drive(serve).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await exited.Task).IsEqualTo(WorkerExit.Overstay);
        await Assert.That(
            lines.Any(l => l.StartsWith(WorkerProtocol.OverstayPrefix, StringComparison.Ordinal))).IsFalse();
        var resLines = lines.Where(l => l.StartsWith("RES ", StringComparison.Ordinal)).ToArray();
        await Assert.That(resLines.Length).IsEqualTo(1);
        var res = RunResult.Parse(resLines[0])!.Value;
        await Assert.That((res.MutantId, res.Failed, res.Cancelled, res.GuardKill, res.KilledBy, res.Detail))
            .IsEqualTo((17, 1, false, false, "A", "A — boom"));
        await Assert.That(res.CleanReplay).IsNull();
        await Assert.That(res.WorkerExiting).IsTrue();
        await Assert.That(MutantContext.ActiveId).IsEqualTo(0);
        await Assert.That(MutantContext.DeadlineToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task Clean_kill_with_large_budget_stuck_sibling_exits_after_bail_unwind_grace_with_res()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            OnRunTests = async (uids, _, _, sink, _) =>
            {
                sink.CaseStarting("Fast", "Fast");
                sink.CaseStarting("Slow", "Slow");
                sink.Result("Fast", passed: false, 1.0, "Fast — assertion");
                sink.CaseFinished("Fast");
                ready.TrySetResult();
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return default;
            },
        };
        var clock = new WatchdogClock();
        var start = clock.GetTimestamp();
        var serve = Serve(host, clock, code => exited.TrySetResult(code),
            RunCommand.Format(23, 60_000, 20_000, 0, new[] { ("Fast", 1_000), ("Slow", 60_000) }),
            "BYE");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var lines = await clock.Drive(serve).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await exited.Task).IsEqualTo(WorkerExit.Overstay);
        await Assert.That(clock.GetElapsedTime(start).TotalMilliseconds).IsLessThan(2_000);
        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((res.MutantId, res.Failed, res.Cancelled, res.KilledBy, res.WorkerExiting))
            .IsEqualTo((23, 1, false, "Fast", true));
    }

    // A test's clean-up can run inside the cancel, and block there.
    [Test]
    public async Task An_overstaying_test_whose_clean_up_blocks_the_cancel_still_ends_the_worker()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedWhileBlocked = false;
        var host = new FakeHost
        {
            OnRunTests = async (_, _, _, sink, ct) =>
            {
                sink.CaseStarting("Hang", "Hang");
                using var reg = ct.Register(() =>
                {
                    blocked.TrySetResult();
                    exitedWhileBlocked = exited.Task.Wait(TimeSpan.FromSeconds(10));
                });
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(20));
                return default;
            },
        };
        var clock = new WatchdogClock(advanceGrace: true, beforeGrace: blocked.Task);
        await clock.Drive(Serve(host, clock, code => exited.TrySetResult(code),
                RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await exited.Task).IsEqualTo(WorkerExit.Overstay);
        await Assert.That(exitedWhileBlocked).IsTrue();
    }

    // A failure can also come once every test has finished, from a class or a fixture's teardown.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_clean_up_that_blocks_the_bail_does_not_lose_the_kill(bool testRunning)
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedWhileBlocked = false;
        var host = new FakeHost
        {
            OnRunTests = async (_, _, _, sink, ct) =>
            {
                sink.CaseStarting("Fast", "Fast");
                if (testRunning)
                {
                    sink.CaseStarting("Slow", "Slow");
                }
                else
                {
                    sink.CaseFinished("Fast");
                }

                using var reg = ct.Register(() =>
                {
                    blocked.TrySetResult();
                    exitedWhileBlocked = exited.Task.Wait(TimeSpan.FromSeconds(10));
                });
                await Task.Run(() => sink.Result("Fast", passed: false, 1.0, "Fast — assertion"));
                return default;
            },
        };
        var clock = new WatchdogClock();
        var serve = Serve(host, clock, code => exited.TrySetResult(code),
            RunCommand.Format(23, 60_000, 20_000, 0, new[] { ("Fast", 1_000), ("Slow", 60_000) }), "BYE");
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var lines = await clock.Drive(serve).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(exitedWhileBlocked).IsTrue();
        await Assert.That(await exited.Task).IsEqualTo(WorkerExit.Overstay);
        var res = RunResult.Parse(lines.Single(l => l.StartsWith("RES ", StringComparison.Ordinal)))!.Value;
        await Assert.That((res.MutantId, res.Failed, res.KilledBy, res.WorkerExiting))
            .IsEqualTo((23, 1, "Fast", true));
    }

    [Test]
    public async Task Overstay_without_clean_kill_or_after_guard_kill_emits_no_res()
    {
        // Plain hang with no failing test: emits OVS and exits 87 without RES.
        var hangExited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hangOutput = new StringWriter();
        string[]? hangLinesAtExit = null;
        var hangHost = new FakeHost
        {
            OnRunTests = async (_, _, _, sink, _) =>
            {
                sink.CaseStarting("Hang", "Hang");
                await hangExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return default;
            },
        };
        var hangClock = new WatchdogClock(advanceGrace: true);
        await hangClock.Drive(Serve(host: hangHost, time: hangClock, output: hangOutput, exit: code =>
                {
                    hangLinesAtExit = hangOutput.ToString()
                        .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                    hangExited.TrySetResult(code);
                },
                RunCommand.Format(24, 60_000, 1_500, 0, new[] { ("Hang", 150) }),
                "BYE"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await hangExited.Task).IsEqualTo(WorkerExit.Overstay);
        await Assert.That(hangLinesAtExit!).Contains("OVS 24 Hang");
        await Assert.That(hangLinesAtExit!.Where(l => l.StartsWith("RES ", StringComparison.Ordinal))).IsEmpty();

        // Guard kill followed by stuck sibling: not a clean assertion kill, so overstay exits without RES.
        var guardExited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardOutput = new StringWriter();
        string[]? guardLinesAtExit = null;
        var guardHost = new FakeHost
        {
            OnRunTests = async (_, _, _, sink, _) =>
            {
                sink.CaseStarting("A", "A");
                sink.CaseStarting("B", "B");
                MutantContext.ArmDeadline(1);
                await Task.Delay(20);
                try
                {
                    MutantContext.Checkpoint();
                }
                catch (Exception e) when (e.GetType().Name == "MutationTimeoutException") { }

                sink.Result("A", passed: false, 1.0, "deadline");
                sink.CaseFinished("A");
                guardRecorded.TrySetResult();
                await guardExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return default;
            },
        };
        var guardClock = new WatchdogClock(advanceGrace: true);
        var guardServe = Serve(host: guardHost, time: guardClock, output: guardOutput, exit: code =>
            {
                guardLinesAtExit = guardOutput.ToString()
                    .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                guardExited.TrySetResult(code);
            },
            RunCommand.Format(25, 60_000, 1_500, 0, new[] { ("A", 150), ("B", 150) }),
            "BYE");
        await guardRecorded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await guardClock.Drive(guardServe).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await guardExited.Task).IsEqualTo(WorkerExit.Overstay);
        await Assert.That(guardLinesAtExit!.Where(l => l.StartsWith("RES ", StringComparison.Ordinal))).IsEmpty();
        await Assert.That(guardLinesAtExit!.Where(l => l.StartsWith("OVS ", StringComparison.Ordinal))).IsEmpty();
    }

    [Test]
    public async Task Overstay_after_clean_kill_preserves_carried_exception_origin()
    {
        CarriedExceptions.Install();
        var cached = new Lazy<int>(() => throw new InvalidOperationException("cached boom"));
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            OnRunTests = async (_, _, _, sink, _) =>
            {
                if (MutantContext.ActiveId == 71)
                {
                    try
                    {
                        _ = cached.Value;
                    }
                    catch (InvalidOperationException e)
                    {
                        sink.Result("A", passed: false, 1.0, e.Message);
                    }
                    return default;
                }

                sink.CaseStarting("A", "A");
                sink.CaseStarting("B", "B");
                try
                {
                    _ = cached.Value;
                }
                catch (InvalidOperationException e)
                {
                    sink.Result("A", passed: false, 1.0, e.Message);
                }
                sink.CaseFinished("A");
                ready.TrySetResult();
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return default;
            },
        };
        var clock = new WatchdogClock(advanceGrace: true);
        var serve = Serve(host, clock, code => exited.TrySetResult(code),
            RunCommand.Format(71, 60_000, 1_500, 0, new[] { ("A", 150) }),
            RunCommand.Format(72, 60_000, 1_500, 0, new[] { ("A", 150), ("B", 150) }),
            "BYE");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var lines = await clock.Drive(serve).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await exited.Task).IsEqualTo(WorkerExit.Overstay);
        var res = lines.Select(RunResult.Parse).Where(r => r is { MutantId: 72 }).Single()!.Value;
        await Assert.That((res.CarriedFrom, res.WorkerExiting, res.KilledBy)).IsEqualTo((71, true, "A"));
    }
}
