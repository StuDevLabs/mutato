using DepsContextScan;
using Xunit;

namespace DepsContextScan.Tests;

public class ScannerTests
{
    // The regression guard. Under a plain test run the application deps file handed to
    // the host is THIS test project's deps.json, so the app's DependencyContext contains
    // DepsContextScan.Tests (which references the target lib). Under mutato the warm
    // worker is `dotnet exec Mutato.Cli.dll`, whose own deps.json is the application
    // deps — without the WorkerEntry APP_CONTEXT_DEPS_FILES fix the scan comes up empty
    // with NO mutant active -> baseline red. Exact real-world shape: Carter's
    // DependencyContextAssemblyCatalog (assembly-scanned module/validator registration).
    [Fact]
    public void App_dependency_context_contains_the_test_assembly()
    {
        Assert.True(Scanner.AppGraphHasLibraryReferencingThis("DepsContextScan.Tests"),
            "the app DependencyContext does not contain the test project's dependency graph");
    }

    // A pinned mutant (kill) so the run reaches real verdicts.
    [Fact]
    public void Add_is_pinned()
    {
        Assert.Equal(5, Scanner.Add(2, 3));
    }

    // Executes Scale (so its mutant is Covered, not NoCoverage) but doesn't pin the value
    // -> n*2 -> n/2 still satisfies this, so the mutant SURVIVES (a covered survivor).
    [Fact]
    public void Scale_is_only_loosely_covered()
    {
        Assert.True(Scanner.Scale(4) >= 0);
    }
}
