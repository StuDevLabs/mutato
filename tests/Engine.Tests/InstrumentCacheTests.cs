namespace Engine.Tests;

/// <summary>
/// Cross-run instrumentation cache: MSBuild's incremental check covers the inputs it can
/// see, and <c>obj/mutato/instrument.stamp</c> covers the ones it can't (the mutato engine
/// itself and the mutation flags flowing to the wrapper via env vars). While the stamp
/// matches, the target's compile is left to MSBuild's up-to-date check and the catalog
/// persisted at <c>obj/mutato/mutants.json</c> is reused — so a second unchanged run skips
/// re-instrumentation entirely. This pins all three edges:
///  - unchanged run  -> reuses the instrumented assembly + catalog (and says so),
///  - flag change    -> busts the stamp and re-instruments (the historical "stale catalog
///                      from a previous --filter run" silent poison),
///  - source edit    -> recompiles through the wrapper even though the stamp matches.
/// </summary>
public class InstrumentCacheTests
{
    const string Reused = "reused instrumented";

    static ProcResult Run(params string[] extra)
    {
        var fx = Harness.Fixture("KnownVerdicts");
        var args = new List<string>
        {
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--baseline-only", "--no-html",
        };
        args.AddRange(extra);
        return Harness.Mutate("KnownVerdicts", args.ToArray());
    }

    static string CatalogPath => Path.Combine(Harness.Fixture("KnownVerdicts"), "KnownVerdicts", "obj", "mutato", "mutants.json");

    [Test]
    public async Task Second_unchanged_run_reuses_the_instrumented_build_and_catalog()
    {
        Harness.CleanFixture("KnownVerdicts");

        var r1 = Run();
        await Assert.That(r1.ExitCode == 0).IsTrue().Because("first run failed:\n" + r1.Merged);
        await Assert.That(r1.StdOut).DoesNotContain(Reused)
            .Because("a cold run has nothing to reuse");
        await Assert.That(File.Exists(CatalogPath)).IsTrue()
            .Because("the catalog must persist in obj/mutato for the next run to reuse: " + CatalogPath);
        var catalogBytes = await File.ReadAllTextAsync(CatalogPath);
        var written = File.GetLastWriteTimeUtc(CatalogPath);

        var r2 = Run();
        await Assert.That(r2.ExitCode == 0).IsTrue().Because("second run failed:\n" + r2.Merged);
        await Assert.That(r2.StdOut).Contains(Reused)
            .Because("nothing changed between the runs, so the instrumented build must be reused:\n" + r2.Merged);
        await Assert.That(File.GetLastWriteTimeUtc(CatalogPath)).IsEqualTo(written)
            .Because("a reusing run must not rewrite the catalog");
        await Assert.That(await File.ReadAllTextAsync(CatalogPath)).IsEqualTo(catalogBytes)
            .Because("the reused catalog is byte-for-byte the first run's");
    }

    [Test]
    public async Task Changing_mutation_flags_busts_the_stamp_and_reinstruments()
    {
        Harness.CleanFixture("KnownVerdicts");

        var all = Run();
        await Assert.That(all.ExitCode == 0).IsTrue().Because("unfiltered run failed:\n" + all.Merged);

        // Same sources, so MSBuild alone would call the target up-to-date — only the stamp
        // knows the catalog on disk belongs to a DIFFERENT mutant set. Before the stamp this
        // was the silent poison the harness cleans fixtures to avoid: an up-to-date target
        // next to a stale catalog reported the wrong mutants without a whisper.
        var filtered = Run("--filter", "KnownVerdicts.Verdicts");
        await Assert.That(filtered.ExitCode == 0).IsTrue().Because("filtered run failed:\n" + filtered.Merged);
        await Assert.That(filtered.StdOut).DoesNotContain(Reused)
            .Because("--filter changes the mutant set, so the previous catalog must not be reused:\n" + filtered.StdOut);

        // And the reuse works per-stamp, not just on the first flags: repeat the filtered run.
        var again = Run("--filter", "KnownVerdicts.Verdicts");
        await Assert.That(again.ExitCode == 0).IsTrue().Because("repeat filtered run failed:\n" + again.Merged);
        await Assert.That(again.StdOut).Contains(Reused)
            .Because("an identical filtered re-run must reuse:\n" + again.StdOut);
    }

    [Test]
    public async Task Source_edit_recompiles_through_the_wrapper_despite_a_matching_stamp()
    {
        Harness.CleanFixture("KnownVerdicts");
        var source = Path.Combine(Harness.Fixture("KnownVerdicts"), "KnownVerdicts", "Verdicts.cs");
        var original = await File.ReadAllTextAsync(source);
        try
        {
            var r1 = Run();
            await Assert.That(r1.ExitCode == 0).IsTrue().Because("first run failed:\n" + r1.Merged);

            // A trailing comment: no mutant moves, but the compile input changed — MSBuild's
            // own check must re-drive the wrapper; a "reused" here would mean the cache
            // second-guesses MSBuild on inputs it already tracks.
            await File.WriteAllTextAsync(source, original + "\n// instrument-cache test touch\n");
            var r2 = Run();
            await Assert.That(r2.ExitCode == 0).IsTrue().Because("post-edit run failed:\n" + r2.Merged);
            await Assert.That(r2.StdOut).DoesNotContain(Reused)
                .Because("an edited source must re-instrument even though the stamp matches:\n" + r2.StdOut);
        }
        finally
        {
            await File.WriteAllTextAsync(source, original);
        }
    }
}
