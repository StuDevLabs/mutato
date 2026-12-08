namespace Engine.Tests;

/// <summary>
/// Each test process starts in a copy of the tests' output folder (#880). Before, every process shared the build
/// output: a file one mutant's run left there failed the next process's test, and the mutant that happened to run
/// then was scored Killed, even in the fresh worker that re-decides a kill.
/// </summary>
public class OutputFolderTests
{
    [Test, NotInParallel("fixture:OutputFolderWrites")]
    public async Task A_file_one_mutant_leaves_in_the_tests_folder_kills_no_other()
    {
        Harness.CleanFixture("OutputFolderWrites");
        var fx = Harness.Fixture("OutputFolderWrites");
        var report = Path.Combine(Harness.ScratchDir("output-folder-writes"), "report.json");

        var r = Harness.Mutate("OutputFolderWrites",
            "--project", Path.Combine(fx, "OutputFolderWrites", "OutputFolderWrites.csproj"),
            "--test-project", Path.Combine(fx, "OutputFolderWrites.Tests", "OutputFolderWrites.Tests.csproj"),
            "--json", report,
            "--no-recheck",
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);
        // The coverage pass saw the test make and remove its file.
        await Assert.That(r.StdOut).Contains("folder    : the tests write into their output folder").Because(r.Merged);

        var mutants = Harness.ReportMutantNodes(report).ToList();
        // What Save writes is never read: its string mutant survives, wherever it ran after Clear's survivor.
        var unread = mutants.Single(m => m["replacement"]!.GetValue<string>() == "\"\"");
        await Assert.That(unread["status"]!.GetValue<string>()).IsEqualTo("Survived").Because(r.Merged);
        // Nothing ever fails on a file left behind.
        foreach (var m in mutants.Where(m => m["status"]!.GetValue<string>() == "Killed"))
        {
            await Assert.That(m["statusReason"]!.GetValue<string>()).DoesNotContain("was left in").Because(r.Merged);
        }

        // The copies are gone, and the build output holds nothing a test wrote.
        var bin = Path.Combine(fx, "OutputFolderWrites.Tests", "bin");
        await Assert.That(Directory.EnumerateDirectories(bin, "*~mutato*", SearchOption.AllDirectories).ToList())
            .IsEmpty();
        await Assert.That(Directory.EnumerateFiles(bin, "store-marker.txt", SearchOption.AllDirectories).ToList())
            .IsEmpty();
    }

    [Test, NotInParallel("fixture:OutputFolderWrites")]
    public async Task A_baseline_only_run_still_says_the_tests_write_into_their_folder()
    {
        Harness.CleanFixture("OutputFolderWrites");
        var fx = Harness.Fixture("OutputFolderWrites");

        // No sweep follows to say it, and doctor --run reads the baseline this way.
        var r = Harness.Mutate("OutputFolderWrites",
            "--project", Path.Combine(fx, "OutputFolderWrites", "OutputFolderWrites.csproj"),
            "--test-project", Path.Combine(fx, "OutputFolderWrites.Tests", "OutputFolderWrites.Tests.csproj"),
            "--no-recheck",
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("folder    : the tests write into their output folder").Because(r.Merged);
    }
}
