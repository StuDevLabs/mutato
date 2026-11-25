namespace Mutato.Cli;

// Cross-run cache-bust ledger for the instrumented build. MSBuild's incremental check
// already covers every input it can see (sources, references, compile options, the
// project file itself) — but the mutants ALSO depend on inputs MSBuild does not track:
// the mutato engine (CscToolPath/CscToolExe are not compile inputs) and the mutation
// flags that flow to the wrapper via env vars. The stamp records exactly those untracked
// inputs, next to the persisted catalog in the target's obj/mutato tree:
//
//   stamp matches  -> leave the target's compile to MSBuild's own up-to-date check.
//                     Unchanged sources reuse the instrumented obj assembly and the
//                     persisted catalog outright (a second unchanged run skips
//                     re-instrumentation entirely); a source edit recompiles through
//                     the wrapper, which overwrites the catalog.
//   stamp differs  -> Invalidate() deletes the stamp AND the catalog up front — a
//                     forced build that dies mid-way must not leave a stale pair
//                     claiming validity — and the caller forces the target's compile.
//                     Commit() re-stamps only after the fresh catalog loaded.
//
// This also retires the historical poison the stamp exists for: an up-to-date obj next
// to a catalog from a previous run with DIFFERENT flags (e.g. a --filter run) silently
// reported the wrong mutant set.
//
// Disabled under --shared-output: in a shared tree an up-to-date obj may hold a NORMAL
// build's assembly, so reuse would be wrong by construction — the catalog then lives in
// a per-run temp file and every run forces the target's compile, exactly as before.
public sealed class InstrumentCache
{
    readonly string? stampPath;
    readonly string stamp = "";

    /// <summary>Where the wrapper writes (and a reusing run reads) the mutant catalog.</summary>
    public string CatalogPath
    {
        get;
    }

    /// <summary>Stamp on disk matches this run's untracked inputs and a non-empty catalog
    /// exists — the target's compile can be left to MSBuild's up-to-date check.</summary>
    public bool CanReuse
    {
        get;
    }

    /// <summary>True for the isolated cache whose catalog + sidecar persist in obj/mutato
    /// across runs; false for the disabled (--shared-output) variant, whose catalog is a
    /// per-run temp file that nothing reuses.</summary>
    public bool Persisted => stampPath is not null;

    InstrumentCache() => CatalogPath = Path.GetTempFileName();

    internal InstrumentCache(string cacheDir, string stamp, string configuration = BuildTooling.DefaultConfiguration)
    {
        Directory.CreateDirectory(cacheDir);
        // One stamp + catalog pair PER configuration (#389): the instrumented assemblies of
        // Debug and Release already coexist in obj/mutato/<cfg>/, and a single shared pair
        // would make every switch back and forth re-instrument for nothing. Debug keeps the
        // historical unsuffixed names, so the default layout does not move. Siblings in
        // obj/mutato rather than a subdirectory: a premature obj/mutato/<cfg>/ would read
        // as "this target has built here before" to the up-to-date-skip warning.
        var suffix = string.Equals(configuration, BuildTooling.DefaultConfiguration, StringComparison.OrdinalIgnoreCase)
            ? "" : "." + configuration;
        CatalogPath = Path.Combine(cacheDir, $"mutants{suffix}.json");
        stampPath = Path.Combine(cacheDir, $"instrument{suffix}.stamp");
        this.stamp = stamp;
        try
        {
            CanReuse = File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp
                && File.Exists(CatalogPath) && new FileInfo(CatalogPath).Length > 0;
        }
        catch (IOException)
        {
            // An unreadable stamp is a miss, not an error — the forced path always works.
        }
    }

    public static InstrumentCache Disabled() => new();

    public void Invalidate()
    {
        if (stampPath is null)
        {
            return;
        }

        try
        {
            File.Delete(stampPath);
            File.Delete(CatalogPath);
            // The generated-files sidecar describes the build being invalidated; without
            // this, flipping to --include-generated (which skips the wrapper's sidecar
            // reset) would re-report a stale skip count.
            File.Delete(CatalogPath + ".generated");
            // Same reasoning for the recovery record (#238): it describes the losses of the
            // build being invalidated, and a forced build that dies mid-way must not leave
            // one behind to be read as this run's.
            File.Delete(InstrumentationRecovery.PathFor(CatalogPath));
            // And the framework the catalog was written for (#605), which goes with the catalog.
            File.Delete(TargetCompiles.FrameworkPathFor(CatalogPath));
        }
        catch (IOException) { /* best-effort: a leftover catalog without a stamp is inert */ }
    }

    public void Commit()
    {
        if (stampPath is null)
        {
            return;
        }

        try
        {
            File.WriteAllText(stampPath, stamp);
        }
        catch (IOException) { /* next run simply misses and re-instruments */ }
    }
}
