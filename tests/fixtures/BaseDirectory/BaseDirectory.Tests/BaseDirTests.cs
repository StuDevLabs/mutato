using BaseDirectory;

namespace BaseDirectory.Tests;

public class BaseDirTests
{
    // The regression guard. marker.txt is copied to THIS test project's output dir only.
    // Under mutato the warm worker is `dotnet exec Mutato.Cli.dll`, so without the
    // WorkerEntry base-directory fix AppContext.BaseDirectory points at mutato's own bin
    // (no marker.txt) and this fails with NO mutant active -> baseline red. That is the
    // exact shape that broke ASP.NET MvcTesting on alba (WebApplicationFactory resolving a
    // referenced app's <App>.deps.json from AppContext.BaseDirectory).
    [Fact]
    public void Worker_runs_with_base_directory_at_the_test_output_dir()
    {
        var marker = Path.Combine(AppContext.BaseDirectory, "marker.txt");
        Assert.True(File.Exists(marker),
            $"marker.txt not beside the test assembly; AppContext.BaseDirectory = {AppContext.BaseDirectory}");
    }

    // A pinned mutant (kill) so the run reaches real verdicts.
    [Fact]
    public void Add_is_pinned()
    {
        Assert.Equal(5, Calc.Add(2, 3));
    }

    // Executes Scale (so its mutant is Covered, not NoCoverage) but doesn't pin the value
    // -> n*2 -> n/2 still satisfies this, so the mutant SURVIVES (a covered survivor).
    [Fact]
    public void Scale_is_only_loosely_covered()
    {
        Assert.True(Calc.Scale(4) >= 0);
    }
}
