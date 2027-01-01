using Mutato;
using Mutato.Cli;

namespace Agent.Tests;

/// <summary>
/// The coverage pass's per-hit cost. A schema in a hot loop calls <see cref="MutantContext.Hit"/>
/// millions of times per test, so once a (mutant, test) pair is recorded the next hit must cost next
/// to nothing. A host whose test id is the same on every thread (VSTest runs one test at a time and
/// keeps its id in a static) says so at each test boundary, and a hit then skips resolving the test
/// at all. NotInParallel: these drive the real MutantContext process-global state cells.
/// </summary>
[NotInParallel]
public class HitMemoTests
{
    /// <summary>A host's resolver, counted: what it answers, and how often it was asked.</summary>
    private sealed class Host
    {
        public string? Current;
        public int Resolved;

        public string? Resolve()
        {
            Resolved++;
            return Current;
        }

        public void Enter(string? test)
        {
            Current = test;
            MutantContext.TestChanged();
        }
    }

    private static async Task Recording(Func<Host, Task> body)
    {
        var original = MutantContext.CurrentTestResolver;
        var host = new Host();
        MutantContext.ClearCoverage();
        MutantContext.CurrentTestResolver = host.Resolve;
        MutantContext.Recording = true;
        try
        {
            await body(host);
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.CurrentTestResolver = original;
            MutantContext.ClearCoverage();
        }
    }

    [Test]
    public async Task A_host_that_signals_test_boundaries_resolves_each_mutant_once_per_test() =>
        await Recording(async host =>
        {
            host.Enter("A");
            for (var i = 0; i < 1000; i++)
            {
                MutantContext.Hit(7);
                MutantContext.Hit(8);
            }

            await Assert.That(host.Resolved).IsEqualTo(2);

            host.Enter("B");
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            host.Enter(null);
            MutantContext.Hit(7);

            await Assert.That(host.Resolved).IsEqualTo(4);
            var coverage = MutantContext.Coverage;
            await Assert.That(coverage[7]).IsEquivalentTo(new[] { "A", "B", "*" });
            await Assert.That(coverage[8]).IsEquivalentTo(new[] { "A" });
        });

    [Test]
    public async Task A_test_that_runs_again_after_a_boundary_is_recorded_again_after_a_clear() =>
        await Recording(async host =>
        {
            host.Enter("A");
            MutantContext.Hit(7);
            MutantContext.ClearCoverage();
            host.Enter("A");
            MutantContext.Hit(7);

            await Assert.That(MutantContext.Coverage[7]).IsEquivalentTo(new[] { "A" });
        });

    /// <summary>A host that never signals a boundary (TUnit, xUnit v3, MTP: the test id lives on the
    /// test's async flow) keeps resolving per hit, so a change of test with no signal is still seen.
    /// A clear drops a host's earlier signals, so the next pass starts in that mode too.</summary>
    [Test]
    public async Task Without_boundary_signals_every_hit_is_attributed_where_it_runs() =>
        await Recording(async host =>
        {
            host.Enter("A");
            MutantContext.ClearCoverage();
            host.Current = "A";
            MutantContext.Hit(7);
            host.Current = "B";
            MutantContext.Hit(7);

            await Assert.That(MutantContext.Coverage[7]).IsEquivalentTo(new[] { "A", "B" });
        });

    /// <summary>Ids the memo doesn't hold still record, through the lock.</summary>
    [Test]
    public async Task A_mutant_id_past_the_memo_still_records() =>
        await Recording(async host =>
        {
            host.Enter("A");
            MutantContext.Hit(1 << 20);
            MutantContext.Hit(1 << 20);
            host.Enter("B");
            MutantContext.Hit(1 << 20);

            await Assert.That(MutantContext.Coverage[1 << 20]).IsEquivalentTo(new[] { "A", "B" });
        });

    [Test]
    public async Task The_vstest_host_signals_each_test_boundary() =>
        await Recording(async host =>
        {
            // VSTest's own resolver, counted: the static uid the driver's CaseStarting/CaseFinished bracket.
            Func<string?> vstest = VsTestHost.CurrentUidResolver;
            MutantContext.CurrentTestResolver = () =>
            {
                host.Resolved++;
                return vstest();
            };
            var sink = new VsTestHost.Bracket(new RunSink());

            sink.CaseStarting("a", "A", "N.T");
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            sink.CaseFinished("a");
            sink.CaseStarting("b", "B", "N.T");
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            sink.CaseFinished("b");

            await Assert.That(host.Resolved).IsEqualTo(2);
            await Assert.That(MutantContext.Coverage[7]).IsEquivalentTo(new[] { "a", "b" });
        });

    /// <summary>The schemata's call records coverage only while recording, and answers only for the active mutant.
    /// </summary>
    [Test]
    public async Task IsActive_records_only_while_recording_and_answers_for_the_active_mutant() =>
        await Recording(async host =>
        {
            host.Enter("A");
            MutantContext.BeginReach(perTest: false);
            MutantContext.ActiveId = 41;
            try
            {
                MutantContext.Recording = false;
                var quiet = (MutantContext.IsActive(40), MutantContext.IsActive(41));
                await Assert.That(MutantContext.Coverage.ContainsKey(40)).IsFalse();
                await Assert.That(host.Resolved).IsEqualTo(0);

                MutantContext.Recording = true;
                var recorded = (MutantContext.IsActive(40), MutantContext.IsActive(41));

                await Assert.That(quiet).IsEqualTo((false, true));
                await Assert.That(recorded).IsEqualTo((false, true));
                await Assert.That(MutantContext.Coverage[40]).IsEquivalentTo(new[] { "A" });
                await Assert.That(MutantContext.Coverage[41]).IsEquivalentTo(new[] { "A" });
            }
            finally
            {
                MutantContext.ActiveId = 0;
            }
        });

    /// <summary>The active mutant's reach resolves the test of every hit, up to the cap, and every hit ticks.</summary>
    [Test]
    public async Task The_active_mutants_reach_resolves_every_hit_up_to_the_cap() =>
        await Reaching(async host =>
        {
            MutantContext.BeginReach(perTest: true);
            var ticks = MutantContext.MutantTicks;
            host.Current = "A";
            MutantContext.IsActive(7);
            host.Current = "B";
            for (var i = 0; i < MutantContext.ReachHitCap; i++)
            {
                MutantContext.IsActive(7);
            }
            host.Current = "C";
            MutantContext.IsActive(7);

            await Assert.That(host.Resolved).IsEqualTo(MutantContext.ReachHitCap);
            await Assert.That(MutantContext.ReachCapped).IsTrue();
            await Assert.That(MutantContext.ReachedTests()).IsEquivalentTo(new[] { "A", "B" });
            await Assert.That(MutantContext.MutantTicks - ticks).IsEqualTo(MutantContext.ReachHitCap + 2);

            MutantContext.BeginReach(perTest: true);
            MutantContext.IsActive(7);
            await Assert.That(MutantContext.ReachCapped).IsFalse();
            await Assert.That(MutantContext.ReachedTests()).IsEquivalentTo(new[] { "C" });
        });

    private static async Task Reaching(Func<Host, Task> body)
    {
        var original = MutantContext.CurrentTestResolver;
        var host = new Host();
        MutantContext.ClearCoverage();
        MutantContext.CurrentTestResolver = host.Resolve;
        MutantContext.ActiveId = 7;
        try
        {
            await body(host);
        }
        finally
        {
            MutantContext.ActiveId = 0;
            MutantContext.BeginReach(perTest: false);
            MutantContext.CurrentTestResolver = original;
            MutantContext.ClearCoverage();
        }
    }

    // Past the memo's range: marked without the per-mutant memo.
    private const int Huge = 300_000;

    /// <summary>A hit on a running type initializer's flow (csc-mutato brackets each static initializer and static
    /// constructor of the target), on its own thread or in work it waits for, marks the mutant
    /// <see cref="MutantContext.TypeInit"/> beside its tests, on either path to the map, even when the pair was already
    /// recorded. A thread off that flow isn't marked, nor work that runs after the initializer, nor a mutant hit only
    /// outside, and a clear drops the marks with the coverage.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_hit_under_a_type_initializer_marks_its_mutant(bool boundaries) =>
        await Recording(async host =>
        {
            void Enter(string test)
            {
                if (boundaries)
                {
                    host.Enter(test);
                }
                else
                {
                    host.Current = test;
                }
            }

            Enter("A");
            MutantContext.Hit(31);
            using var gate = new ManualResetEventSlim();
            Task? late = null;
            var built = MutantContext.RunTypeInit(() =>
            {
                MutantContext.Hit(30);
                MutantContext.Hit(31);
                MutantContext.Hit(Huge);
                MutantContext.Hit(Huge);
                // Work the initializer waits for runs on its flow.
                Task.Run(() => MutantContext.Hit(35)).Wait();
                // A thread that doesn't carry its flow, and work still running after it, aren't marked.
                Thread other;
                using (ExecutionContext.SuppressFlow())
                {
                    other = new Thread(() => MutantContext.Hit(33));
                    other.Start();
                }
                other.Join();
                late = Task.Run(() =>
                {
                    gate.Wait();
                    MutantContext.Hit(36);
                });
                return 1;
            });
            await Assert.That(built).IsEqualTo(1);
            gate.Set();
            await late!;
            Enter("B");
            MutantContext.Hit(30);
            MutantContext.Hit(32);
            MutantContext.EnterTypeInit();
            try
            {
                MutantContext.Hit(34);
            }
            finally
            {
                MutantContext.ExitTypeInit();
            }

            var coverage = MutantContext.Coverage;
            await Assert.That(coverage[30]).IsEquivalentTo(new[] { "A", "B", MutantContext.TypeInit });
            await Assert.That(coverage[31]).IsEquivalentTo(new[] { "A", MutantContext.TypeInit });
            await Assert.That(coverage[32]).IsEquivalentTo(new[] { "B" });
            await Assert.That(coverage[33]).IsEquivalentTo(new[] { "A" });
            await Assert.That(coverage[35]).IsEquivalentTo(new[] { "A", MutantContext.TypeInit });
            await Assert.That(coverage[36]).IsEquivalentTo(new[] { "A" });
            await Assert.That(coverage[34]).IsEquivalentTo(new[] { "B", MutantContext.TypeInit });
            await Assert.That(coverage[Huge]).IsEquivalentTo(new[] { "A", MutantContext.TypeInit });

            MutantContext.ClearCoverage();
            Enter("C");
            MutantContext.Hit(30);
            await Assert.That(MutantContext.Coverage[30]).IsEquivalentTo(new[] { "C" });
        });

    // Between seeing no initializer and turning the fast path on, one could start, and its hits would skip their mark.
    [Test]
    public async Task A_test_boundary_waits_for_a_type_initializer_that_is_starting() =>
        await Recording(async host =>
        {
            host.Enter("A");
            var cells = (Dictionary<string, object>)AppDomain.CurrentDomain.GetData("Mutato.MutantState.v2")!;
            var held = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var starting = Task.Run(() =>
            {
                lock (cells["Gate"])
                {
                    held.Set();
                    release.Wait();
                }
            });
            held.Wait();
            var boundary = new Thread(() => host.Enter("B")) { IsBackground = true };
            boundary.Start();
            try
            {
                SpinWait.SpinUntil(() => boundary.Join(0) || Blocked(boundary), TimeSpan.FromSeconds(10));
                await Assert.That(Blocked(boundary)).IsTrue();
            }
            finally
            {
                release.Set();
                await starting;
                boundary.Join();
            }

            static bool Blocked(Thread thread) => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;
        });

    [Test]
    public async Task Single_test_fast_path_skips_resolver_until_parallel_or_boundary() =>
        await Recording(async host =>
        {
            host.Current = "A";
            MutantContext.SetSingleTest("A");
            try
            {
                for (var i = 0; i < 500; i++)
                {
                    MutantContext.IsActive(11);
                }

                await Assert.That(host.Resolved).IsEqualTo(1);

                // Entering a type initializer disables the fast memo so TypeInit is still recorded.
                MutantContext.EnterTypeInit();
                try
                {
                    MutantContext.IsActive(11);
                }
                finally
                {
                    MutantContext.ExitTypeInit();
                }

                // Leaving single-test mode disables the fast memo so concurrent test changes are seen.
                MutantContext.SetSingleTest(null);
                host.Current = "B";
                MutantContext.IsActive(11);

                await Assert.That(MutantContext.Coverage[11]).IsEquivalentTo(new[]
                {
                    "A",
                    "B",
                    MutantContext.TypeInit
                });
            }
            finally
            {
                MutantContext.SetSingleTest(null);
            }
        });

    [Test]
    public async Task AsyncFlow_memoizes_per_execution_context_across_concurrent_tests() =>
        await Recording(async host =>
        {
            var flow = new AsyncLocal<string?>();
            MutantContext.CurrentTestResolver = () =>
            {
                Interlocked.Increment(ref host.Resolved);
                return flow.Value;
            };
            MutantContext.AsyncFlow = true;
            try
            {
                using var bothStarted = new Barrier(2);
                var t1 = Task.Run(() =>
                {
                    flow.Value = "T1";
                    bothStarted.SignalAndWait();
                    for (var i = 0; i < 1000; i++)
                    {
                        MutantContext.Hit(21);
                    }
                });
                var t2 = Task.Run(() =>
                {
                    flow.Value = "T2";
                    bothStarted.SignalAndWait();
                    for (var i = 0; i < 1000; i++)
                    {
                        MutantContext.Hit(21);
                    }
                });
                await Task.WhenAll(t1, t2);

                await Assert.That(MutantContext.Coverage[21]).IsEquivalentTo(new[] { "T1", "T2" });
                // Each concurrent ExecutionContext resolved once instead of 1000 times.
                await Assert.That(host.Resolved).IsLessThanOrEqualTo(4);
            }
            finally
            {
                MutantContext.AsyncFlow = false;
            }
        });

    // A hit off every test's flow, and one from work an earlier test left running, which still resolves to that test.
    [Test]
    [Arguments(null, "*")]
    [Arguments("Earlier", "Earlier")]
    public async Task Single_test_hit_from_elsewhere_does_not_hide_running_test_attribution(
        string? from,
        string credited) =>
        await Recording(async host =>
        {
            MutantContext.AsyncFlow = true;
            MutantContext.SetSingleTest("A");
            try
            {
                host.Current = from;
                MutantContext.IsActive(31);

                // The running test's own hit on the same mutant must still record its id.
                host.Current = "A";
                MutantContext.IsActive(31);
                MutantContext.IsActive(31);

                await Assert.That(MutantContext.Coverage[31]).IsEquivalentTo(new[] { credited, "A" });
                await Assert.That(host.Resolved).IsEqualTo(2);
            }
            finally
            {
                MutantContext.SetSingleTest(null);
                MutantContext.AsyncFlow = false;
            }
        });

    // A loop an earlier test left running would otherwise hold up the running test's own hits.
    [Test]
    public async Task Leftover_work_takes_the_lock_once_per_mutant() =>
        await Recording(async host =>
        {
            MutantContext.AsyncFlow = true;
            MutantContext.SetSingleTest("A");
            try
            {
                host.Current = "Earlier";
                var cells = (Dictionary<string, object>)AppDomain.CurrentDomain.GetData("Mutato.MutantState.v2")!;
                using var recorded = new ManualResetEventSlim();
                using var held = new ManualResetEventSlim();
                var leftover = new Thread(() =>
                {
                    MutantContext.IsActive(32);
                    recorded.Set();
                    held.Wait();
                    MutantContext.IsActive(32);
                })
                { IsBackground = true };
                leftover.Start();
                recorded.Wait();
                bool finished;
                lock (cells["Gate"])
                {
                    held.Set();
                    finished = leftover.Join(TimeSpan.FromSeconds(5));
                }

                leftover.Join();
                await Assert.That(finished).IsTrue();
                await Assert.That(MutantContext.Coverage[32]).IsEquivalentTo(new[] { "Earlier" });
            }
            finally
            {
                MutantContext.SetSingleTest(null);
                MutantContext.AsyncFlow = false;
            }
        });
}
