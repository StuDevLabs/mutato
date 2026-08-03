using System.Security.Cryptography;

namespace Engine.Tests;

/// <summary>
/// Incident (#160): mutato passed the compiler's <c>/out:</c> through byte-identical, so
/// mutants were emitted into the target's REAL <c>obj/Debug</c> and <c>bin/Debug</c> — and
/// nothing downstream could tell them apart. mutato rewrites sources into a scratch copy, so
/// the original .cs timestamps never move, and CscToolPath/CscToolExe are not tracked compile
/// inputs; from MSBuild's view nothing changed, the mutated dll was simply newer than every
/// input, and the next <c>dotnet build</c> was a legitimate no-op. A later Debug
/// <c>pack</c>/<c>publish</c> then shipped the mutants — reproduced end to end, the nupkg
/// carried the mutated assembly byte-for-byte.
///
/// There is no cache-busting lever that fixes this, because the incremental check is CORRECT:
/// the inputs really are identical. The fix is not to share the directory — every mutato build
/// and every property READ is redirected into a private bin/mutato + obj/mutato tree.
///
/// This pins both halves: the user's real output is untouched, AND the instrumented assembly
/// really was produced somewhere else (so the first assertion can't pass vacuously).
/// </summary>
[NotInParallel("fixture-copy:OutputIsolation")]
public class OutputIsolationTests
{
    [Test]
    public async Task Mutato_never_writes_into_the_targets_real_build_output()
    {
        // A scratch copy: this test builds + hashes the fixture's REAL bin/obj, so it
        // gets its own tree and its own parallel lane.
        var fx = Harness.CopyFixture("KnownVerdicts", "output-isolation-fixture");
        var testsProj = Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj");

        // 1. A pristine build, exactly as the fixture's own CI would produce it.
        var build = Harness.DotNet(fx, "build", testsProj);
        await Assert.That(build.ExitCode == 0).IsTrue().Because("pristine build failed:\n" + build.Merged);

        // Every place a normal build deposits the target — the library's own obj and bin, and
        // the copy-local drop next to the tests. All three were contaminated before the fix.
        var pristine = new[]
        {
            Path.Combine(fx, "KnownVerdicts", "obj", "Debug", "net10.0", "KnownVerdicts.dll"),
            Path.Combine(fx, "KnownVerdicts", "bin", "Debug", "net10.0", "KnownVerdicts.dll"),
            Path.Combine(fx, "KnownVerdicts.Tests", "bin", "Debug", "net10.0", "KnownVerdicts.dll"),
        };
        foreach (var dll in pristine)
        {
            await Assert.That(File.Exists(dll)).IsTrue().Because("pristine build did not produce: " + dll);
        }
        var before = pristine.Select(Sha256).ToList();

        // 2. --baseline-only still performs the full single-pass instrumented build, so it
        // exercises the emission path without paying for a sweep.
        var r = Harness.MutateIn(fx,
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", testsProj,
            "--baseline-only");
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"--baseline-only exited {r.ExitCode}:\n" + r.Merged);

        // 3. The instrumented assembly exists in the private tree and is genuinely different —
        // without this the check below would pass for a run that mutated nothing at all.
        var instrumented = Harness.Instrumented(fx, "KnownVerdicts.Tests", "KnownVerdicts.dll");
        await Assert.That(File.Exists(instrumented)).IsTrue()
            .Because("no instrumented assembly in the isolated output tree: " + instrumented);
        await Assert.That(Sha256(instrumented)).IsNotEqualTo(before[2])
            .Because("the 'instrumented' assembly is byte-identical to the pristine one — "
                   + "this test would then prove nothing about isolation");

        // 4. The payoff: not one byte of the user's real build output moved.
        foreach (var (dll, hash) in pristine.Zip(before))
        {
            await Assert.That(Sha256(dll)).IsEqualTo(hash).Because(
                $"mutato modified the target's real build output ({dll}) — a later Debug "
              + "pack/publish would ship mutants (#160)");
        }
    }

    static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
