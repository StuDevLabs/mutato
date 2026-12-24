using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato;
using Mutato.Cli;
using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Cli.Tests;

/// <summary>
/// Opening test assemblies for code hashing overlaps the coverage pass, and with an empty history finishing the
/// per-test hashes stays off the critical path until the run records its observations.
/// </summary>
public class BackgroundFingerprintTests
{
    private const string Source = """
        using System;
        public class FactAttribute : Attribute { }
        public class SampleTests
        {
            [Fact] public void First() { if (1 + 1 != 2) throw new Exception(); }
            [Fact] public void Second() { if (2 + 2 != 4) throw new Exception(); }
        }
        """;

    private static string BuildAssembly(string dir, string name)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
        var path = Path.Combine(dir, name + ".dll");
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(Source, path: Path.Combine(dir, "SampleTests.cs"))], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true,
                optimizationLevel: OptimizationLevel.Release));
        var emit = compilation.Emit(path);
        if (!emit.Success)
        {
            throw new InvalidOperationException(string.Join('\n', emit.Diagnostics));
        }
        return path;
    }

    private static CoverageData MakeCoverage(params string[] names)
    {
        var map = new Dictionary<int, string[]> { [1] = names };
        var caseMs = names.ToDictionary(n => n, _ => 1.0, StringComparer.Ordinal);
        var testNames = new TestNames(names.ToDictionary(n => n, n => n, StringComparer.Ordinal));
        return new CoverageData(map, caseMs, new Dictionary<string, double>()) { Names = testNames };
    }

    private static Suite MakeSuite(string dir, out string testDll)
    {
        testDll = BuildAssembly(dir, "Sample.Tests");
        File.Copy(testDll, Path.Combine(dir, "Target.dll"));
        var targetProj = Path.Combine(dir, "Target.csproj");
        var testProj = Path.Combine(dir, "Sample.Tests.csproj");
        var historyPath = Path.Combine(dir, "history.bin");
        var plan = new RunPlan(
            new MutationConfig(),
            new BuildTooling(dir, null, true, TimeProvider.System, false, "Debug"),
            targetProj,
            [targetProj],
            [historyPath],
            testDll,
            testProj,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            "xunit",
            2,
            false,
            2,
            10,
            0,
            RecheckMode.Off,
            false,
            false,
            new HashSet<GatedOperator>(),
            false,
            true,
            false,
            null,
            null,
            true,
            null,
            historyPath,
            ReuseMode.None,
            true,
            false,
            false)
        { Time = TimeProvider.System };
        var built = new BuiltTarget(targetProj, "Target.dll", 0, 1);
        return new Suite(plan, testDll, null, [built], [0], "Sample.Tests");
    }

    private static BaselineOutcome MakeBaseline() =>
        new(2, 0, "", null, null, 100, [], WorkerHost: "xunit", SuiteCpu: TimeSpan.FromMilliseconds(10));

    [Test]
    public async Task Split_open_and_hash_matches_synchronous_fingerprinting()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-bg-fp-").FullName;
        try
        {
            var dll = BuildAssembly(dir, "Sample.Tests");
            var coverage = MakeCoverage("SampleTests.First", "SampleTests.Second", "SampleTests.Unknown");

            var sync = HistoryReuse.FingerprintTestCode(dll, ["Target.dll"], coverage, null, dir, TimeProvider.System);
            var opened = HistoryReuse.OpenTestCode(dll, ["Target.dll"], dir, TimeProvider.System);
            var split = HistoryReuse.HashTestNames(opened, coverage, TimeProvider.System);

            await Assert.That(sync).IsNotNull();
            await Assert.That(split.Code).IsNotNull();
            await Assert.That(split.Diagnostic).IsNull();
            await Assert.That(split.Code!.All).IsEqualTo(sync!.All);
            await Assert.That(split.Code.ByOwnCode).IsEqualTo(sync.ByOwnCode);
            await Assert.That(split.Code.ByAllCode).IsEqualTo(sync.ByAllCode);
            await Assert.That(split.Code.Of("SampleTests.First")).IsEqualTo(sync.Of("SampleTests.First"));
            await Assert.That(split.Code.Of("SampleTests.Second")).IsEqualTo(sync.Of("SampleTests.Second"));
            await Assert.That(split.Code.Of("SampleTests.Unknown")).IsEqualTo(sync.Of("SampleTests.Unknown"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task SuiteHistory_with_empty_history_computes_identical_keys_after_deferred_hashing()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-bg-hist-").FullName;
        try
        {
            using var suite = MakeSuite(dir, out var testDll);
            var coverage = MakeCoverage("SampleTests.First", "SampleTests.Second");
            var mutant = new Mutant
            {
                Id = 1,
                DeclaringType = "Target.Foo",
                MethodName = "Bar",
                Operator = "Equality",
                Symbol = "== -> !=",
                MemberHash = "m-hash",
            };
            var history = new SuiteHistory(suite);
            var emptyFile = new RunHistory();
            var keys = new Dictionary<int, ulong> { [1] = 42 };
            var ui = new PlainRunUi(TimeProvider.System);

            history.Prepare(emptyFile);
            await history.ReadAsync(MakeBaseline(), coverage, [mutant], emptyFile, keys, ui);
            await Assert.That(history.MarkedFirstTouch).IsEmpty();

            var sync = HistoryReuse.FingerprintTestCode(
                testDll,
                ["Target.dll"],
                coverage,
                null,
                dir,
                TimeProvider.System)!;
            var expectedSuite = RunHistory.Fingerprint(
                new[] { "SampleTests.First", "SampleTests.Second", CoverageMap.Sentinel + "\0" + sync.All });
            var expectedCovering = RunHistory.Covering(
                new[]
                {
                    "SampleTests.First\0" + sync.Of("SampleTests.First"),
                    "SampleTests.Second\0" + sync.Of("SampleTests.Second"),
                },
                "m-hash");

            // Even if a caller reads keys before EnsureTestCodesAsync, the background result is still returned.
            await Assert.That(history.SuiteNamesOf[0]).IsEqualTo(expectedSuite);
            await history.EnsureTestCodesAsync(ui);
            await Assert.That(history.SuiteOf(mutant)).IsEqualTo(expectedSuite);
            await Assert.That(history.CoveringOf(mutant)).IsEqualTo(expectedCovering);
            await Assert.That(history.SourceFor(0).Suite).IsEqualTo(expectedSuite);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task SuiteHistory_with_cached_entries_resolves_first_touch_marks_in_ReadAsync()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-bg-cached-").FullName;
        try
        {
            using var suite = MakeSuite(dir, out var testDll);
            var coverage = MakeCoverage("SampleTests.First", "SampleTests.Second");
            var mutant = new Mutant
            {
                Id = 1,
                DeclaringType = "Target.Foo",
                MethodName = "Bar",
                Operator = "Equality",
                Symbol = "== -> !=",
                MemberHash = "m-hash",
            };

            var sync = HistoryReuse.FingerprintTestCode(
                testDll,
                ["Target.dll"],
                coverage,
                null,
                dir,
                TimeProvider.System)!;
            var expectedSuite = RunHistory.Fingerprint(
                new[] { "SampleTests.First", "SampleTests.Second", CoverageMap.Sentinel + "\0" + sync.All });
            var firstTouchKey = RunHistory.FirstTouchKey(expectedSuite, "m-hash");

            var setupProbe = new SuiteHistory(suite);
            setupProbe.Prepare(new RunHistory());
            var cachedFile = new RunHistory();
            cachedFile.Entries[42] = new HistoryEntry(
                HistoryVerdict.Killed,
                Killer: RunHistory.NameHash("SampleTests.First"),
                Route: HistoryRoute.Cold,
                Covering: 1,
                Source: new HistorySource("", VerdictEpoch.Engine, "xunit", expectedSuite, Setup: setupProbe.Setups[0]),
                FirstTouch: firstTouchKey);

            var history = new SuiteHistory(suite);
            history.Prepare(cachedFile);
            var keys = new Dictionary<int, ulong> { [1] = 42 };
            var ui = new PlainRunUi(TimeProvider.System);

            await history.ReadAsync(MakeBaseline(), coverage, [mutant], cachedFile, keys, ui);

            await Assert.That(history.MarkedFirstTouch).IsEquivalentTo(new[] { 1 });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
