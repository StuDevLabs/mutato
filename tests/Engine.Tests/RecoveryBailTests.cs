using System.Text.Json;

namespace Engine.Tests;

/// <summary>
/// The C# bail (#430): when the real csc rejects the mutated sources, or the wrapper
/// throws, csc-mutato compiles the ORIGINAL sources, so any catalog on disk describes an
/// assembly that was never built. The bail deletes it and records <c>Outcome: "bail"</c>,
/// and the CLI says so and exits 1. It used to leave a <c>[]</c> catalog and exit 0 with
/// nothing tested. Both paths are reached through MUTATO_FAULT_BAIL, because the backstop
/// keeps them out of reach of any honest fixture.
///
/// Each test runs a clean first pass so a catalog from a previous run is already on disk,
/// then touches a source so the second pass really recompiles through the wrapper.
/// </summary>
public class RecoveryBailTests
{
    static ProcResult Run(string root, IReadOnlyDictionary<string, string>? env = null) =>
        Harness.MutateIn(root, env,
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--baseline-only", "--no-html");

    static string CatalogPath(string root) => Path.Combine(root, "KnownVerdicts", "obj", "mutato", "mutants.json");

    [Test]
    [Arguments("compile", "mutated compile failed")]
    [Arguments("throw", "wrapper error")]
    public async Task A_bail_deletes_the_catalog_records_it_and_exits_1(string fault, string reason)
    {
        var root = Harness.CopyFixture("KnownVerdicts", "recovery-bail-" + fault);

        var clean = Run(root);
        await Assert.That(clean.ExitCode == 0).IsTrue().Because("clean run failed:\n" + clean.Merged);
        await Assert
            .That(File.Exists(CatalogPath(root)))
            .IsTrue()
            .Because("the clean run must leave a catalog to delete");

        File.SetLastWriteTimeUtc(Path.Combine(root, "KnownVerdicts", "Verdicts.cs"), DateTime.UtcNow);
        var bailed = Run(root, new Dictionary<string, string> { ["MUTATO_FAULT_BAIL"] = fault });

        await Assert.That(bailed.TimedOut).IsFalse().Because("mutato timed out:\n" + bailed.Merged);
        await Assert.That(bailed.ExitCode).IsEqualTo(1).Because(bailed.Merged);
        // The fail-open rebuilt the ORIGINAL sources: the build itself succeeded.
        await Assert.That(bailed.Merged).DoesNotContain("BUILD FAILED").Because(bailed.Merged);
        await Assert.That(bailed.Merged).Contains("instrumentation bailed to pass-through").Because(bailed.Merged);
        await Assert.That(bailed.Merged).Contains(reason).Because(bailed.Merged);

        await Assert.That(File.Exists(CatalogPath(root))).IsFalse()
            .Because("a bail must not leave the previous run's catalog beside a record saying bail");
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(CatalogPath(root) + ".recovery"));
        await Assert.That(record.RootElement.GetProperty("Outcome").GetString()).IsEqualTo("bail");
        await Assert.That(record.RootElement.GetProperty("Reason").GetString()).Contains(reason);
        await Assert.That(record.RootElement.GetProperty("Kept").GetInt32()).IsEqualTo(0);
    }
}
