namespace Engine.Tests;

/// <summary>
/// Two project files in one folder (#680, Humanizer's three analyzer projects, one per Roslyn version). A
/// normal build keeps their restores apart (here artifacts output, artifacts/obj/&lt;project&gt;/), but
/// mutato's isolation sets BaseIntermediateOutputPath to one relative path for the whole graph, so both
/// restored into the same obj/mutato/project.assets.json. The last restore won, and the other project
/// compiled against assets for the wrong framework: NETSDK1005 here, a wall of CS0518 in Humanizer.
/// </summary>
public class SiblingProjectsTests
{
    [Test]
    public async Task Projects_sharing_a_folder_restore_apart_in_the_isolated_build()
    {
        var root = Harness.CopyFixture("SiblingProjects", "sibling-projects");
        // A normal restore of the shared fixture (CI restores every fixture up front) writes its artifacts/, and the copy
        // takes it along: start without it, so what the assertion below sees is the isolated build's doing.
        var artifacts = Path.Combine(root, "artifacts");
        if (Directory.Exists(artifacts))
        {
            Directory.Delete(artifacts, recursive: true);
        }
        var lib = Path.Combine(root, "SiblingProjects");

        var r = Harness.MutateIn(
            root,
            "--project",
            Path.Combine(lib, "SiblingProjects.Ten.csproj"),
            "--tests-project",
            Path.Combine(root, "SiblingProjects.Tests", "SiblingProjects.Tests.csproj"),
            "--baseline-only",
            "--no-html");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because("the isolated build must pass:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        foreach (var name in new[] { "SiblingProjects.Eight", "SiblingProjects.Ten" })
        {
            await Assert.That(File.Exists(Path.Combine(lib, "obj", "mutato", name, "project.assets.json")))
                .IsTrue().Because($"{name} needs its own restore output inside the isolated tree");
        }
        await Assert.That(File.Exists(Path.Combine(lib, "obj", "mutato", "project.assets.json"))).IsFalse()
            .Because("no restore output is shared by the folder's projects");
        await Assert.That(Directory.Exists(artifacts)).IsFalse()
            .Because("the isolated build leaves the repo's artifacts/ output alone");
    }
}
