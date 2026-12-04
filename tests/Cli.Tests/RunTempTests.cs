using System.Diagnostics;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>#806: a run's temp files live in its own directory, which goes when the run ends, and a run that died
/// without ending has its directory deleted by the next run.</summary>
public class RunTempTests
{
    readonly string root = Directory.CreateTempSubdirectory("mutato-run-temp-").FullName;

    [After(Test)]
    public void DeleteRoot() => Directory.Delete(root, recursive: true);

    [Test]
    public async Task A_runs_files_are_made_in_its_own_directory_and_go_with_it()
    {
        var run = RunTemp.Create(root);
        var cov = run.NewFile("coverage");
        File.WriteAllText(cov + ".classes", "sidecar");
        Directory.CreateDirectory(Path.Combine(run.Dir, "Deploy_user 20261204T120000_1", "In", "host"));

        await Assert.That(Path.GetDirectoryName(cov)).IsEqualTo(run.Dir);
        await Assert.That(File.Exists(cov)).IsTrue();
        await Assert.That(run.NewFile("coverage")).IsNotEqualTo(cov);

        run.Dispose();

        await Assert.That(Directory.Exists(run.Dir)).IsFalse();
        await Assert.That(Directory.EnumerateFileSystemEntries(root)).IsEmpty();
    }

    [Test]
    public async Task A_dead_runs_directory_is_deleted_by_the_next_run()
    {
        // What a killed run leaves: its directory, and a lock file nobody holds.
        var dead = Path.Combine(root, RunTemp.Prefix + "4242-deadbeef");
        Directory.CreateDirectory(Path.Combine(dead, "Deploy_user 20261204T120000_4242"));
        File.WriteAllText(Path.Combine(dead, "coverage-1.tmp"), "270 MB, say");
        File.WriteAllText(dead + ".lock", "");

        using var next = RunTemp.Create(root);

        await Assert.That(Directory.Exists(dead)).IsFalse();
        await Assert.That(File.Exists(dead + ".lock")).IsFalse();
        await Assert.That(Directory.Exists(next.Dir)).IsTrue();
    }

    [Test]
    public async Task A_live_runs_directory_is_left_alone()
    {
        using var live = RunTemp.Create(root);
        var file = live.NewFile("coverage");

        using var other = RunTemp.Create(root);

        await Assert.That(File.Exists(file)).IsTrue();
        await Assert.That(other.Dir).IsNotEqualTo(live.Dir);
    }

    [Test]
    public async Task A_directory_whose_lock_is_not_there_yet_is_not_swept()
    {
        // A run between making its directory and its lock file, or anything else that happens to share the prefix.
        var making = Path.Combine(root, RunTemp.Prefix + "4243-cafef00d");
        Directory.CreateDirectory(making);

        RunTemp.Sweep(root);

        await Assert.That(Directory.Exists(making)).IsTrue();
    }

    [Test]
    public async Task A_temp_dir_that_cannot_hold_a_run_directory_is_used_as_is_and_never_deleted()
    {
        // A file where the root should be: nothing can be made under it.
        var notADir = Path.Combine(root, "file");
        File.WriteAllText(notADir, "");

        var run = RunTemp.Create(notADir);
        run.Dispose();

        await Assert.That(run.Dir).IsEqualTo(notADir);
        await Assert.That(File.Exists(notADir)).IsTrue();
    }

    [Test]
    public async Task A_test_host_is_told_the_runs_directory()
    {
        var psi = new ProcessStartInfo("dotnet");
        TestHostEnv.Scrub(psi);

        // In-process runs elsewhere in this suite end the process's run directory, so only its place is stable here.
        await Assert.That(psi.Environment[EnvKnobs.RunTemp.Name])
            .StartsWith(Path.Combine(Path.GetTempPath(), RunTemp.Prefix));
    }
}
