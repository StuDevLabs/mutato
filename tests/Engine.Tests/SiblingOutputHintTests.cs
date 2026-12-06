namespace Engine.Tests;

/// <summary>
/// #828 end to end: a test that reads a sibling project's build from its conventional bin/&lt;config&gt;/ path (SageFs's
/// integration tests start the SageFs host from bin/Debug/net11.0/) can't find it, because mutato builds every project
/// into bin/mutato-&lt;config&gt;/. The red baseline has to say so, and say once that the failures all share a class,
/// though the list names only the first few. The worker's failed-test list (<c>.failed</c>) is pinned here, through a
/// real coverage pass.
/// </summary>
public class SiblingOutputHintTests
{
    [Test]
    public async Task A_red_baseline_from_a_sibling_read_off_bin_config_names_the_redirect_and_the_shared_class()
    {
        var root = Harness.CopyFixture("KnownVerdicts", "sibling-output-hint");
        // Sixteen cases, more than the report lists by name (15), so the shared-class line says what the list can't.
        File.WriteAllText(Path.Combine(root, "KnownVerdicts.Tests", "SiblingOutputTests.cs"), """
            using TUnit.Assertions;
            using TUnit.Assertions.Extensions;
            using TUnit.Core;

            namespace KnownVerdicts.Tests;

            public class SiblingOutputTests
            {
                public static IEnumerable<int> Cases() => Enumerable.Range(0, 16);

                [Test]
                [MethodDataSource(nameof(Cases))]
                public async Task Reads_the_library_from_its_usual_output(int n)
                {
                    // Same depth as bin/Debug/net10.0/, by design: up four is the repository.
                    var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
                        "KnownVerdicts", "bin", "Debug", "net10.0", "KnownVerdicts.dll"));
                    await Assert.That(File.ReadAllBytes(dll).Length).IsGreaterThan(n);
                }
            }
            """);
        var testsProj = Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj");

        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--test-project", testsProj,
            "--baseline-only",
            "--no-html");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because("the baseline must be red:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("all 16 failures are in ").Because(r.Merged);
        await Assert.That(r.Merged).Contains("SiblingOutputTests").Because(r.Merged);
        await Assert.That(r.Merged)
            .Contains("the failing tests look for a project's output under bin/Debug/").Because(r.Merged);
        await Assert.That(r.Merged)
            .Contains(Path.Combine("KnownVerdicts", "bin", "Debug", "net10.0", "KnownVerdicts.dll")).Because(r.Merged);
        await Assert.That(r.Merged)
            .Contains(Path.Combine("KnownVerdicts", "bin", "mutato-Debug", "net10.0", "KnownVerdicts.dll"))
            .Because(r.Merged);
        await Assert.That(r.Merged)
            .Contains("dotnet build " + Path.Combine("KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj") + " -c Debug")
            .Because(r.Merged);
        await Assert.That(
                File.Exists(Path.Combine(root, "KnownVerdicts", "bin", "Debug", "net10.0", "KnownVerdicts.dll")))
            .IsFalse().Because("mutato must not build the user's real output to get past the failure");
    }
}
