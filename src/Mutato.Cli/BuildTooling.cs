using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato;

namespace Mutato.Cli;

// MSBuild + csc plumbing for the mutate pipeline: locate the running SDK's real csc,
// resolve the bundled csc-mutato wrapper, read project properties, and drive plain /
// instrumented builds. Instrumentation runs the target project's compile through
// csc-mutato — a type-aware Roslyn schemata rewrite, so the real compiler emits the
// mutants and the IL is valid by construction — and returns the emitted mutant catalog.
public sealed class BuildTooling
{
    readonly string dotnet;
    readonly string cscDll;
    readonly string wrapperExe;
    // F# front-end (fsc-mutato), resolved softly: null on an SDK without the FSharp
    // toolset or a dev layout without the wrapper — C#-only runs must not care.
    readonly string? fscDll;
    readonly string? fscWrapperDll;
    readonly bool numericLiterals;
    readonly bool dataDetail;
    readonly string gatedOps;
    readonly bool includeGenerated;
    // Only decides whether live build progress is attached at all — see BuildProgress, which is
    // interactive-only. Mirrors RunUi.Create's rule so both halves of a run agree on plainness.
    readonly bool plain;
    // Every child `dotnet` (build / msbuild / --version) runs with this as its working
    // directory — the TARGET repo's tree — so global.json resolves the SAME SDK the real
    // build would, regardless of where mutato itself was launched from. Without it, running
    // mutato from a dir whose global.json pins an older SDK made the child build inherit that
    // SDK and fail to even evaluate a newer TFM the target declares (SuperLinq net11.0 →
    // NETSDK1045), and could feed the wrong Roslyn csc to the wrapper (CS9057).
    readonly string projectDir;
    // Redirects every build AND every property read into a private output tree (see
    // IsolationProps). Empty when --shared-output opts back out.
    readonly string[] isolation;

    public BuildTooling(string projectDir, string? wrapperOverride, bool numericLiterals, bool dataDetail, string gatedOps, bool includeGenerated, bool plain, bool sharedOutput = false)
    {
        this.projectDir = projectDir;
        (dotnet, cscDll) = FindCsc(projectDir);
        wrapperExe = ResolveWrapper(wrapperOverride);
        // The real fsc ships in the SAME SDK as the resolved csc (<sdk>/FSharp/fsc.dll),
        // so deriving it keeps both compilers pinned to one SDK by construction.
        var fsc = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(cscDll)!)!)!, "FSharp", "fsc.dll");
        fscDll = File.Exists(fsc) ? fsc : null;
        // fsc-mutato is a plain managed dll (the Fsc task launches DotnetFscCompilerPath
        // as `dotnet <dll>` — no apphost needed), bundled beside the CLI like csc-mutato.
        var fscWrapper = Path.Combine(
            wrapperOverride is not null && Directory.Exists(wrapperOverride) ? wrapperOverride : AppContext.BaseDirectory,
            "fsc-mutato.dll");
        fscWrapperDll = File.Exists(fscWrapper) ? fscWrapper : null;
        this.numericLiterals = numericLiterals;
        this.dataDetail = dataDetail;
        this.gatedOps = gatedOps;
        this.includeGenerated = includeGenerated;
        this.plain = plain;
        isolation = sharedOutput ? [] : IsolationProps(projectDir);
    }

    // A mutato build emits MUTANTS. They must never land where the target's normal build
    // output lives, because nothing downstream can tell them apart: mutato rewrites sources
    // into a scratch copy, so the real .cs timestamps never move, and CscToolPath/CscToolExe are
    // not tracked compile inputs — so from MSBuild's view NOTHING changed. The mutated dll is
    // simply newer than every input, the next `dotnet build` is a legitimate no-op, and the
    // mutants persist until something forces a recompile. A later Debug `pack`/`publish` then
    // ships them (verified: the nupkg carried the mutated assembly byte-for-byte). They are
    // inert — ActiveId 0 = original behaviour, ids start at 1 — but they carry a 2.5x size
    // bloat, a Sel/Hit call at every mutation point, and an env var (MUTANT_ACTIVE_ID) that
    // switches them on. Cheap to avoid, invisible if not.
    //
    // There is no cache-busting lever that fixes this, because the incremental check is
    // CORRECT — the inputs really are identical. So don't share the directory. Relative
    // paths resolve per project directory and global properties flow across ProjectReference,
    // so the whole graph relocates to its own obj/mutato + bin/mutato. This also stops mutato
    // trashing the user's incremental state: their Debug obj/ is left intact, so the next real
    // build is a no-op instead of the full rebuild our --no-incremental used to force.
    //
    // Overriding both base paths also wins cleanly over UseArtifactsOutput repos (verified:
    // artifacts/ untouched, no NETSDK warning), so this stays a single code path. ArtifactsPath
    // was the tidier-looking knob but is NOT usable here: a repo that sets its own BaseOutputPath
    // silently BEATS it (verified — output went to the repo's path, no warning), and an isolation
    // mechanism that can fail silently is the very thing we're removing. Global properties can't
    // be reassigned by a project, so the base-path pair always wins.
    //
    // The catch: the SDK derives its default-glob excludes FROM these paths
    // (DefaultItemExcludes gets "$(BaseOutputPath)/**;$(BaseIntermediateOutputPath)/**"), so
    // relocating them un-excludes the target's REAL obj/ — and a previous normal build's stale
    // obj/Debug/**/*.AssemblyInfo.cs then gets globbed into our compile as duplicate assembly
    // attributes (CS0579). Re-add the excludes through CustomBeforeMicrosoftCommonProps, which
    // is imported early enough to be seen by the glob and APPENDS rather than replaces, so every
    // SDK/user exclude survives. (Setting DefaultItemExcludes globally instead would clobber the
    // SDK's own list, including the hidden-directory exclusion.)
    static string[] IsolationProps(string projectDir)
    {
        // Lives inside the (already git-ignored, now glob-excluded) mutato output tree, so
        // `git clean` / deleting obj/ disposes of it with everything else.
        var dir = Path.Combine(projectDir, "obj", "mutato");
        Directory.CreateDirectory(dir);
        var props = Path.Combine(dir, "mutato.build.props");
        // A target repo already using this hook would have its own file overridden. That is
        // rare, and fails LOUDLY (a build error) rather than silently mis-isolating; --shared-output
        // is the escape hatch. Written only when the content differs: an imported props file is
        // part of $(MSBuildAllProjects), i.e. a tracked input of every target — rewriting it
        // per run would mark the WHOLE graph stale and defeat cross-run incrementality.
        WriteIfChanged(props, """
            <!-- Generated by mutato. Re-adds the default-item excludes that relocating
                 BaseIntermediateOutputPath/BaseOutputPath would otherwise drop. -->
            <Project>
              <PropertyGroup>
                <DefaultItemExcludes>$(DefaultItemExcludes);bin/**;obj/**</DefaultItemExcludes>
              </PropertyGroup>
            </Project>
            """);

        return
        [
            "/p:BaseIntermediateOutputPath=obj/mutato/",
            "/p:BaseOutputPath=bin/mutato/",
            $"/p:CustomBeforeMicrosoftCommonProps={props}",
        ];
    }

    static void WriteIfChanged(string path, string content)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == content)
            {
                return;
            }
        }
        catch (IOException) { /* unreadable -> just rewrite */ }

        File.WriteAllText(path, content);
    }

    // The stamp for the cross-run instrumentation cache (see InstrumentCache): every input
    // that shapes the mutant set but is INVISIBLE to MSBuild's incremental check. Sources,
    // references and compile options are deliberately absent — MSBuild already tracks those,
    // and re-tracking them here would just be a second, worse implementation of its check.
    // The engine is captured by content (a SHA-256 of csc-mutato.dll, which embeds the
    // injected runtime source) so a dev-loop rebuild busts the cache without a version bump;
    // the stamp is stored verbatim, not hashed, so `cat obj/mutato/instrument.stamp` answers
    // "why did the cache bust".
    public InstrumentCache CreateCache(string proj, string projTf, string? typeFilter, string? fileFilter, string? sinceDigest, string outFileName)
    {
        if (isolation.Length == 0)
        {
            return InstrumentCache.Disabled();
        }

        proj = CanonicalFullPath(proj);
        var stamp = string.Join("\n",
            "format: 1",
            $"mutato: {Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}",
            $"engine: {EngineHash()}",
            $"csc: {cscDll}",
            $"project: {proj}",
            $"tf: {projTf}",
            $"only: {outFileName}",
            $"filter: {typeFilter}",
            $"files: {fileFilter}",
            // The --since changed-file SET (not ranges — those filter CLI-side per run).
            // Same worktree diffed against a different ref changes the set with no source
            // mtime moving, which MSBuild's check can never see; the stamp must.
            $"since: {sinceDigest}",
            $"flags: numeric={numericLiterals} data={dataDetail} gated={gatedOps} generated={includeGenerated}",
            "");
        return new InstrumentCache(Path.Combine(Path.GetDirectoryName(proj)!, "obj", "mutato"), stamp);
    }

    // The wrapper's managed assembly beside the apphost; hash the apphost itself only if
    // the dll is somehow absent (then any layout change still busts the cache).
    string EngineHash()
    {
        var dll = Path.ChangeExtension(wrapperExe, ".dll");
        using var s = File.OpenRead(File.Exists(dll) ? dll : wrapperExe);
        var csc = Convert.ToHexString(SHA256.HashData(s));
        if (fscWrapperDll is null)
        {
            return csc;
        }

        // The F# front-end shapes F# targets' mutant sets the same way — a dev-loop
        // rebuild of fsc-mutato must bust the cache too.
        using var f = File.OpenRead(fscWrapperDll);
        return csc + "+" + Convert.ToHexString(SHA256.HashData(f));
    }

    /// <summary>Whether a path lies inside the private tree mutato builds into. The two-step
    /// path swaps the instrumented target into the TEST directory, and an explicit --tests /
    /// --target can point that at output mutato didn't produce — the one route by which a
    /// mutant can still reach a directory the user's toolchain reads.</summary>
    public bool IsInIsolatedOutput(string path) =>
        isolation.Length > 0
        && path.Replace('\\', '/').Contains("/bin/mutato/", StringComparison.Ordinal);

    static void Say(string s) => Console.WriteLine(s);

    /// <summary>Which compiler wrapper instruments this target — purely presentational.</summary>
    public static string WrapperNameFor(string proj) =>
        proj.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ? "fsc-mutato" : "csc-mutato";

    // The wrapper drops generated files by default and records them in a sidecar next to
    // the mutant catalog; surface the count as a run-summary one-liner (the per-file list
    // stays in the verbose [csc-mutato] log). No sidecar = nothing skipped. For a persisted
    // cache the sidecar is NOT consumed here: like the catalog it persists beside the stamp,
    // so a run that reuses the instrumented build still reports the same skip summary (the
    // wrapper resets it on every rewrite and InstrumentCache.Invalidate deletes it on a stamp
    // bust, so it can never outlive the build it describes). For the disabled cache the
    // catalog is a per-run temp with no reusing run to serve, so delete the sidecar after
    // reporting rather than leaking one per run.
    public static void ReportSkippedGenerated(string catFile, bool persisted = true)
    {
        var sidecar = catFile + ".generated";
        if (!File.Exists(sidecar))
        {
            return;
        }

        var count = File.ReadAllLines(sidecar).Count(l => l.Trim().Length > 0);
        if (count > 0)
        {
            Say($"  skipped {count} generated file(s) — --include-generated to mutate them");
        }

        if (!persisted)
        {
            TryDelete(sidecar);
        }
    }

    // NuGet keys the restore graph by project full path. Hand `dotnet build` an entry
    // project whose path still contains a symlinked directory (macOS: /tmp -> /private/tmp,
    // TMPDIR under /var -> /private/var) and the graph splits identity: the entry project
    // keeps the symlinked path while the ProjectReference walk registers the referenced
    // projects under their RESOLVED paths. The closure join then misses, and the referenced
    // projects' PackageReferences silently stop flowing transitively — the compile fails with
    // a phantom CS0234/CS0246 on types that only arrive through the reference (or worse,
    // builds without them). MSBuild's own P2P build is identity-insensitive, so the direct
    // assembly reference still works and the failure looks impossible. Resolve every
    // symlinked component up front so each path handed to MSBuild is the real one. (#23)
    public static string CanonicalFullPath(string path)
    {
        path = Path.GetFullPath(path);
        try
        {
            var root = Path.GetPathRoot(path)!;
            var cur = root;
            foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, part);
                var resolved = Directory.Exists(cur)
                    ? Directory.ResolveLinkTarget(cur, returnFinalTarget: true)
                    : File.Exists(cur) ? File.ResolveLinkTarget(cur, returnFinalTarget: true) : null;
                if (resolved is not null)
                {
                    cur = resolved.FullName;
                }
            }

            return cur;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return path;   // best-effort: an unresolvable link is the caller's not-found error
        }
    }

    // Instrumentation: build the target project through the csc wrapper, which does a
    // type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
    // assembly references the real Mutato.Runtime (shared ActiveId/Hit state), so the
    // coverage / warm / cold / report pipeline all key off the same mutant ids.
    public IReadOnlyList<Mutant> InstrumentFromSource(string proj, string projTf, string? typeFilter, string? fileFilter, GitScope? sinceScope, string outTarget, string outFileName)
    {
        var cache = CreateCache(proj, projTf, typeFilter, fileFilter, sinceScope?.FileSetDigest, outFileName);
        var catFile = cache.CatalogPath;
        Say($"  source-rewrite: building {Path.GetFileName(proj)} ({projTf}) via {WrapperNameFor(proj)} …");
        var bsw = Stopwatch.StartNew();
        var env = new Dictionary<string, string>
        {
            ["MUTATO_CATALOG"] = catFile,
            // Scope the rewrite to the target assembly — MSBuild flows CscToolPath to
            // dependency projects too, and their mutants would be phantoms (baked into
            // assemblies the runner never swaps in).
            ["MUTATO_ONLY"] = outFileName,
        };
        if (typeFilter is not null)
        {
            env["MUTATO_FILTER"] = typeFilter;
        }

        if (fileFilter is not null)
        {
            env["MUTATO_FILES"] = fileFilter;
        }

        if (sinceScope is not null)
        {
            env["MUTATO_SINCE_FILES"] = sinceScope.WriteFileListTempFile();
        }

        if (numericLiterals)
        {
            env["MUTATO_NUMERIC"] = "1";
        }

        if (dataDetail)
        {
            env["MUTATO_DATA_DETAIL"] = "1";
        }

        if (gatedOps.Length > 0)
        {
            env["MUTATO_GATED"] = gatedOps;
        }

        if (includeGenerated)
        {
            env["MUTATO_INCLUDE_GENERATED"] = "1";
        }

        // Stamp matches -> build incrementally and let MSBuild's up-to-date check decide
        // whether the target recompiles (an unchanged target reuses the instrumented obj
        // assembly and the persisted catalog; a changed one rewrites both via the wrapper).
        // Stamp differs -> the whole graph recompiles, exactly the pre-cache behaviour.
        if (!cache.CanReuse)
        {
            cache.Invalidate();
        }

        var catBefore = File.Exists(catFile) ? File.GetLastWriteTimeUtc(catFile) : default;
        BuildViaWrapper(proj, projTf, env, noIncremental: !cache.CanReuse);
        ReportSkippedGenerated(catFile, cache.Persisted);

        // Copy the freshly-built instrumented assembly over the test dir's copy.
        var built = GetProp(proj, projTf, "TargetPath");
        File.Copy(built, outTarget, overwrite: true);
        var builtPdb = Path.ChangeExtension(built, ".pdb");
        if (File.Exists(builtPdb))
        {
            File.Copy(builtPdb, Path.ChangeExtension(outTarget, ".pdb"), overwrite: true);
        }

        var catalog = LoadCatalog(catFile);
        cache.Commit();
        var reused = cache.CanReuse && File.GetLastWriteTimeUtc(catFile) == catBefore;
        Say(reused
            ? $"  build up-to-date in {bsw.Elapsed.TotalSeconds:F1}s — reused instrumented {outFileName} + mutant catalog -> {Path.GetFileName(outTarget)}"
            : $"  instrumented in {bsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}");

        return catalog;
    }

    public static IReadOnlyList<Mutant> LoadCatalog(string catFile)
    {
        var raw = JsonSerializer.Deserialize<List<WrapMutant>>(File.ReadAllText(catFile))!;
        return raw.Select(w => new Mutant
        {
            Id = w.Id,
            DeclaringType = w.DeclaringType,
            MethodName = w.MethodName,
            Operator = w.Category,
            Symbol = w.Symbol,
            Replacement = w.Replacement,
            IsData = w.Data,
            Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
        }).ToList();
    }

    // Plain (incremental) build — used for the TEST project, which is never instrumented.
    public void Build(string proj, string projTf)
    {
        var errFile = Path.GetTempFileName();
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = projectDir };
        foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf, ErrorsOnlyLogger(errFile) }.Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        using var progress = BuildProgress.Start(plain);
        if (progress is not null)
        {
            psi.ArgumentList.Add(progress.LoggerArgument);
        }

        var bp = Process.Start(psi)!;
        progress?.Attach(bp);
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        bp.WaitForExit();
        if (bp.ExitCode != 0)
        {
            // Give the terminal back before anything else prints: neither of these paths returns.
            progress?.Dispose();
            AbortedOrFail(proj, bp.ExitCode, bout.Result, berr.Result, errFile, progress);
        }

        TryDelete(errFile);
    }

    // Ctrl-C during the build is a user decision, not a build failure — FailBuild's "here is why
    // your build broke" banner would be actively misleading. Same exit code as the sweep's abort.
    static void AbortedOrFail(string proj, int exitCode, string stdout, string stderr, string errorsFile, BuildProgress? progress)
    {
        if (progress is { Aborted: true })
        {
            TryDelete(errorsFile);
            Console.WriteLine("  build aborted.");
            Environment.Exit(130);
        }

        FailBuild(proj, exitCode, stdout, stderr, errorsFile);
    }

    // One MSBuild invocation with csc redirected through csc-mutato. The wrapper's
    // behaviour (mutate / passthrough) is controlled entirely by env vars.
    // noIncremental forces every project in the graph to recompile — needed when
    // building the TARGET project alone (its up-to-date obj would skip Csc and yield
    // no mutants); the single-pass tests build instead forces just the target by
    // deleting its obj assembly, keeping the rest of the graph incremental. Both
    // forcings apply only when the instrument stamp missed — on a stamp match the
    // build runs plainly incremental and an unchanged target skips Csc on purpose
    // (the persisted catalog stands in for the wrapper's output; see InstrumentCache).
    public void BuildViaWrapper(string proj, string projTf, Dictionary<string, string> extraEnv, bool noIncremental)
    {
        var errFile = Path.GetTempFileName();
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = projectDir };
        foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf,
            $"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}", "/p:CscToolExe=" + Path.GetFileName(wrapperExe),
            "/p:UseSharedCompilation=false",
            // A mutato build is private and non-authoritative: it only has to compile to valid
            // IL and run. Analyzer/code-style feedback on it is meaningless, and a repo that runs
            // TreatWarningsAsErrors is one newer-SDK analyzer-severity bump away from a build that
            // fails on style rules its own CI never flagged — e.g. an SDK with no global.json to
            // pin it, where latest-recommended turns IDE0008/IDE0300 into warnaserror across the
            // WHOLE build (Dekaf). The wrapper already neutralises this on the instrumented target
            // (via /warnaserror- + a severity=none analyzerconfig), but the test project and its
            // sibling deps build unrewritten and would still brick. Demote at the MSBuild layer so
            // every project in the build is covered; a global /p: overrides project-set values.
            // Real compiler errors (CSxxxx) still fail; source generators still run.
            // Note: analyzers/generators still RUN (generators share the analyzer pipeline and
            // may emit symbols the compile needs) — only their power to fail the build is removed.
            "/p:TreatWarningsAsErrors=false", "/p:EnforceCodeStyleInBuild=false",
            "/p:CodeAnalysisTreatWarningsAsErrors=false",
            ErrorsOnlyLogger(errFile) }.Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        if (noIncremental)
        {
            psi.ArgumentList.Add("--no-incremental");
        }

        using var progress = BuildProgress.Start(plain);
        if (progress is not null)
        {
            psi.ArgumentList.Add(progress.LoggerArgument);
        }

        // F# targets: redirect the Fsc task the same way (the property is inert on
        // C#-only graphs; fsc-mutato scopes itself with the same MUTATO_ONLY env).
        // Value quoted like the SDK's own default — the task splices it into a command
        // line verbatim, and an install path can carry spaces.
        if (fscWrapperDll is not null && fscDll is not null)
        {
            psi.ArgumentList.Add($"/p:DotnetFscCompilerPath=\"{fscWrapperDll}\"");
            psi.Environment["MUTATO_REAL_FSC"] = fscDll;
        }

        psi.Environment["MUTATO_DOTNET_HOST"] = dotnet;
        psi.Environment["MUTATO_REAL_CSC"] = cscDll;
        // No MUTATO_RUNTIME: with it unset the wrapper INJECTS the runtime source into the
        // target (self-contained) rather than /reference-ing a shared Mutato.Runtime.dll.
        foreach (var (k, v) in extraEnv)
        {
            psi.Environment[k] = v;
        }

        var bp = Process.Start(psi)!;
        progress?.Attach(bp);
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        bp.WaitForExit();
        if (bp.ExitCode != 0)
        {
            // Give the terminal back before anything else prints: neither of these paths returns.
            progress?.Dispose();
            AbortedOrFail(proj, bp.ExitCode, bout.Result, berr.Result, errFile, progress);
        }

        TryDelete(errFile);
    }

    // MSBuild's own file logger, restricted to error diagnostics: MSBuild distills the
    // failure's actual errors (a compile break, a crashing build task, …) into this file,
    // formatted and locale-correct, so we don't scrape stdout to find the "why".
    static string ErrorsOnlyLogger(string file) => $"-flp:logfile={file};errorsonly";

    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { /* temp file; best-effort */ }
    }

    // Surface a failed child build legibly: a clear banner, the error diagnostics MSBuild
    // itself flagged, and a pointer to the full captured output parked on disk. A target that
    // simply won't build (its own compile error, a shallow-clone versioning task that throws,
    // …) then reads as such, instead of a wall of MSBuild output ending in a terse line.
    static void FailBuild(string proj, int exitCode, string stdout, string stderr, string errorsFile)
    {
        var full = (stdout + Environment.NewLine + stderr).TrimEnd();

        var logPath = Path.Combine(Path.GetTempPath(), $"mutato-build-{Path.GetFileNameWithoutExtension(proj)}-{Environment.ProcessId}.log");
        try { File.WriteAllText(logPath, full); } catch { logPath = ""; }

        var errors = "";
        try { errors = File.Exists(errorsFile) ? File.ReadAllText(errorsFile).Trim() : ""; } catch { /* fall back below */ }

        Console.Error.WriteLine();
        Console.Error.WriteLine($"── BUILD FAILED ──  {Path.GetFileName(proj)}  (exit {exitCode})");
        Console.Error.WriteLine();
        // The distilled errors when MSBuild produced any; otherwise the raw output, so a
        // failure that emits no error-level diagnostic is never silently swallowed.
        Console.Error.WriteLine(errors.Length > 0 ? errors : full);
        if (logPath.Length > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"  full build log: {logPath}");
        }

        Environment.Exit(1);
    }

    // A project's TFMs: TargetFramework (single) or TargetFrameworks (multi).
    public string[] DetectTfms(string proj)
    {
        var one = GetProp(proj, null, "TargetFramework");
        if (one.Length > 0)
        {
            return [one];
        }

        var many = GetProp(proj, null, "TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (many.Length == 0)
        {
            Console.Error.WriteLine($"could not detect a TargetFramework for {proj}");
            Environment.Exit(1);
        }
        return many;
    }

    // Parse a modern ".NETCoreApp" TFM (netN.M) into (major, minor); null for
    // netstandard/net4x/etc., which can't host the in-process warm worker.
    static (int, int)? Ver(string tfm)
    {
        var m = Regex.Match(tfm, @"^net(\d+)\.(\d+)$");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // Resolve which TFM of the TARGET to actually build/instrument. An explicit --tf (or
    // config tf) commonly names the *test* runtime (e.g. net10.0) — but the library under
    // test frequently maxes out below that (netstandard2.0;net8.0;net9.0 is typical), and
    // ProjectReference nearest-TFM negotiation then compiles it as, say, net9.0. Honour the
    // request only if the target genuinely produces it; otherwise fall back to the nearest
    // compatible target TFM (never a newer major than requested) so the obj path mutato
    // derives — and deletes to force re-instrumentation — matches what MSBuild really builds.
    // Without this, a warm-obj re-run derives a phantom obj/<requested-tf>/ path, can't delete
    // the real assembly, and the target's Csc is skipped as up-to-date -> "no mutant catalog".
    public string ResolveTargetTf(string[] targetTfms, string? requested, string? testsDll, string? pinned = null)
    {
        if (requested is null)
        {
            // No explicit --tf: honour the TFM the test's ProjectReference pins on the target
            // (over the library's max) so the obj path mutato derives matches what the test
            // actually consumes — a multi-target lib whose test pins the LOWER TFM otherwise
            // instruments the max, derives a phantom obj/<max>/ path, and the real (pinned) obj
            // assembly stays up-to-date -> the target's Csc is skipped -> "no mutant catalog" (#78).
            if (pinned is not null && targetTfms.Contains(pinned))
            {
                Say($"  honouring the TFM the test pins on the target: {pinned} " +
                    $"(target TFMs: {string.Join(";", targetTfms)})");
                return pinned;
            }
            return PickTf(targetTfms, testsDll);
        }

        if (targetTfms.Contains(requested))
        {
            return requested;
        }

        // Map the requested runtime major onto the newest target TFM that a host of that major
        // can load (major <= requested); else the newest modern TFM; else the first entry.
        var reqMajor = Ver(requested)?.Item1 ?? int.MaxValue;
        var actual = targetTfms.Where(t => Ver(t) is { } v && v.Item1 <= reqMajor).OrderBy(Ver).LastOrDefault()
                     ?? targetTfms.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault()
                     ?? targetTfms[0];
        Say($"  ! target has no {requested} build; instrumenting its nearest TFM {actual} " +
            $"(target TFMs: {string.Join(";", targetTfms)})");
        return actual;
    }

    // Pick which TFM to build: match the test assembly's runtime major when known,
    // else the newest modern (netN.M) entry, else the first.
    public string PickTf(string[] tfms, string? testsDll)
    {
        if (tfms.Length == 1)
        {
            return tfms[0];
        }

        // The warm host loads the test assembly AND the instrumented target IN-PROCESS on
        // THIS runtime (mutato is spawned as `dotnet exec Mutato.Cli.dll --worker`). A runtime
        // cannot load an assembly built for a newer major (net10 can't resolve net11's
        // System.Runtime). So never pick a TFM whose major exceeds the host runtime major —
        // e.g. a net11-preview SDK is installed but the picked TFM must stay <= net10.
        var hostMajor = Environment.Version.Major;
        var loadable = tfms.Where(t => Ver(t) is { } v && v.Item1 <= hostMajor).ToArray();
        if (loadable.Length > 0 && loadable.Length != tfms.Count(t => Ver(t) is not null))
        {
            var dropped = tfms.Where(t => Ver(t) is { } v && v.Item1 > hostMajor);
            Say($"  ! skipping TFM(s) newer than the net{hostMajor} host runtime: {string.Join(", ", dropped)}");
        }
        var pool = loadable.Length > 0 ? loadable : tfms;

        if (testsDll is not null && Path.ChangeExtension(testsDll, ".runtimeconfig.json") is { } rc && File.Exists(rc))
        {
            try
            {
                var ro = JsonNode.Parse(File.ReadAllText(rc))?["runtimeOptions"];
                var ver = ro?["framework"]?["version"]?.GetValue<string>()
                    ?? ro?["frameworks"]?[0]?["version"]?.GetValue<string>();
                if (ver is not null && int.TryParse(ver.Split('.')[0], out var major)
                    && pool.Where(t => Ver(t)?.Item1 == major).OrderBy(Ver).LastOrDefault() is { } match)
                {
                    return match;
                }
            }
            catch { /* fall through to newest */ }
        }

        return pool.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault() ?? pool[0];
    }

    public string GetProp(string proj, string? projTf, string name)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = projectDir };
        // The isolation properties must be on the property READS too, or TargetPath /
        // IntermediateOutputPath would report the target's normal obj/bin while the build
        // emitted into obj/mutato — the single-pass "force the target's Csc" delete would
        // miss, and the two-step instrumented-assembly copy would read a stale path.
        foreach (var a in new[] { "msbuild", proj, $"-getProperty:{name}", "-p:Configuration=Debug", "-nologo" }.Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        if (projTf is not null)
        {
            psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
        }

        var p = Process.Start(psi)!;
        var outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return outp;
    }

    // Several properties in ONE msbuild evaluation (~1s each, so batching matters).
    // With multiple -getProperty names msbuild prints JSON: {"Properties":{"A":"…"}}.
    public string[] GetProps(string proj, string? projTf, params string[] names)
    {
        var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = projectDir };
        foreach (var a in new[] { "msbuild", proj, $"-getProperty:{string.Join(',', names)}", "-p:Configuration=Debug", "-nologo" }.Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        if (projTf is not null)
        {
            psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
        }

        var p = Process.Start(psi)!;
        var outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        var props = JsonNode.Parse(outp)?["Properties"];
        return names.Select(n => props?[n]?.GetValue<string>() ?? "").ToArray();
    }

    // The csc-mutato wrapper ships beside the CLI (a project reference drops the apphost +
    // runtimeconfig into our output dir); --wrapper overrides for development.
    static string ResolveWrapper(string? overridePath)
    {
        var exe = OperatingSystem.IsWindows() ? "csc-mutato.exe" : "csc-mutato";
        var p = overridePath is null ? Path.Combine(AppContext.BaseDirectory, exe)
            : Directory.Exists(overridePath) ? Path.Combine(overridePath, exe) : overridePath;
        if (!File.Exists(p))
        {
            Console.Error.WriteLine($"csc-mutato not found: {p}");
            Environment.Exit(1);
        }
        return p;
    }

    // Locate the real csc that MSBuild will use for the target build:
    // <dotnet root>/sdk/<version>/Roslyn/bincore/csc.dll. We must match the SDK the target
    // dir actually resolves to (its global.json), NOT merely the machine-newest SDK — csc
    // and the analyzers MSBuild feeds it come from the same Roslyn, and a mismatch trips
    // CS9057 ("analyzer references a newer compiler than the currently running version").
    // That bites with side-by-side previews: `dotnet build` honours global.json (e.g.
    // rollForward to 11.0.100-preview.5, Roslyn 5.8) while a naive newest-scan can land on
    // preview.4 (Roslyn 5.7). So resolve the target's SDK version first and use its csc.
    static (string dotnet, string cscDll) FindCsc(string projectDir)
    {
        var roots = new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), "/usr/local/share/dotnet", "/usr/share/dotnet" }
            .Where(r => r is not null && Directory.Exists(r)).Select(r => r!).ToList();

        // The SDK version `dotnet` resolves from the TARGET repo's directory — this walks up
        // to its global.json, so it is exactly what the build (also run there) will use. Must
        // match the build's SDK: the wrapper hands these csc/analyzers to the same Roslyn.
        var pinned = ResolveSdkVersion(projectDir);
        foreach (var root in roots)
        {
            var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (pinned is not null && File.Exists(dn))
            {
                var csc = Path.Combine(root, "sdk", pinned, "Roslyn", "bincore", "csc.dll");
                if (File.Exists(csc))
                {
                    return (dn, csc);
                }
            }
        }

        // Fallback: newest installed SDK, prerelease-aware (a plain Version.Parse on the
        // numeric part alone ties all previews of a band and lets directory order decide).
        foreach (var root in roots)
        {
            var sdks = Path.Combine(root, "sdk");
            if (!Directory.Exists(sdks))
            {
                continue;
            }

            var csc = Directory.GetDirectories(sdks)
                .OrderBy(d => Path.GetFileName(d), SdkVersionComparer.Instance)
                .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).LastOrDefault(File.Exists);
            var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (csc is not null && File.Exists(dn))
            {
                return (dn, csc);
            }
        }
        throw new InvalidOperationException("could not locate real csc.dll under the .NET SDK");
    }

    // `dotnet --version` in the cwd → the SDK version resolved from the target's global.json
    // (or the machine default when there is none). Null if the query fails for any reason,
    // in which case FindCsc falls back to the newest installed SDK.
    static string? ResolveSdkVersion(string workingDir)
    {
        try
        {
            var psi = new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = workingDir };
            var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var outp = p.StandardOutput.ReadToEnd().Trim();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && outp.Length > 0 ? outp : null;
        }
        catch
        {
            return null;
        }
    }
}

// Orders .NET SDK folder names (e.g. "11.0.100-preview.5.26302.115") newest-last, treating a
// missing prerelease tag as the highest (GA > any preview) and comparing prerelease ordinals
// numerically so preview.5 sorts after preview.4 (and after preview.10 correctly, unlike an
// ordinal string compare).
sealed class SdkVersionComparer : IComparer<string>
{
    public static readonly SdkVersionComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        var (av, ap) = Split(a);
        var (bv, bp) = Split(b);
        var byBase = av.CompareTo(bv);
        if (byBase != 0)
        {
            return byBase;
        }

        // No prerelease (GA) outranks any prerelease of the same base version.
        if (ap.Count == 0 || bp.Count == 0)
        {
            return bp.Count.CompareTo(ap.Count);
        }

        for (var i = 0; i < Math.Max(ap.Count, bp.Count); i++)
        {
            if (i >= ap.Count)
            {
                return -1;
            }

            if (i >= bp.Count)
            {
                return 1;
            }

            var byPart = ap[i].CompareTo(bp[i]);
            if (byPart != 0)
            {
                return byPart;
            }
        }

        return 0;
    }

    static (Version, List<long>) Split(string? name)
    {
        name ??= "";
        var dash = name.IndexOf('-');
        var basePart = dash < 0 ? name : name[..dash];
        var pre = dash < 0 ? "" : name[(dash + 1)..];
        var ver = Version.TryParse(basePart, out var v) ? v : new Version(0, 0);
        // Compare only the numeric prerelease segments (preview, rc, … are equal-length labels
        // across a band, so their trailing ordinals decide); non-numeric labels contribute 0.
        var ordinals = pre.Length == 0
            ? new List<long>()
            : pre.Split('.').Select(s => long.TryParse(s, out var n) ? n : 0L).ToList();
        return (ver, ordinals);
    }
}

record WrapMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText, bool Data = false);
