using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The in-process VSTest adapter host. VSTest-only
/// suites — xUnit v2 here — are mutated through the LAST-RESORT vstest host, auto-selected
/// only when neither an MTP shim nor xUnit v3's native runner can bind. Pins: host routing,
/// a green baseline, exact warm verdicts (kill + covered-survivor), theory-row handling,
/// --test-class scoping (tripwire), and BOTH cold verdicts — the cold path must run through
/// the host's one-shot worker, because a VSTest app's auto-generated Main is empty
/// (`dotnet exec tests.dll` exits 0, which would score every cold mutant Survived). That worker
/// stops at the first failure (<see cref="ColdKillStopsAtFirstFailure"/>).
/// </summary>
public class VsTestHostTests
{
    [Test, NotInParallel("fixture:VsTestOnly")]
    [Arguments("--test-class", "VsTestOnly.Tests.CalcTests")]
    [Arguments("--exclude-test-class", "VsTestOnly.Tests.OtherTests")] // the same scope as an exclusion
    public async Task Xunit_v2_suite_runs_through_the_vstest_host_with_exact_verdicts(string flag, string value)
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var scratch = Harness.ScratchDir("vstest-host");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate("VsTestOnly",
            ColdTraceEnv(traceFile),
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--test-project", Path.Combine(fx, "VsTestOnly.Tests", "VsTestOnly.Tests.csproj"),
            flag, value,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // Survivors exist by design and still exit 0; 1 would be an engine error or a red baseline
        // (e.g. the Tripwire leaking past the --test-class scope).
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest");
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // warm kill: Adds + both theory rows
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // warm covered-survivor: pinned only at 0
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — via the one-shot worker
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Survived"); // cold survivor: scope never inits Untouched
        await ColdKillStopsAtFirstFailure(report, traceFile, r.Merged);
    }

    /// <summary>A trace to read the cold attempts from, with the cold probe off so the .cctor mutant reaches one.</summary>
    private static Dictionary<string, string> ColdTraceEnv(string traceFile) =>
        new() { ["MUTATO_TRACE"] = traceFile, ["MUTATO_COLD_PROBE"] = "0" };

    /// <summary>The cold one-shot for "10 - 5" exits at its first failure: two tests fail under it, and a run to the
    /// end of the suite fails both. This is the assertion that reverts if VSTest's cold path stops bailing.</summary>
    private static async Task ColdKillStopsAtFirstFailure(string report, string traceFile, string merged)
    {
        var id = Harness.ReportMutantNodes(report).Single(m => (string?)m["replacement"] == "10 - 5")["id"]!.ToString();
        var attempts = RunTraceTests.Trace.Read(traceFile)
            .Spans("mutato.cold.attempt")
            .Where(a => a["id"]?.ToString() == id)
            .ToList();
        await Assert.That(attempts).IsNotEmpty().Because(merged);
        foreach (var attempt in attempts)
        {
            await Assert.That((string?)attempt["exit_reason"]).IsEqualTo("test-failed").Because(attempt.ToJsonString());
            await Assert.That((int?)attempt["tests_failed"]).IsEqualTo(1).Because(attempt.ToJsonString());
        }
    }

    [Test, NotInParallel("fixture:NUnitVsTest")]
    public async Task NUnit_suite_routes_to_the_vstest_host_despite_the_stray_MTP_marker()
    {
        // NUnit3TestAdapter 5.x deploys Microsoft.Testing.Platform.dll (its VSTestBridge)
        // beside the tests even in VSTest mode, but no shim FrameworkShim can bind — the MTP
        // marker alone must NOT route to the MTP host (the worker would die at startup).
        // Also covers the NUnit adapter shape: separate discoverer/executor classes. NUnit 3.14+ defaults to
        // the in-process NUnit host (NUnitHostTests), so this asks for the adapter by name.
        await NUnitSuiteRunsWithExactVerdicts("NUnitVsTest", "vstest");
    }

    [Test, NotInParallel("fixture:NUnit3VsTest")]
    public async Task NUnit_3_suite_gets_a_green_baseline_and_exact_verdicts()
    {
        // NUnit 3's InternalTrace.Initialize latches a static Initialized flag but creates no
        // writer when tracing is off, so a second FrameworkController in the process throws an NRE
        // on that null writer. testhost loads the framework once per process; this host loads it
        // for discovery and again for every run (the baseline, each mutant, the cold one-shot).
        await NUnitSuiteRunsWithExactVerdicts("NUnit3VsTest", "vstest");
    }

    [Test, NotInParallel("fixture:MixedAdapterVsTest")]
    public async Task Each_case_of_a_two_adapter_suite_runs_on_its_own_adapter()
    {
        // A suite with MSTest 1.1.18 and NUnit3TestAdapter beside it. NUnit stamps its cases
        // executor://NUnit3TestExecutor, which System.Uri prints as executor://nunit3testexecutor/; a lookup that
        // misses sends every NUnit case to MSTest, whose 1.x executor throws on it and crashes the coverage pass.
        const string fixture = "MixedAdapterVsTest";
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var report = Path.Combine(Harness.ScratchDir("mixed-adapter-vstest"), "report.json");

        var r = Harness.Mutate(fixture,
            "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
            "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0, got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest");
        await Assert.That(r.StdOut).Contains("MSTest.TestAdapter.dll");
        await Assert.That(r.StdOut).Contains("NUnit3.TestAdapter.dll");
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // only the NUnit test reaches Add
        await Assert.That(StatusOf("n - n")).IsEqualTo("Killed"); // only the MSTest test reaches Twice
    }

    [Test, NotInParallel("fixture:NUnitStderrVsTest")]
    public async Task NUnit_3_13_suite_that_writes_to_stderr_survives_the_coverage_pass()
    {
        // NUnit before 3.14 routes to this host. While a test runs, NUnit has swapped Console.Error for its
        // capturing writer; the adapter forwards each captured line back as a Warning message, and a host that
        // echoes that to Console.Error at call time hands it straight back to NUnit, which raises it again: a
        // stack overflow, or, as here, each round carrying every earlier round's prefix until the worker balloons.
        const string fixture = "NUnitStderrVsTest";
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var scratch = Harness.ScratchDir("nunit-stderr-vstest");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate(fixture,
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
            "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0, got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest"); // auto-selected: NUnit 3.13 is below the native floor
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived");

        // The assertion that reverts: a two-test suite's coverage worker stays well under the echo's 2.3 GB.
        var config = RunTraceTests.Trace.Read(traceFile).Points("run.config").Single();
        await Assert
            .That((long)config["coverage_worker_peak_bytes"]!)
            .IsLessThan(1L << 30)
            .Because(config.ToJsonString());
    }

    [Test, NotInParallel("fixture:NUnitOldAdapter")]
    public async Task NUnit_adapter_3_10_credits_each_test_its_own_coverage()
    {
        // NUnit3TestAdapter before 3.15 ignores CollectDataForEachTestSeparately and reports test start and end
        // through NUnit's asynchronous event pump unless the run settings name an in-process data collector. Its hits
        // then land on the test before it, and a mutant's covering tests are ones that never call it. The verdicts
        // alone don't show it: a covering test that never reaches the mutant sends it to a cold full-suite run, which
        // kills it anyway.
        const string fixture = "NUnitOldAdapter";
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var scratch = Harness.ScratchDir("nunit-old-adapter");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate(fixture,
            "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
            "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0, got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest"); // NUnit 3.10 is below the native host's floor
        await Assert.That(r.StdOut).Contains("baseline green");

        var names = JsonNode.Parse(File.ReadAllText(report))!["testFiles"]!.AsObject()
            .SelectMany(f => f.Value!["tests"]!.AsArray())
            .ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!["name"]!.GetValue<string>());
        var nodes = Harness.ReportMutantNodes(report);
        var rows = string.Join("\n", nodes.Select(n => n.ToJsonString()));
        foreach (var (method, test) in new[] { ("Add", "B_adds"), ("Triple", "C_triples"), ("Square", "D_squares") })
        {
            var mutants = nodes.Where(n => n["location"]!["start"]!["line"]!.GetValue<int>() == LineOf(fx, method))
                .ToList();
            await Assert.That(mutants).IsNotEmpty().Because(rows);
            foreach (var m in mutants)
            {
                var covered = (m["coveredBy"]?.AsArray() ?? [])
                    .Select(t => names.GetValueOrDefault(t!.GetValue<string>(), t!.GetValue<string>()))
                    .ToList();
                // The assertion that reverts: without the collector it names the test before, or none.
                await Assert.That(covered).IsEquivalentTo([$"NUnitOldAdapter.Tests.CalcTests.{test}"])
                    .Because(method + ": " + m.ToJsonString() + "\n" + r.Merged);
                await Assert.That(m["status"]!.GetValue<string>()).IsEqualTo("Killed").Because(m.ToJsonString());
            }
        }

        static int LineOf(string fx, string method) => Array.FindIndex(
            File.ReadAllLines(Path.Combine(fx, "NUnitOldAdapter", "Calc.cs")),
            l => l.Contains($"public static int {method}(", StringComparison.Ordinal)) + 1;
    }

    /// <summary>The NUnit fixtures' forced verdicts on <paramref name="host"/>: the VSTest adapter host here, and
    /// the in-process NUnit host it defaults to (NUnitHostTests, null = auto-selection).</summary>
    internal static async Task NUnitSuiteRunsWithExactVerdicts(string fixture, string? host)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var scratch = Harness.ScratchDir(fixture.ToLowerInvariant() + "-" + (host ?? "auto") + "-host");
        var report = Path.Combine(scratch, "report.json");

        string[] args = [
            "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
            "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
            "--json", report,
            "--workers", "2",
            .. host is null ? Array.Empty<string>() : ["--host", host]];
        var r = Harness.Mutate(fixture, args);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        if (host == "vstest")
        {
            await Assert.That(r.StdOut).Contains("host: vstest");
            await Assert.That(r.StdOut).Contains("NUnit3.TestAdapter.dll");
        }
        else
        {
            await Assert.That(r.StdOut).Contains("host: nunit");
        }
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // warm kill: Adds + both TestCase rows
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // warm covered-survivor: pinned only at 0
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — NUnit one-shot
        // Coverage attribution: Triple is reached by ONE test. NUnit runs test bodies on its own
        // thread and, unless told otherwise, reports start/end through an asynchronous event pump,
        // so the "current test" cell lagged the code actually running and Triple's coverage was
        // credited to another test — whose rerun never calls Triple, so the mutant Survived.
        await Assert.That(StatusOf("n / 3")).IsEqualTo("Killed");
        // Offset's other covering tests run it, then end Ignored and Inconclusive, in the baseline too.
        // They never pass, but they ran: a survivor, not an under-run scored Killed.
        await Assert.That(StatusOf("n - 7")).IsEqualTo("Survived");
    }

    [Test, NotInParallel("fixture:NUnitMtp")]
    public async Task NUnit_on_MTP_failing_test_is_a_fast_kill_not_a_watchdog_hang()
    {
        // NUnit3TestAdapter 6.x (the MTP-2.0 runner: EnableNUnitRunner + Exe). OnFirstFailure fires inside
        // RecordResult, on NUnit's test thread, and NUnit's ITestExecutor.Cancel() waits for the run it stops to wind
        // down. Called on that thread, it waits on itself and every kill degrades to a watchdog timeout, so Cancel()
        // runs off-thread. This pins the WARM kill (a failing test) as a FAST kill: exact verdicts, no hard-kill tail,
        // and a run that bails at its first failure instead of failing every covering test.
        Harness.CleanFixture("NUnitMtp");
        var fx = Harness.Fixture("NUnitMtp");
        var scratch = Harness.ScratchDir("nunit-mtp-host");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate("NUnitMtp",
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, "NUnitMtp", "NUnitMtp.csproj"),
            "--test-project", Path.Combine(fx, "NUnitMtp.Tests", "NUnitMtp.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--host", "vstest"); // the adapter's Cancel() is what this pins; NUnit defaults to its own host

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest");
        await Assert.That(r.StdOut).Contains("NUnit3.TestAdapter.dll");
        await Assert.That(r.StdOut).Contains("baseline green");

        // The mechanism: the failing-test kill must be a fast in-process fail, not a watchdog
        // timeout + respawn. Pre-fix this fixture reports a "hard-kill tail" (the warm kill hangs);
        // post-fix there is none. This is the assertion that reverts.
        await Assert.That(r.StdOut).DoesNotContain("hard-kill tail");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // warm kill via a FAILING test (the Cancel() path)
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // warm covered-survivor: pinned only at 0
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — NUnit one-shot

        // The bail: 103 tests cover Add and every one fails under "a - b". A run that can't cancel
        // NUnit fails all 103 (each on the poisoned deadline); one that cancels stops soon after the
        // first failure. Cancel() runs off NUnit's test thread, so how many more tests start before it
        // lands depends on how fast the runner is; the bound leaves a slow runner room and still sits far
        // below 103. This is the assertion that reverts.
        var addId = (string)Harness.ReportMutantNodes(report).Single(m => (string?)m["replacement"] == "a - b")["id"]!;
        var killRuns = RunTraceTests.Trace.Read(traceFile)
            .Spans("mutato.warm.run")
            .Where(s => s["id"]?.ToString() == addId && (int?)s["failed"] > 0)
            .ToList();
        await Assert.That(killRuns).IsNotEmpty().Because(r.Merged);
        await Assert.That(killRuns.Max(s => (int)s["failed"]!)).IsLessThanOrEqualTo(30);
    }

    /// <summary>The fixture's MSTest.Sdk, swapped for <paramref name="sdk"/> in a copy when one is given. The fixture
    /// takes every MSTest release; 4.3.3 never clears a stop left by an earlier run itself, so the native host must
    /// clear it by reflection there, or every run after the first stop would end before its first test.</summary>
    [Test, NotInParallel("fixture:MsTestMtpHost")]
    [Arguments("vstest", null)]
    [Arguments("mtp", null)]
    [Arguments("mtp", "4.3.3")]
    public async Task MSTest_on_MTP_can_use_either_host(string host, string? sdk)
    {
        string fx;
        if (sdk is null)
        {
            Harness.CleanFixture("MsTestMtpHost");
            fx = Harness.Fixture("MsTestMtpHost");
        }
        else
        {
            fx = Harness.CopyFixture("MsTestMtpHost", $"mstest-mtp-host-{host}-sdk-{sdk}");
            WithMSTestSdk(fx, sdk);
        }

        var scratch = Harness.ScratchDir($"mstest-mtp-host-{host}{(sdk is null ? "" : "-" + sdk)}");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.MutateIn(fx,
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, "MsTestMtpHost", "MsTestMtpHost.csproj"),
            "--test-project", Path.Combine(fx, "MsTestMtpHost.Tests", "MsTestMtpHost.Tests.csproj"),
            "--host", host,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains(host == "vstest" ? "host: vstest" : "host: mstest");
        if (host == "vstest")
        {
            await Assert.That(r.StdOut).Contains("MSTest.TestAdapter.dll");
        }
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // warm kill: Adds + both DataRow rows
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // warm covered-survivor: pinned only at 0
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — MSTest one-shot

        var mutants = Harness.ReportMutantNodes(report);
        var add = mutants.Single(m => (string?)m["replacement"] == "a - b");
        var testNames = JsonNode.Parse(File.ReadAllText(report))!["testFiles"]!.AsObject()
            .SelectMany(file => file.Value!["tests"]!.AsArray())
            .ToDictionary(test => (string)test!["id"]!, test => (string)test!["name"]!);

        string[] CoveringNames(JsonNode mutant) => mutant["coveredBy"]!.AsArray()
            .Select(id => testNames[(string)id!]).ToArray();

        var expectedAdd = new[]
        {
            "MsTestMtpHost.Tests.CalcTests.Adds",
            "MsTestMtpHost.Tests.CalcTests.Adds_rows (10,-4,6)",
            "MsTestMtpHost.Tests.CalcTests.Adds_rows (2,3,5)",
        }.Concat(Enumerable.Range(1, 30).Select(i => $"MsTestMtpHost.Tests.TailTests.Adds_one ({i})")).ToArray();
        await Assert.That(CoveringNames(add)).IsEquivalentTo(expectedAdd).Because(r.Merged);
        await Assert.That(CoveringNames(mutants.Single(m => (string?)m["replacement"] == "n - n")))
            .IsEquivalentTo(new[] { "MsTestMtpHost.Tests.CalcTests.Twice_zero" }).Because(r.Merged);

        var addId = (string)add["id"]!;
        var killRuns = RunTraceTests.Trace.Read(traceFile)
            .Spans("mutato.warm.run")
            .Where(s => s["id"]?.ToString() == addId && (int?)s["failed"] > 0)
            .ToList();
        await Assert.That(killRuns).IsNotEmpty().Because(r.Merged);
        // All 33 covering cases fail under "a - b". The bail stops the tail: VSTest through the executor's token,
        // native MSTest through the platform's graceful stop, which a later run in the same worker must not inherit.
        await Assert.That(killRuns.Max(s => (int)s["failed"]!)).IsLessThanOrEqualTo(5).Because(r.Merged);
        await Assert.That(killRuns).Contains(s => (bool?)s["replay_passed"] == true).Because(r.Merged);
    }

    private static void WithMSTestSdk(string root, string version)
    {
        var tests = Path.Combine(root, "MsTestMtpHost.Tests", "MsTestMtpHost.Tests.csproj");
        File.WriteAllText(tests,
            Regex.Replace(File.ReadAllText(tests), @"Sdk=""MSTest\.Sdk/[^""]+""", $"Sdk=\"MSTest.Sdk/{version}\""));
    }

    [Test, NotInParallel("fixture:MsTestMtpHost")]
    public async Task MSTest_on_older_MTP_requires_the_compatibility_host()
    {
        var root = Harness.CopyFixture("MsTestMtpHost", "mstest-before-blocking-consumer");
        var tests = Path.Combine(root, "MsTestMtpHost.Tests", "MsTestMtpHost.Tests.csproj");
        WithMSTestSdk(root, "4.0.0");
        string[] args =
        [
            "--project", Path.Combine(root, "MsTestMtpHost", "MsTestMtpHost.csproj"),
            "--test-project", tests, "--baseline-only",
        ];

        var fallback = Harness.MutateIn(root, args);
        await Assert.That(fallback.ExitCode).IsEqualTo(0).Because(fallback.Merged);
        await Assert.That(fallback.Merged).Contains("host: vstest").Because(fallback.Merged);
        await Assert.That(fallback.Merged).Contains("native runner settings are not applied").Because(fallback.Merged);
        await Assert.That(fallback.Merged).Contains("baseline green (35 tests)").Because(fallback.Merged);

        foreach (var host in new[] { "mstest", "mtp" })
        {
            var explicitNative = Harness.MutateIn(root, [.. args, "--host", host]);
            await Assert.That(explicitNative.ExitCode).IsNotEqualTo(0).Because(explicitNative.Merged);
            await Assert.That(explicitNative.Merged).Contains("Native MSTest requires MTP 2.3.1")
                .Because(explicitNative.Merged);
        }
    }

    [Test, NotInParallel("fixture:MsTestClassic")]
    public async Task Classic_MSTest_with_legacy_assembly_names_runs_through_the_vstest_host()
    {
        // Classic MSTest on the VSTest runner (Microsoft.NET.Test.Sdk), pinned to MSTest 3.6.3 —
        // whose adapter/framework/platform-services deploy under the legacy
        // Microsoft.VisualStudio.TestPlatform.* names (4.x renamed them to MSTest.*, which is all
        // MsTestMtpHost covers). Exercises the AdapterLoadContext against the legacy-named
        // framework + platform-services: they aren't shared with Default (only the ObjectModel ABI
        // is), so they must private-load from the test dir. No Microsoft.Testing.Platform is
        // deployed here — this is the plain VSTest runner, not the newer-platform collision.
        Harness.CleanFixture("MsTestClassic");
        var fx = Harness.Fixture("MsTestClassic");
        var scratch = Harness.ScratchDir("mstest-classic-host");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate("MsTestClassic",
            ColdTraceEnv(traceFile),
            "--project", Path.Combine(fx, "MsTestClassic", "MsTestClassic.csproj"),
            "--test-project", Path.Combine(fx, "MsTestClassic.Tests", "MsTestClassic.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: vstest");
        await Assert.That(r.StdOut).Contains("Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll");
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // warm kill: Adds + both DataRow rows
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // warm covered-survivor: pinned only at 0
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — MSTest one-shot
        await ColdKillStopsAtFirstFailure(report, traceFile, r.Merged);
    }

    [Test, NotInParallel("fixture:VsTestOnly")]
    public async Task Runnerless_xunit_v2_project_fails_fast_with_a_clear_message()
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var mutate = Harness.Mutate("VsTestOnly",
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--test-project", Path.Combine(fx, "VsTestOnly.NoRunner.Tests", "VsTestOnly.NoRunner.Tests.csproj"));

        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        // Precondition failure, not a crash and not a run: exit 1, never 0/2 (clean/survivors).
        await Assert.That(mutate.ExitCode).IsEqualTo(1);
        // The diagnostic names the framework and every runner mutato can bind…
        await Assert.That(mutate.StdErr).Contains("xUnit v2");
        await Assert.That(mutate.StdErr).Contains("no test runner");
        await Assert.That(mutate.StdErr).Contains("VSTest adapter");
        // …followed by an actionable fix (the VSTest adapter package is the cheapest way in).
        await Assert.That(mutate.StdErr).Contains("Fix:");
        await Assert.That(mutate.StdErr).Contains("xunit.runner.visualstudio");
        // The gate fires before any suite run — no baseline was attempted.
        await Assert.That(mutate.StdOut).DoesNotContain("baseline green");
    }
}
