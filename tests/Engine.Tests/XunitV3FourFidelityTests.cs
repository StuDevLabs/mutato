using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// The in-process xUnit v3 4.x driver has to give the verdicts MTP's adapter gives. The
/// fixture pins xunit.v3 at 4.0.0, the driver's compile-time floor, so it also proves a suite at that
/// floor binds. It holds the things a discover-once host could get wrong: theory rows as cases, a
/// failure only in a cleanup, the pipeline startup and the entry assembly.
/// </summary>
[NotInParallel("fixture:XunitV3FourFidelity")]
public class XunitV3FourFidelityTests
{
    [Test]
    public async Task Driver_and_mtp_host_agree_on_every_mutant()
    {
        var driver = await Run("driver");
        var mtp = await Run("mtp", "--host", "mtp");

        await Assert.That(driver.Log).Contains("host: xunit — xunit.v3 4.0.0 beside the tests");
        await Assert.That(mtp.Log).DoesNotContain("host: xunit");

        foreach (var (name, run) in new[] { ("driver", driver), ("mtp", mtp) })
        {
            await Assert.That(run.Rows).Contains(m => m.Replacement == "x / 2" && m.Status == "Killed").Because(name);
            await Assert
                .That(run.Rows)
                .Contains(m => m.Replacement == "2 - 3" && m.Status == "Killed")
                .Because(name + ": test cleanup");
            await Assert
                .That(run.Rows)
                .Contains(m => m.Replacement == "4 - 3" && m.Status == "Killed")
                .Because(name + ": class cleanup");
            await Assert
                .That(run.Rows)
                .Contains(m => m.Replacement == "6 - 5" && m.Status == "Killed")
                .Because(name + ": only the pipeline startup reaches it");
            await Assert.That(run.Rows).Contains(m => m.Replacement == "x - 1" && m.Status == "Survived").Because(name);
        }

        await Assert
            .That(Verdicts(driver))
            .IsEquivalentTo(Verdicts(mtp))
            .Because($"driver:\n{driver.Log}\nmtp:\n{mtp.Log}");

        // The class cleanup mutant's run starts with a test of another class. Its failure is still charged to
        // ClassCleanupTests, so the clean replay runs a test that builds and disposes the fixture that failed.
        await Assert
            .That(KilledBy(driver.Report, "4 - 3"))
            .IsEquivalentTo(["XunitV3FourFidelity.Tests.ClassCleanupTests.Body_always_passes"])
            .Because(driver.Log);
    }

    private static string[] KilledBy(string report, string replacement)
    {
        var json = JsonNode.Parse(File.ReadAllText(report))!;
        var names = json["testFiles"]!.AsObject()
            .SelectMany(f => f.Value!["tests"]!.AsArray())
            .ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!["name"]!.GetValue<string>());
        var mutant = json["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray())
            .Single(m => m!["replacement"]!.GetValue<string>() == replacement)!;
        return [.. mutant["killedBy"]!.AsArray().Select(id => names[id!.GetValue<string>()])];
    }

    private static string[] Verdicts((string Log, List<ReportMutant> Rows, string Report) run) =>
        run.Rows.Select(m => $"{m.Replacement}: {m.Status}").Order().ToArray();

    private static async Task<(string Log, List<ReportMutant> Rows, string Report)> Run(
        string name,
        params string[] extra)
    {
        Harness.CleanFixture("XunitV3FourFidelity");
        var fx = Harness.Fixture("XunitV3FourFidelity");
        var report = Path.Combine(Harness.ScratchDir("xunit-v3-four-fidelity-" + name), "report.json");

        var r = Harness.Mutate("XunitV3FourFidelity",
            [
                "--project", Path.Combine(fx, "XunitV3FourFidelity", "XunitV3FourFidelity.csproj"),
                "--test-project", Path.Combine(fx, "XunitV3FourFidelity.Tests", "XunitV3FourFidelity.Tests.csproj"),
                "--json", report,
                "--workers", "2",
                .. extra,
            ]);

        await Assert.That(r.TimedOut).IsFalse().Because($"{name} timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because($"{name} exit {r.ExitCode}:\n" + r.Merged);
        return (r.StdOut, Harness.ParseReport(report), report);
    }
}
