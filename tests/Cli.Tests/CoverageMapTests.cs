using System.Globalization;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The coverage pass's file artifacts, parsed and partitioned in-process. Pins the sidecar tolerance (a missing
/// .time/.budget file or a malformed row must not lose the run) and the partition rule
/// (empty-uid rows and absent ids both score NoCoverage right at the split).
/// </summary>
public class CoverageMapTests
{
    private static string Temp(params string[] lines)
    {
        var f = Path.GetTempFileName();
        File.WriteAllLines(f, lines);
        return f;
    }

    [Test]
    public async Task Load_parses_coverage_rows_and_drops_empty_uids()
    {
        // Row 2's trailing tab produces an empty uid — recorded as covered-by-nothing,
        // which the partition below treats as NoCoverage.
        var cov = Temp("1\tTestA\tTestB", "2\t");
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.Map[1]).IsEquivalentTo(new[] { "TestA", "TestB" });
            await Assert.That(data.Map[2]).IsEmpty();
            await Assert.That(data.CaseMs).IsEmpty();
            await Assert.That(data.CaseEnvelope).IsEmpty();
        }
        finally
        {
            File.Delete(cov);
        }
    }

    /// <summary>A coverage pass that saw no test reach any mutant, which a green baseline must not score.
    /// A row with no uid is a mutant recorded by nothing; "*" (code run outside any test) is still reached.</summary>
    [Test]
    [Arguments(new string[0], true)]
    [Arguments(new[] { "1\t", "2\t" }, true)]
    [Arguments(new[] { "1\t", "2\tTestA" }, false)]
    [Arguments(new[] { "1\t*" }, false)]
    public async Task Reached_nothing_only_when_no_row_names_a_test_or_the_sentinel(string[] rows, bool nothing)
    {
        var cov = Temp(rows);
        try
        {
            await Assert.That(CoverageMap.Load(cov).ReachedNothing).IsEqualTo(nothing);
        }
        finally
        {
            File.Delete(cov);
        }
    }

    [Test]
    public async Task Load_reads_sidecars_and_tolerates_malformed_rows()
    {
        var cov = Temp("1\tTestA");
        // One good row each, plus rows a crashed worker could leave behind: a missing
        // value column and a non-numeric value. Both are skipped, never thrown on.
        // The '.' is deliberate and culture-independent: the sidecars are an invariant
        // wire format, because the writer runs in the target's process (free to set
        // DefaultThreadCurrentCulture) and the reader in the CLI's.
        File.WriteAllLines(cov + ".time", ["TestA\t123.5", "broken-row", "TestB\tnot-a-number"]);
        File.WriteAllLines(cov + ".budget", ["TestA\t42", "TestB"]);
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.CaseMs).IsEquivalentTo(new Dictionary<string, double> { ["TestA"] = 123.5 });
            await Assert.That(data.CaseEnvelope).IsEquivalentTo(new Dictionary<string, double> { ["TestA"] = 42 });
        }
        finally
        {
            File.Delete(cov);
            File.Delete(cov + ".time");
            File.Delete(cov + ".budget");
        }
    }

    [Test]
    public async Task Sidecar_values_are_read_invariantly_whatever_the_ambient_culture()
    {
        // Under a ',' decimal culture, a current-culture parse reads '.' as a group
        // separator and silently returns 1235 — a 10x baseline, not an error.
        var cov = Temp("1\tTestA");
        File.WriteAllLines(cov + ".time", ["TestA\t123.5"]);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            await Assert.That(CoverageMap.Load(cov).CaseMs["TestA"]).IsEqualTo(123.5);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            File.Delete(cov);
            File.Delete(cov + ".time");
        }
    }

    [Test]
    public async Task Load_reads_display_names_and_unescapes_them()
    {
        var cov = Temp("1\tu1");
        // A name carries whatever its arguments do: the worker escapes tabs and line breaks.
        File.WriteAllLines(cov + ".names", ["u1\tAdd(\"a\\tb\")", "no-tab-row"]);
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.Names.NameOf("u1")).IsEqualTo("Add(\"a\tb\")");
            await Assert.That(data.Names.Resolve(RunHistory.NameHash("Add(\"a\tb\")"))).IsEquivalentTo(new[] { "u1" });
        }
        finally
        {
            File.Delete(cov);
            File.Delete(cov + ".names");
        }
    }

    [Test]
    public async Task Load_reads_the_class_each_test_belongs_to()
    {
        var cov = Temp("1\tu1");
        // Written by hosts that know a case's class: VSTest's ManagedType, xUnit v3's TestClassName.
        File.WriteAllLines(cov + ".classes", ["u1\tMarkdig.Tests.TestStress", "no-tab-row"]);
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.Classes["u1"]).IsEqualTo("Markdig.Tests.TestStress");
            await Assert.That(data.Classes.Count).IsEqualTo(1);
        }
        finally
        {
            File.Delete(cov);
            File.Delete(cov + ".classes");
        }
    }

    [Test]
    public async Task MarkCoverage_returns_covered_and_ledgers_the_rest_NoCoverage()
    {
        var warm = new List<Mutant> { Mut(1), Mut(2), Mut(3) };
        var covMap = new Dictionary<int, string[]>
        {
            [1] = ["TestA"],
            [2] = [], // present in the file but covered by nothing
                      // 3: never executed at all
        };
        var ledger = new VerdictLedger();
        var covered = CoverageMap.MarkCoverage(warm, covMap, ledger);
        await Assert.That(covered.Select(m => m.Id)).IsEquivalentTo(new[] { 1 });
        await Assert.That(ledger.StatusOf(2)).IsEqualTo(MutantStatus.NoCoverage);
        await Assert.That(ledger.StatusOf(3)).IsEqualTo(MutantStatus.NoCoverage);
        // The covered mutant got no verdict here — the sweep owns it from now on.
        await Assert.That(ledger.StatusOf(1)).IsEqualTo(MutantStatus.Pending);
    }

    /// <summary>The boundary that keeps cold confirmation: a mutant hit off its test's flow and also with
    /// no test running still owes a cold run, because only a cold run replays the "*" hit. Off-flow alone
    /// stays warm with a fresh-worker reread.</summary>
    [Test]
    public async Task A_mutant_hit_both_off_flow_and_outside_any_test_is_warm_first_not_off_flow()
    {
        var cov = Temp(
            "1\tTestA\t" + MutantContext.OffFlow,
            "2\tTestA\t" + MutantContext.OffFlow + "\t" + CoverageMap.Sentinel,
            "3\t" + CoverageMap.Sentinel,
            "4\tTestA");
        try
        {
            var data = CoverageMap.Load(cov);
            var (warmFirst, offFlow) = CoverageMap.RouteByAttribution([Mut(1), Mut(2), Mut(3), Mut(4)], data);
            await Assert.That(warmFirst.Select(m => m.Id)).IsEquivalentTo(new[] { 2, 3 });
            await Assert.That(offFlow.Select(m => m.Id)).IsEquivalentTo(new[] { 1 });
            await Assert.That(data.Map[2]).IsEquivalentTo(new[] { "TestA", CoverageMap.Sentinel });
        }
        finally
        {
            File.Delete(cov);
        }
    }

    [Test]
    public async Task An_off_flow_row_names_the_tests_that_reached_it_only_that_way()
    {
        var cov = Temp(
            "1\tTestA\tTestB\t" + MutantContext.OffFlow + "\t" + MutantContext.OffFlowOnly("TestB"),
            "2\tTestA\t" + MutantContext.OffFlow,
            "3\t~TestC");
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.Map[1]).IsEquivalentTo(new[] { "TestA", "TestB" });
            await Assert.That(data.OffFlow[1]).IsEquivalentTo(new[] { "TestB" });
            await Assert.That(data.OffFlow[2]).IsEmpty();
            // A uid that only looks like a mark.
            await Assert.That(data.Map[3]).IsEquivalentTo(new[] { "~TestC" });
            await Assert.That(data.OffFlow.Keys).IsEquivalentTo(new[] { 1, 2 });
        }
        finally
        {
            File.Delete(cov);
        }
    }

    /// <summary>A mutant the coverage pass saw run under a type initializer is credited only to the test that
    /// triggered it, while every later test reads the value that code cached. It runs warm first on its named tests, and
    /// a survivor goes on to a cold full-suite run. One the first-touch scan found is that scan's to decide.</summary>
    [Test]
    public async Task A_mutant_hit_under_a_type_initializer_is_warm_first_unless_first_touch_only()
    {
        var cov = Temp(
            "1\tTestA\t" + MutantContext.TypeInit,
            "2\tTestA\t" + MutantContext.TypeInit,
            "3\tTestA\t" + MutantContext.OffFlow + "\t" + MutantContext.TypeInit,
            "4\tTestA");
        try
        {
            var data = CoverageMap.Load(cov);
            await Assert.That(data.TypeInit).IsEquivalentTo(new[] { 1, 2, 3 });
            await Assert.That(data.Map[1]).IsEquivalentTo(new[] { "TestA" });
            await Assert.That(data.Map[3]).IsEquivalentTo(new[] { "TestA" });
            var (warmFirst, offFlow) = CoverageMap.RouteByAttribution([Mut(1), Mut(2), Mut(3), Mut(4)], data,
                firstTouch: new HashSet<int> { 2 });
            await Assert.That(warmFirst.Select(m => m.Id)).IsEquivalentTo(new[] { 1, 3 });
            await Assert.That(offFlow).IsEmpty();
        }
        finally
        {
            File.Delete(cov);
        }
    }

    private static Mutant Mut(int id) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Arithmetic",
        Symbol = "+ -> -",
    };
}
