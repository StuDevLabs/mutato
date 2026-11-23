using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The coverage pass's per-hit cost (#562). A schema in a hot loop calls <see cref="MutantContext.Hit"/>
/// millions of times per test, so once a (mutant, test) pair is recorded the next hit must cost next
/// to nothing. A host whose test id is the same on every thread (VSTest runs one test at a time and
/// keeps its id in a static) says so at each test boundary, and a hit then skips resolving the test
/// at all. NotInParallel: these drive the real MutantContext process-global state cells.
/// </summary>
[NotInParallel]
public class HitMemoTests
{
    private string? current;
    private int resolved;

    private string? Resolve()
    {
        resolved++;
        return current;
    }

    private async Task Recording(Func<Task> body)
    {
        var original = MutantContext.CurrentTestResolver;
        MutantContext.ClearCoverage();
        MutantContext.CurrentTestResolver = Resolve;
        MutantContext.Recording = true;
        try
        {
            await body();
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.CurrentTestResolver = original;
            MutantContext.ClearCoverage();
        }
    }

    private void Enter(string? test)
    {
        current = test;
        MutantContext.TestChanged();
    }

    [Test]
    public async Task A_host_that_signals_test_boundaries_resolves_each_mutant_once_per_test() =>
        await Recording(async () =>
        {
            Enter("A");
            for (var i = 0; i < 1000; i++)
            {
                MutantContext.Hit(7);
                MutantContext.Hit(8);
            }

            await Assert.That(resolved).IsEqualTo(2);

            Enter("B");
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            Enter(null);
            MutantContext.Hit(7);

            await Assert.That(resolved).IsEqualTo(4);
            var coverage = MutantContext.Coverage;
            await Assert.That(coverage[7]).IsEquivalentTo(new[] { "A", "B", "*" });
            await Assert.That(coverage[8]).IsEquivalentTo(new[] { "A" });
        });

    [Test]
    public async Task A_test_that_runs_again_after_a_boundary_is_recorded_again_after_a_clear() =>
        await Recording(async () =>
        {
            Enter("A");
            MutantContext.Hit(7);
            MutantContext.ClearCoverage();
            Enter("A");
            MutantContext.Hit(7);

            await Assert.That(MutantContext.Coverage[7]).IsEquivalentTo(new[] { "A" });
        });

    /// <summary>A host that never signals a boundary (TUnit, xUnit v3, MTP: the test id lives on the
    /// test's async flow) keeps resolving per hit, so a change of test with no signal is still seen.
    /// A clear drops a host's earlier signals, so the next pass starts in that mode too.</summary>
    [Test]
    public async Task Without_boundary_signals_every_hit_is_attributed_where_it_runs() =>
        await Recording(async () =>
        {
            Enter("A");
            MutantContext.ClearCoverage();
            current = "A";
            MutantContext.Hit(7);
            current = "B";
            MutantContext.Hit(7);

            await Assert.That(MutantContext.Coverage[7]).IsEquivalentTo(new[] { "A", "B" });
        });

    /// <summary>Ids the memo doesn't hold still record, through the lock.</summary>
    [Test]
    public async Task A_mutant_id_past_the_memo_still_records() =>
        await Recording(async () =>
        {
            Enter("A");
            MutantContext.Hit(1 << 20);
            MutantContext.Hit(1 << 20);
            Enter("B");
            MutantContext.Hit(1 << 20);

            await Assert.That(MutantContext.Coverage[1 << 20]).IsEquivalentTo(new[] { "A", "B" });
        });

    [Test]
    public async Task The_vstest_host_signals_each_test_boundary() =>
        await Recording(async () =>
        {
            // VSTest's own resolver, counted: the static uid RecordStart/RecordEnd bracket.
            Func<string?> vstest = VsTestWorker.CurrentUidResolver;
            MutantContext.CurrentTestResolver = () =>
            {
                resolved++;
                return vstest();
            };
            var handle = new RunHandle(new RunSink(), quiet: true);
            var a = new TestCase("N.T.A", new Uri("executor://x"), "t.dll");
            var b = new TestCase("N.T.B", new Uri("executor://x"), "t.dll");

            handle.RecordStart(a);
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            handle.RecordEnd(a, TestOutcome.Passed);
            handle.RecordStart(b);
            MutantContext.Hit(7);
            MutantContext.Hit(7);
            handle.RecordEnd(b, TestOutcome.Passed);

            await Assert.That(resolved).IsEqualTo(2);
            await Assert.That(MutantContext.Coverage[7])
                .IsEquivalentTo(new[] { VsTestWorker.Uid(a), VsTestWorker.Uid(b) });
        });
}
