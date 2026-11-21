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
        public int ActiveIdWhenPrepared = -1;
        public int ActiveIdWhenRun = -1;

        public void PrepareRun() => ActiveIdWhenPrepared = MutantContext.ActiveId;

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
        public bool CanAbandon
        {
            get; init;
        }
        public int Abandons;
        public int ActiveIdWhenAbandoned = -1;
        public Action? Woke;

        public void Abandon(Action woke)
        {
            Abandons++;
            ActiveIdWhenAbandoned = MutantContext.ActiveId;
            Woke = woke;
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
            ActiveIdWhenRun = MutantContext.ActiveId;
            return OnRunTests?.Invoke(uids, timeoutMs, failFast, sink, ct) ?? Task.FromResult(default(HostRunOutcome));
        }
    }

    private static async Task<string[]> Serve(FakeHost host, params string[] commands)
    {
        var input = new StringReader(string.Join(Environment.NewLine, commands));
        var output = new StringWriter();
        await WarmHostLoop.ServeAsync(host, input, output);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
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
                var released = new TaskCompletionSource();
                using var reg = ct.Register(() => released.TrySetResult());
                await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
                sink.CaseFinished(uids[0]);
                return default;
            },
        };
        var lines = await Serve(host,
            RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }), "BYE");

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
            foreach (var f in new[] { covFile, covFile + ".time", covFile + ".budget", covFile + ".fail" })
            {
                File.Delete(f);
            }
        }
    }

    /// <summary>A serial host names the test it is running, so a hit where the test's async flow
    /// doesn't reach (Kevlar's ExecutionContext.SuppressFlow tests) belongs to that test, marked as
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
                    MutantContext.RunningTest = null;
                    MutantContext.CurrentTest.Value = null;
                    await OffFlow(13);
                    await OffFlow(14);
                    sink.Result("A", passed: true, 1, null);
                },
            };
            await Serve(host, "COVER " + covFile, "BYE");

            var data = CoverageMap.Load(covFile);
            await Assert.That(data.Map[11]).IsEquivalentTo(new[] { "A" });
            await Assert.That(data.Map[12]).IsEquivalentTo(new[] { "A" });
            await Assert.That(data.Map[13]).IsEquivalentTo(new[] { CoverageMap.Sentinel });
            // Hit both ways: it keeps the "*" that owes a cold run, as well as the off-flow mark.
            await Assert.That(data.Map[14]).IsEquivalentTo(new[] { "A", CoverageMap.Sentinel });
            await Assert.That(data.OffFlow).IsEquivalentTo(new[] { 11, 12, 14 });
        }
        finally
        {
            MutantContext.RunningTest = null;
            MutantContext.ClearCoverage();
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

    /// <summary>A run that ignores its cooperative kill, on a host that can leave it behind: the worker
    /// answers for it as a hang and serves the next mutant (#534). The spin probe reads no CPU here, because
    /// the test process runs other tests' threads.</summary>
    private static async Task<T> WithAbandoning<T>(int max, Func<Task<T>> body)
    {
        var (read, oldMax) = (AbandonedRuns.ReadThreads, AbandonedRuns.Max);
        AbandonedRuns.Reset();
        AbandonedRuns.Max = max;
        AbandonedRuns.ReadThreads = () => new Dictionary<int, long> { [1] = 0 };
        try
        {
            return await body();
        }
        finally
        {
            AbandonedRuns.ReadThreads = read;
            AbandonedRuns.Max = oldMax;
            AbandonedRuns.Reset();
        }
    }

    private static RunResult Res(string[] lines, int mutantId) =>
        RunResult.Parse(lines.Single(l => l.StartsWith($"RES {mutantId} ", StringComparison.Ordinal)))!.Value;

    [Test]
    public async Task A_run_stuck_past_its_cooperative_kill_is_abandoned_and_the_worker_serves_on()
    {
        var stuck = new TaskCompletionSource<HostRunOutcome>();
        var host = new FakeHost
        {
            CanAbandon = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.CaseStarting(uids[0], uids[0]);
                if (uids[0] == "Hang")
                {
                    return stuck.Task; // deaf to the token: only abandoning ends this run
                }

                sink.Result(uids[0], passed: true, 1, null);
                sink.CaseFinished(uids[0]);
                return Task.FromResult(default(HostRunOutcome));
            },
        };

        var lines = await WithAbandoning(8, () => Serve(host,
            RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }),
            RunCommand.Format(10, 60_000, 500, 0, new[] { ("A", 150) }),
            "BYE"));

        var hung = Res(lines, 9);
        await Assert.That(hung.Abandoned).IsEqualTo(1);
        await Assert.That(hung.Spent).IsFalse();
        await Assert.That(host.Abandons).IsEqualTo(1);
        await Assert.That(host.ActiveIdWhenAbandoned).IsEqualTo(0);
        var next = Res(lines, 10);
        await Assert.That(next).IsEqualTo(next with { Passed = 1, Failed = 0, Cancelled = false, Abandoned = 0 });
        await Assert.That(next.WokeFrom).IsEqualTo(0);
    }

    [Test]
    public async Task An_abandoned_run_that_ends_later_is_reported_by_the_run_it_woke_in()
    {
        var stuck = new TaskCompletionSource<HostRunOutcome>();
        var host = new FakeHost
        {
            CanAbandon = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                if (uids[0] == "Hang")
                {
                    sink.CaseStarting(uids[0], uids[0]);
                    return stuck.Task;
                }

                if (uids[0] == "Wake")
                {
                    // The stuck task ends during this run: its delay came due, say.
                    stuck.TrySetResult(default);
                }

                sink.Result(uids[0], passed: true, 1, null);
                return Task.FromResult(default(HostRunOutcome));
            },
        };

        var lines = await WithAbandoning(8, () => Serve(host,
            RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }),
            RunCommand.Format(10, 60_000, 500, 0, new[] { ("Wake", 150) }),
            RunCommand.Format(11, 60_000, 500, 0, new[] { ("After", 150) }),
            "BYE"));

        await Assert.That(Res(lines, 10).WokeFrom).IsEqualTo(9);
        // Once: the host's own report of the same wake-up doesn't repeat it.
        host.Woke!();
        await Assert.That(Res(lines, 11).WokeFrom).IsEqualTo(0);
        await Assert.That(AbandonedRuns.TakeWoke()).IsEqualTo(0);
    }

    [Test]
    public async Task A_worker_at_its_abandon_limit_says_it_is_spent()
    {
        var host = new FakeHost
        {
            CanAbandon = true,
            OnRunTests = (uids, _, _, sink, _) =>
            {
                sink.CaseStarting(uids[0], uids[0]);
                return new TaskCompletionSource<HostRunOutcome>().Task;
            },
        };

        var lines = await WithAbandoning(2, () => Serve(host,
            RunCommand.Format(9, 60_000, 500, 0, new[] { ("Hang", 150) }),
            RunCommand.Format(10, 60_000, 500, 0, new[] { ("Hang", 150) }),
            "BYE"));

        await Assert.That((Res(lines, 9).Abandoned, Res(lines, 9).Spent)).IsEqualTo((1, false));
        await Assert.That((Res(lines, 10).Abandoned, Res(lines, 10).Spent)).IsEqualTo((2, true));
    }

    [Test]
    public async Task The_abandon_limit_defaults_to_eight_and_zero_turns_it_off()
    {
        await Assert.That(AbandonedRuns.ParseMax(null)).IsEqualTo(8);
        await Assert.That(AbandonedRuns.ParseMax("x")).IsEqualTo(8);
        await Assert.That(AbandonedRuns.ParseMax("-1")).IsEqualTo(8);
        await Assert.That(AbandonedRuns.ParseMax("0")).IsEqualTo(0);
        await Assert.That(AbandonedRuns.ParseMax("3")).IsEqualTo(3);
    }

    /// <summary>Only the spinning half: a sleeping run can't be shown to read low in a process that runs
    /// other tests beside it.</summary>
    [Test]
    public async Task The_spin_probe_sees_a_spinning_thread()
    {
        if (ThreadCpu.Read() is null)
        {
            Skip.Test("no per-thread CPU accounting on this platform");
        }

        using var stop = new CancellationTokenSource();
        var spinner = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
            }
        })
        { IsBackground = true };
        spinner.Start();
        Thread.Sleep(50);
        var before = ThreadCpu.Read()!;
        Thread.Sleep(ThreadCpu.WindowMs);
        var after = ThreadCpu.Read()!;
        stop.Cancel();
        spinner.Join();

        await Assert.That(ThreadCpu.BusiestNs(before, after)).IsGreaterThanOrEqualTo(ThreadCpu.SpinNs);
    }

    [Test]
    public async Task The_spin_probe_counts_the_busiest_thread_and_a_new_one_from_zero()
    {
        var before = new Dictionary<int, long> { [1] = 100, [2] = 5 };
        var after = new Dictionary<int, long> { [1] = 130, [2] = 5, [3] = 70 };
        await Assert.That(ThreadCpu.BusiestNs(before, after)).IsEqualTo(70);
    }
}
