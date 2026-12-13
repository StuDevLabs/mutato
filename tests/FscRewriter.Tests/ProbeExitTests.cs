namespace FscRewriter.Tests;

/// <summary>
/// The backstop reads a probe compile as clean only when fsc exits 0. Blame works on
/// <c>file(line,col): error</c> lines, but fsc can fail without printing one (a crash, or an
/// error with no location), and reading that as clean would forward a mutated argv the
/// user's own build then fails on. With no arm to blame, the run fails open.
/// </summary>
/// <remarks>
/// No real fsc fails without a location on demand, so <see cref="Snippets.StubFsc"/> stands in:
/// it exits 1 with an unlocated error whenever a spliced <c>Snippet.fs</c> is in the argv, and
/// compiles the original sources cleanly.
/// </remarks>
public class ProbeExitTests
{
    private const string Source = """
        namespace Probe

        module A =
            let step (n: int) = n + 1
        """;

    [Test]
    public async Task A_failed_probe_with_no_located_error_bails_to_pass_through()
    {
        var stub = Snippets.StubFsc("Snippet.fs", """(eprintfn "error FS0193: internal error"; 1)""");
        var r = Snippets.RunWrapper(Source, extraEnv: new()
        {
            ["MUTATO_FSHARP_NO_FRONTRUN"] = "1",
            ["MUTATO_REAL_FSC"] = stub,
        });
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        var bail = r.Log.SingleOrDefault(l => l.Contains("BAIL to pass-through"))
            ?? throw new InvalidOperationException($"a failed probe read as clean:\n{dump}");
        await Assert.That(bail).Contains("unlocated compile failure: fsc exited 1").Because(dump);
        await Assert.That(bail).Contains("error FS0193: internal error").Because(dump);

        var rec = r.Recovery ?? throw new InvalidOperationException(dump);
        await Assert.That(rec.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(r.Catalog).DoesNotContain("Snippet.fs").Because(
            $"a catalog for an assembly that never builds:\n{dump}");

        // Pass-through hands the stub the original sources, which it compiles.
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }
}
