namespace Engine.Tests;

/// <summary>
/// mutato's private output has to sit at the same depth as the build it replaces. A test that
/// walks up from bin/&lt;config&gt;/&lt;tfm&gt; with a fixed number of ".." finds nothing one level
/// deeper, and the run stops at a red baseline the target did nothing to earn (ChebyshevSharp and
/// GloSharp, both under the old bin/mutato/&lt;config&gt;/&lt;tfm&gt;).
/// </summary>
public class OutputDepthTests
{
    [Test]
    public async Task A_test_walking_up_from_its_output_directory_stays_green()
    {
        var root = Harness.CopyFixture("OutputDepth", "output-depth");

        var r = Harness.MutateIn(
            root,
            "--project",
            Path.Combine(root, "OutputDepth", "OutputDepth.csproj"),
            "--tests-project",
            Path.Combine(root, "OutputDepth.Tests", "OutputDepth.Tests.csproj"),
            "--baseline-only",
            "--no-html");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because("the baseline must be green:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (1 tests)");
        await Assert.That(File.Exists(Harness.Instrumented(root, "OutputDepth.Tests", "OutputDepth.Tests.dll")))
            .IsTrue().Because("the build must land in the private output tree");
        await Assert.That(Directory.Exists(Path.Combine(root, "OutputDepth.Tests", "bin", "Debug")))
            .IsFalse().Because("mutants must stay out of the real build output");
    }
}
