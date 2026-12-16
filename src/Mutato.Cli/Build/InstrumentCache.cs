using Mutato.Cli.Infra;

namespace Mutato.Cli.Build;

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
// Without the stamp, an up-to-date obj next to a catalog from a previous run with DIFFERENT
// flags (e.g. a --filter run) would silently report the wrong mutant set.
//
// Disabled under --shared-output: in a shared tree an up-to-date obj may hold a NORMAL
// build's assembly, so reuse would be wrong by construction — the catalog then lives in
// a per-run temp file and every run forces the target's compile.
internal sealed class InstrumentCache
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

    InstrumentCache() => CatalogPath = RunTemp.Current.NewFile("catalog");

    /// <param name="compiled">The assembly the stamp vouches for (the target's obj assembly), when known. Compiled
    /// after the stamp was written means something built it without the wrapper's say: a run for another target of the
    /// same tests' graph recompiles this one plain whenever that graph's inputs change, and its stamp and catalog
    /// still read as current.</param>
    internal InstrumentCache(string cacheDir, string stamp, string configuration = BuildTooling.DefaultConfiguration,
        string? compiled = null)
    {
        Directory.CreateDirectory(cacheDir);
        // One stamp + catalog pair PER configuration: the instrumented assemblies of
        // Debug and Release already coexist in obj/mutato/<cfg>/, and a single shared pair
        // would make every switch back and forth re-instrument for nothing. Debug keeps
        // unsuffixed names. Siblings in
        // obj/mutato rather than a subdirectory: a premature obj/mutato/<cfg>/ would read
        // as "this target has built here before" to the up-to-date-skip warning.
        var suffix = Suffix(configuration);
        CatalogPath = Path.Combine(cacheDir, $"mutants{suffix}.json");
        stampPath = StampPath(cacheDir, configuration);
        this.stamp = stamp;
        try
        {
            CanReuse = File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp
                && File.Exists(CatalogPath) && new FileInfo(CatalogPath).Length > 0
                && !CompiledSince(compiled, stampPath);
        }
        catch (IOException)
        {
            // An unreadable stamp is a miss, not an error — the forced path always works.
        }
    }

    public static InstrumentCache Disabled() => new();

    static string Suffix(string configuration) =>
        string.Equals(configuration, BuildTooling.DefaultConfiguration, StringComparison.OrdinalIgnoreCase)
            ? "" : "." + configuration;

    /// <summary>Where a project's stamp for <paramref name="configuration"/> lives in its <paramref name="cacheDir"/>
    /// (obj/mutato): present when a run instrumented it as its target and nothing has invalidated that since.</summary>
    internal static string StampPath(string cacheDir, string configuration) =>
        Path.Combine(cacheDir, $"instrument{Suffix(configuration)}.stamp");

    // Commit writes the stamp after the build that compiled the assembly, so a stamp newer than its assembly is the
    // normal case; an assembly newer than its stamp came from a build after it. A missing assembly is no evidence:
    // MSBuild compiles it through the wrapper, which rewrites the catalog.
    static bool CompiledSince(string? compiled, string stampPath) =>
        compiled is not null && File.Exists(compiled)
        && File.GetLastWriteTimeUtc(compiled) > File.GetLastWriteTimeUtc(stampPath);

    /// <summary>Whether <paramref name="compiled"/> was compiled after the stamp that vouches for the catalog: read
    /// after a build that recorded no compile of the target, it means the build compiled it without the wrapper
    /// instrumenting it (an unreadable target list), and the catalog describes the build before. False with no stamp:
    /// a forced compile deleted it, and the catalog with it.</summary>
    public bool CompiledSinceStamp(string compiled) =>
        stampPath is not null && File.Exists(stampPath) && CompiledSince(compiled, stampPath);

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
            // Same reasoning for the recovery record: it describes the losses of the
            // build being invalidated, and a forced build that dies mid-way must not leave
            // one behind to be read as this run's.
            File.Delete(InstrumentationRecovery.PathFor(CatalogPath));
            // And the framework the catalog was written for, which goes with the catalog.
            File.Delete(TargetCompiles.FrameworkPathFor(CatalogPath));
            // And what the compile declared, which the selectors of a run reusing the catalog are checked against.
            File.Delete(DeclaredCode.PathFor(CatalogPath));
        }
        catch (IOException) { /* best-effort: a leftover catalog without a stamp is inert */ }

        // And the NuGet package files it left unmutated, on its own: the wrapper rewrites this record on every
        // compile anyway, so it must never cost the records above their cleanup, nor stop the forced rebuild.
        try
        {
            File.Delete(PackageSources.PathFor(CatalogPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
