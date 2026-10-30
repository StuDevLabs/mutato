using System.Text;
using System.Xml.Linq;

namespace Engine.Tests;

/// <summary>
/// Invariant A — baseline parity: an instrumented assembly with NO active mutant must
/// be observationally identical to the pristine assembly. Steps per fixture:
///   1. build pristine, run its tests standalone (`dotnet exec`), record (test -> outcome);
///   2. rebuild through csc-mutato (a mutato run does this single-pass) and re-run the
///      SAME tests standalone — the outcome set must be identical, not "same count";
///   3. the mutato run itself must report a green baseline (that covers the warm-host
///      path: in-process runner, config honoring, ordering, coverage recording — where
///      Brighter diverged even after standalone parity held).
/// Standalone catches rewrite bugs (dangling else, guards firing); the host run catches
/// runner-fidelity bugs. Both nets stay up.
/// </summary>
public static class Parity
{
    /// <summary>Run an xUnit v3 test assembly standalone and return (test -> Pass/Fail/Skip)
    /// from its `-xml` report (machine interface; console text is never parsed).</summary>
    public static async Task<Dictionary<string, string>> StandaloneOutcomes(string testsDll, string xmlPath)
    {
        var r = Harness.Run("dotnet", ["exec", testsDll, "-xml", xmlPath, "-noAutoReporters"],
            Path.GetDirectoryName(testsDll)!, timeoutSec: 180);
        await Assert.That(r.TimedOut).IsFalse().Because("standalone test run timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(xmlPath))
            .IsTrue()
            .Because($"standalone run wrote no XML report (exit {r.ExitCode}):\n" + r.Merged);

        var outcomes = XDocument.Load(xmlPath).Descendants("test")
            .ToDictionary(t => (string)t.Attribute("name")!, t => (string)t.Attribute("result")!);
        await Assert.That(outcomes).IsNotEmpty();
        return outcomes;
    }

    public static async Task AssertSameOutcomes(
        Dictionary<string, string> pristine,
        Dictionary<string, string> instrumented)
    {
        var sb = new StringBuilder();
        foreach (var (test, outcome) in pristine)
        {
            if (!instrumented.TryGetValue(test, out var got))
            {
                sb.AppendLine($"  missing under instrumentation: {test} (was {outcome})");
            }
            else if (got != outcome)
            {
                sb.AppendLine($"  {test}: pristine {outcome} -> instrumented {got}");
            }
        }

        foreach (var test in instrumented.Keys.Where(t => !pristine.ContainsKey(t)))
        {
            sb.AppendLine($"  extra under instrumentation: {test}");
        }

        await Assert.That(sb.Length == 0).IsTrue().Because(
            "instrumented assembly (no active mutant) is NOT observationally identical to pristine:\n" + sb);
    }

    /// <summary>The full invariant-A sequence around a mutato invocation. When
    /// <paramref name="baselineOnly"/> is true the mutato run is `--baseline-only`
    /// (exit 0, "baseline green"); otherwise it is a full sweep with a JSON report
    /// (exit 0 or 2, never an engine error / red baseline) and the parsed report is
    /// returned for catalog assertions.</summary>
    public static async Task<(ProcResult Mutate, List<ReportMutant>? Report)> Check(
        string fixture, string targetProj, string testsProj, bool baselineOnly,
        IReadOnlyDictionary<string, string>? env = null, params string[] extraMutateArgs)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var testsProjPath = Path.Combine(fx, testsProj);
        var scratch = Harness.ScratchDir("parity-" + fixture);

        // 1. Pristine truth.
        var build = Harness.DotNet(fx, "build", testsProjPath);
        await Assert.That(build.ExitCode == 0).IsTrue().Because("pristine build failed:\n" + build.Merged);
        var testsDll = Path.Combine(fx, Path.GetDirectoryName(testsProj)!, "bin", "Debug", "net10.0",
            Path.GetFileNameWithoutExtension(testsProj) + ".dll");
        await Assert.That(File.Exists(testsDll)).IsTrue().Because("pristine test assembly not found: " + testsDll);
        var pristine = await StandaloneOutcomes(testsDll, Path.Combine(scratch, "pristine.xml"));
        foreach (var kv in pristine)
        {
            await Assert
                .That(kv.Value == "Pass")
                .IsTrue()
                .Because($"fixture test {kv.Key} must pass pristine but was {kv.Value}");
        }

        // 2. Instrument via mutato (single-pass build through csc-mutato) + host baseline.
        var args = new List<string>
        {
            "--project",
            Path.Combine(fx, targetProj),
            "--tests-project",
            testsProjPath,
        };
        string? reportPath = null;
        if (baselineOnly)
        {
            args.Add("--baseline-only");
        }
        else
        {
            reportPath = Path.Combine(scratch, "report.json");
            args.AddRange(["--json", reportPath, "--workers", "2"]);
        }

        args.AddRange(extraMutateArgs);
        var mutate = Harness.Mutate(fixture, env, args.ToArray());
        await Assert.That(mutate.TimedOut).IsFalse().Because("mutato timed out:\n" + mutate.Merged);
        if (baselineOnly)
        {
            await Assert
                .That(mutate.ExitCode == 0)
                .IsTrue()
                .Because($"--baseline-only exited {mutate.ExitCode} (0 = green contract):\n" + mutate.Merged);
            await Assert.That(mutate.StdOut).Contains("baseline green");
        }
        else
        {
            await Assert.That(mutate.ExitCode).IsEqualTo(0).Because(
                $"full run exited {mutate.ExitCode} (0 = completed; 1 = engine error or red baseline):\n" + mutate.Merged);
            await Assert.That(mutate.StdOut).Contains("baseline green");
        }

        // 3. Standalone re-run of the instrumented output (no active mutant).
        var instrumented = await StandaloneOutcomes(testsDll, Path.Combine(scratch, "instrumented.xml"));
        await AssertSameOutcomes(pristine, instrumented);

        return (mutate, reportPath is null ? null : Harness.ParseReport(reportPath));
    }
}
