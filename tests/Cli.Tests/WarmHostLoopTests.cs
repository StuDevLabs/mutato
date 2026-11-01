using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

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

        public Task RunAllAsync(RunSink sink, CancellationToken ct) =>
            OnRunAll?.Invoke(sink, ct) ?? Task.CompletedTask;

        public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
            RunSink sink, CancellationToken ct)
        {
            Calls.Add((uids.ToArray(), timeoutMs, failFast));
            return OnRunTests?.Invoke(uids, timeoutMs, failFast, sink, ct) ?? Task.FromResult(default(HostRunOutcome));
        }
    }

    private static async Task<string[]> Serve(FakeHost host, Func<Task<bool>>? probe = null, params string[] commands)
    {
        var input = new StringReader(string.Join(Environment.NewLine, commands));
        var output = new StringWriter();
        await WarmHostLoop.ServeAsync(host, input, output, probe);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    [Test]
    public async Task Ready_line_reports_the_host_case_count()
    {
        var lines = await Serve(new FakeHost { TestCount = 42 }, null, "BYE");
        await Assert.That(lines[0]).IsEqualTo("READY 42 PRG");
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
        var lines = await Serve(host, null,
            RunCommand.Format(7, 45_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That(host.Calls[0].Uids).IsEquivalentTo(new[] { "A", "B" });
        await Assert.That(host.Calls[0].TimeoutMs).IsEqualTo(45_000);
        await Assert.That(host.Calls[0].FailFast).IsTrue();
        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(7, 2, 0, cancelled: false, executed: false, inert: 2));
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
        var lines = await Serve(host, null,
            RunCommand.Format(3, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        // The bail cancels the run — but a bail is a normal kill, not a coop-timeout, so the
        // RES cancelled flag stays 0.
        await Assert.That(tokenCancelledAfterFailure).IsTrue();
        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(3, 0, 1, cancelled: false, "A", "boom", executed: false));
    }

    [Test]
    public async Task Res_names_the_first_failing_test_not_a_later_one()
    {
        // Two failures land before the bail takes effect: the kill belongs to the first (#467).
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
        var lines = await Serve(host, null,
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
        var lines = await Serve(host, null,
            RunCommand.Format(5, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(2);
        await Assert.That(host.Calls[0].FailFast).IsTrue();
        await Assert.That(host.Calls[1].FailFast).IsFalse();
        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(5, 2, 0, cancelled: false, executed: false, inert: 2));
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
        var lines = await Serve(host, null,
            RunCommand.Format(6, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }), "BYE");

        await Assert.That(host.Calls.Count).IsEqualTo(1);
        await Assert.That(lines).Contains(WorkerProtocol.FormatRes(6, 0, 1, cancelled: false, executed: false));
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
        var lines = await Serve(host, null,
            RunCommand.Format(8, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(lines).Contains(WorkerProtocol.FormatRes(8, 0, 0, cancelled: true, executed: false));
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
                sink.CaseStarting(uids[0]);
                var released = new TaskCompletionSource();
                using var reg = ct.Register(() => released.TrySetResult());
                await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
                sink.CaseFinished(uids[0]);
                return default;
            },
        };
        var lines = await Serve(host, null,
            RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE");

        await Assert.That(lines).Contains(WorkerProtocol.FormatRes(9, 0, 0, cancelled: true, executed: false));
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
        await Serve(host, null,
            RunCommand.Format(4, 30_000, 500, 123.5, new[] { ("A", 100) }), "BYE");

        await Assert.That(duringRun).IsEqualTo(123.5);
        await Assert.That(MutantContext.EnvelopeCeiling).IsEqualTo(0); // teardown, even mid-protocol
    }

    [Test]
    public async Task Recheck_on_a_host_without_one_answers_unsupported_not_silence()
    {
        var covFile = Path.GetTempFileName();
        try
        {
            var host = new FakeHost { CanRecheck = false };
            var lines = await Serve(host, null, "RECHECK " + covFile, "BYE");
            await Assert.That(lines).Contains(WorkerProtocol.FormatRechecked(-1, 0, 0));
        }
        finally
        {
            File.Delete(covFile);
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
                    sink.CaseStarting("A");
                    sink.Result("A", passed: true, 12.0, null);
                    sink.CaseFinished("A");
                    return Task.CompletedTask;
                },
            };
            var lines = await Serve(host, null, "COVER " + covFile, "BYE");

            await Assert.That(lines).Contains(WorkerProtocol.FormatCovered(0, 1, 0));
            await Assert.That(File.Exists(covFile)).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(covFile + ".time")).Contains("A");
        }
        finally
        {
            foreach (var f in new[] { covFile, covFile + ".time", covFile + ".budget", covFile + ".fail" })
            {
                File.Delete(f);
            }
        }
    }

    [Test]
    public async Task Stats_answers_with_numeric_fields_and_the_loop_keeps_serving()
    {
        // The diagnostic probe the rerun-drift harness (E39) interleaves with reps. Two ways it
        // can silently ruin a bench: no reply at all (the harness blocks) or a reply the harness
        // parses into missing columns. Both are pinned here, along with the loop surviving it.
        var lines = await Serve(new FakeHost { TestCount = 1 }, null, "STATS", "PROBE-DIRECT", "BYE");

        var stats = lines.Single(l => l.StartsWith("STATS ", StringComparison.Ordinal));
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
        await Assert.That(lines).Contains("DIRECT-ELIGIBLE 0");
    }

    [Test]
    public async Task Probe_direct_answers_through_the_supplied_delegate_or_not_eligible()
    {
        var eligible = await Serve(new FakeHost(), () => Task.FromResult(true), "PROBE-DIRECT", "BYE");
        await Assert.That(eligible).Contains("DIRECT-ELIGIBLE 1");

        // No delegate (a host family where the question is meaningless): answer, don't hang.
        var none = await Serve(new FakeHost(), null, "PROBE-DIRECT", "BYE");
        await Assert.That(none).Contains("DIRECT-ELIGIBLE 0");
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
        var lines = await Serve(host, null,
            RunCommand.Format(11, 30_000, 500, 0, new[] { ("A", 100) }),
            RunCommand.Format(12, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(11, 0, 1, cancelled: false, "A", "factory broke", executed: false));
        await Assert.That(lines).Contains(WorkerProtocol.FormatRes(12, 0, 1, cancelled: false, "A", "factory broke",
            carriedFrom: 11, executed: false));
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
        var lines = await Serve(host, null,
            RunCommand.Format(21, 30_000, 500, 0, new[] { ("A", 100) }),
            RunCommand.Format(22, 30_000, 500, 0, new[] { ("A", 100) }), "BYE");

        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(22, 0, 1, cancelled: false, "A", "same text", executed: false));
    }

    [Test]
    public async Task Execution_witness_reports_whether_the_active_mutant_point_ran()
    {
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                // A woven schema evaluates Sel(id) for EVERY mutant at the site; only the active
                // one's evaluation counts as the mutant executing.
                _ = MutantContext.Sel(30);
                if (uids[0] == "hits-active")
                {
                    _ = MutantContext.Sel(31);
                }
                sink.Result(uids[0], passed: true, 1.0, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(host, null,
            RunCommand.Format(31, 30_000, 500, 0, new[] { ("hits-active", 100) }),
            RunCommand.Format(31, 30_000, 500, 0, new[] { ("misses-it", 100) }), "BYE");

        await Assert.That(lines).Contains(WorkerProtocol.FormatRes(31, 1, 0, cancelled: false, executed: true));
        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(31, 1, 0, cancelled: false, executed: false, inert: 1));
    }

    [Test]
    public async Task A_surviving_run_counts_covering_tests_that_passed_without_executing_the_mutant()
    {
        // Test A executes mutant 41; test B covers it on paper but reads a cached result, so its
        // pass says nothing about 41. Hits are attributed through the host's test resolver.
        var host = new FakeHost
        {
            OnRunTests = (uids, _, _, sink, _) =>
            {
                foreach (var uid in uids)
                {
                    MutantContext.CurrentTest.Value = uid;
                    if (uid == "A")
                    {
                        _ = MutantContext.Sel(41);
                    }
                    sink.Result(uid, passed: true, 1.0, null);
                }
                MutantContext.CurrentTest.Value = null;
                return Task.FromResult(default(HostRunOutcome));
            },
        };
        var lines = await Serve(
            host,
            null,
            RunCommand.Format(41, 30_000, 500, 0, new[] { ("A", 100), ("B", 100) }),
            "BYE");

        await Assert.That(lines).Contains(
            WorkerProtocol.FormatRes(41, 2, 0, cancelled: false, executed: true, inert: 1));
    }
}
