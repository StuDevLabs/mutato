using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// Host-fidelity fixtures: the warm in-process runners and the cold subprocess must
/// behave exactly like `dotnet exec tests.dll` — runner config honored, execution
/// order preserved, theory cases counted once, native filter flags per framework.
/// These pin the ca4796f runner fixes (xunit.runner.json / Find+Run ordering /
/// ColdFilterArgs).
/// </summary>
[NotInParallel("fixture:SerialSuite")]
public class SerialSuiteTests
{
    [Test]
    public async Task Serialized_suite_stays_green_under_the_warm_host()
    {
        // The suite fails under PARALLEL (gate) or REORDERED (chain) execution; the
        // parity run proves standalone AND warm-host baselines both honor
        // xunit.runner.json parallelizeTestCollections:false.
        var (mutate, _) = await Parity.Check("SerialSuite",
            "SerialSuite/SerialSuite.csproj",
            "SerialSuite.Tests/SerialSuite.Tests.csproj",
            baselineOnly: true);

        await Assert.That(await BaselineCount(mutate)).IsEqualTo(8);
    }

    /// <summary>The passing results the baseline reports: "(N tests)", or "(N tests, R passing results)" when a host
    /// runs a theory as one case with a result per row (#574), where R is the count.</summary>
    internal static async Task<int> BaselineCount(ProcResult mutate)
    {
        var m = Regex.Match(mutate.StdOut, @"baseline green \((\d+) tests(?:, (\d+) passing results)?\)");
        await Assert.That(m.Success).IsTrue().Because("no baseline-green count line in:\n" + mutate.StdOut);
        return int.Parse(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value);
    }
}

[NotInParallel("fixture:TheoryRows")]
public class TheoryRowsTests
{
    [Test]
    public async Task Theory_cases_count_once_and_their_uids_drive_the_warm_phase()
    {
        var (mutate, report) = await Parity.Check("TheoryRows",
            "TheoryRows/TheoryRows.csproj",
            "TheoryRows.Tests/TheoryRows.Tests.csproj",
            baselineOnly: false);

        // Exactly 15 inline + 10 member rows — a host that double-counts or splits
        // theory cases (the 1673/829 progress overshoot class) drifts off 25.
        await Assert.That(await SerialSuiteTests.BaselineCount(mutate)).IsEqualTo(25);

        // Theory-case uids must round-trip the worker protocol: the warm phase can
        // only kill through them here (every covering test is a theory row).
        var rows = report!;
        var killed = rows.Count(m => m.Status == "Killed");
        await Assert
            .That(killed >= 4)
            .IsTrue()
            .Because($"expected >= 4 mutants killed via theory-row uids, got {killed}:\n" + string.Join("\n", rows));
    }
}

[NotInParallel("fixture:ColdCctor")]
public class ColdCctorTests
{
    [Test]
    [Arguments("--test-class", "ColdCctor.Tests.ConfigTests", null)]
    // #548: the same scope spelled as an exclusion, on the in-process host (cold runs through mutato's cold
    // worker) and on the MTP host (the exact class list, warm and on a bare cold exec).
    [Arguments("--exclude-test-class", "OtherTests", null)]
    [Arguments("--exclude-test-class", "*Other*", "mtp")]
    public async Task Scoped_cold_runs_use_the_native_class_filter(string flag, string value, string? host)
    {
        // No parity helper here: the fixture carries an always-red tripwire test that
        // only a correctly-scoped run excludes, so an unscoped standalone pass would
        // (by design) fail.
        Harness.CleanFixture("ColdCctor");
        var fx = Harness.Fixture("ColdCctor");
        var scratch = Harness.ScratchDir("cold-cctor");
        var report = Path.Combine(scratch, "report.json");

        string[] args =
        [
            "--project", Path.Combine(fx, "ColdCctor", "ColdCctor.csproj"),
            "--test-project", Path.Combine(fx, "ColdCctor.Tests", "ColdCctor.Tests.csproj"),
            flag, value,
            "--json", report,
            "--workers", "2",
        ];
        var r = Harness.Mutate("ColdCctor", host is null ? args : [.. args, "--host", host]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The scoped warm baseline must be green (the tripwire excluded there too), and counts only ConfigTests.
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(await SerialSuiteTests.BaselineCount(r)).IsEqualTo(2);
        // The Untouched survivor exists by design; a completed run still exits 0 (#394).
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        // Killed cold mutant: ConfigTests pins Threshold, and the cold run must
        // actually EXECUTE the scoped tests (a filter typo that runs nothing would
        // exit 0 and flip this to Survived).
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed");
        // Survivor cold mutant: a wrong filter flag makes the runner exit non-zero
        // (option rejected) or run the red tripwire — either spuriously Kills this.
        await Assert.That(rows).Contains(m => m.Replacement == "2 - 3" && m.Status == "Survived");
    }

    /// <summary>
    /// #548: an excluded class is never discovered, so its theory data never runs. xUnit enumerates a theory's rows
    /// while it discovers it, and a row computed from the target reached it outside any test: its mutants were
    /// covered, sent cold, and scored by tests that never touch them.
    /// Revert check: discovering every class again (types: null) leaves the data-only mutant Survived, covered outside
    /// any test, instead of NoCoverage. The selected classes are xUnit's own candidates, its public types: taking
    /// every type instead runs the internal HiddenTests and fails the baseline.
    /// </summary>
    [Test]
    public async Task An_excluded_theorys_data_never_runs_and_a_non_public_class_stays_out()
    {
        var root = Harness.CopyFixture("ColdCctor", "excluded-theory-data");
        File.WriteAllText(Path.Combine(root, "ColdCctor", "DataOnly.cs"), """
            namespace ColdCctor;

            // Reached only from DataTheoryTests' rows.
            public static class DataOnly
            {
                public static int Add(int a, int b) => a + b;
            }
            """);
        File.WriteAllText(Path.Combine(root, "ColdCctor.Tests", "DataTheoryTests.cs"), """
            using ColdCctor;

            namespace ColdCctor.Tests;

            public class DataTheoryTests
            {
                public static IEnumerable<object[]> Rows => [[DataOnly.Add(4, 3)]];

                [Theory]
                [MemberData(nameof(Rows))]
                public void Uses_the_row(int x) => Assert.Equal(7, x);
            }

            // xUnit's own discovery looks only in public types, so the suite's runner never runs this; a selection
            // must not either.
            internal class HiddenTests
            {
                [Fact]
                public void Hidden_must_never_run() => Assert.Fail("a selection discovered a non-public class");
            }
            """);
        // Rows are enumerated at discovery only when theories are pre-enumerated: the 4.x driver's default, a setting
        // on 3.x.
        File.WriteAllText(
            Path.Combine(root, "ColdCctor.Tests", "xunit.runner.json"),
            """{ "preEnumerateTheories": true }""");
        var csproj = Path.Combine(root, "ColdCctor.Tests", "ColdCctor.Tests.csproj");
        File.WriteAllText(csproj, File.ReadAllText(
            csproj).Replace("</Project>", """
              <ItemGroup>
                <Content Include="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """));
        var report = Path.Combine(Harness.ScratchDir("excluded-theory-data-out"), "report.json");
        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "ColdCctor", "ColdCctor.csproj"),
            "--test-project", Path.Combine(root, "ColdCctor.Tests", "ColdCctor.Tests.csproj"),
            "--exclude-test-class", "OtherTests,DataTheoryTests",
            "--json", report,
            "--workers", "2",
            "--no-history");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(await SerialSuiteTests.BaselineCount(r)).IsEqualTo(2);
        var dataOnly = Harness.ParseReport(report).Where(m => m.Replacement == "a - b").ToList();
        await Assert.That(dataOnly.Count).IsEqualTo(1).Because(r.Merged);
        await Assert.That(dataOnly[0].Status).IsEqualTo("NoCoverage").Because(r.Merged);
    }
}

/// <summary>
/// #763: a test class's static theory data is built once, while the host discovers the suite, before any mutant is
/// active. A mutant in the code that builds it is invisible to every warm read and to a fresh worker's re-read, which
/// discovers first too; only a cold run, which discovers with the mutant active, sees it. Each in-process host records
/// what discovery reaches under "*", the process sentinel, so the mutant owes that cold run.
/// Revert check: discovering outside the recording (the VSTest host and the xUnit 3.x host before #763) scores the
/// data-built mutant Survived: its one named test runs it but checks nothing.
/// </summary>
public class DiscoveryDataTests
{
    [Test]
    [Arguments("VsTestOnly", "vstest", "using Xunit;")]
    [Arguments("ColdCctor", "xunit", "")]
    public async Task A_mutant_in_static_theory_data_built_at_discovery_is_killed_cold(
        string fixture, string host, string usings)
    {
        var root = Harness.CopyFixture(fixture, $"discovery-data-{host}");
        const string span = """
            namespace Fixture;

            public static class Span
            {
                public static string Describe(int lo, int hi)
                {
                    var wide = false;
                    if (hi - lo > 10)
                    {
                        wide = true; // the mutant under test: true -> false
                    }

                    return wide ? "wide" : "narrow";
                }
            }
            """;
        File.WriteAllText(Path.Combine(root, fixture, "Span.cs"), span);
        File.WriteAllText(Path.Combine(root, $"{fixture}.Tests", "SpanTests.cs"), usings + """

            using Fixture;

            namespace Fixture.Tests;

            public class SpanTests
            {
                // Built in the class's static constructor, which discovery runs to enumerate the rows.
                public static readonly TheoryData<int, int, string> Spans = new()
                {
                    { 0, 20, Span.Describe(0, 20) },
                };

                [Theory]
                [MemberData(nameof(Spans))]
                public void Wide_spans_are_wide(int lo, int hi, string described)
                {
                    Assert.Equal("wide", described);
                    Assert.True(hi - lo > 10);
                }

                // Runs the mutant without checking what it returns, so it has a named covering test that passes.
                [Fact]
                public void Describes_any_span() => Assert.NotNull(Span.Describe(lo: 0, hi: 20));
            }
            """);
        if (host == "xunit")
        {
            // xUnit 2 pre-enumerates theory rows at discovery by default; 3.x does when asked.
            File.WriteAllText(
                Path.Combine(root, $"{fixture}.Tests", "xunit.runner.json"),
                """{ "preEnumerateTheories": true }""");
            var csproj = Path.Combine(root, $"{fixture}.Tests", $"{fixture}.Tests.csproj");
            File.WriteAllText(csproj, File.ReadAllText(
                csproj).Replace("</Project>", """
                  <ItemGroup>
                    <Content Include="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />
                  </ItemGroup>
                </Project>
                """));
        }

        var report = Path.Combine(Harness.ScratchDir($"discovery-data-{host}-out"), "report.json");
        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, fixture, $"{fixture}.csproj"),
            "--test-project", Path.Combine(root, $"{fixture}.Tests", $"{fixture}.Tests.csproj"),
            "--test-class", "Fixture.Tests.SpanTests",
            "--host", host,
            "--json", report,
            "--workers", "2",
            "--no-history");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        var line = span.Split('\n').ToList().FindIndex(l => l.Contains("wide = true;")) + 1;
        var mutant = Harness.ParseReport(report).Where(m => m.File == "Span.cs" && m.Line == line).ToList();
        await Assert.That(mutant.Count).IsEqualTo(1).Because(r.Merged);
        await Assert.That(mutant[0].Status).IsEqualTo("Killed").Because(r.Merged);
    }
}
