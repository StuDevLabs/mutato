using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;

namespace Mutato.Cli.Build;

// MSBuild + csc plumbing for the mutate pipeline: locate the running SDK's real csc,
// resolve the bundled csc-mutato wrapper, read project properties, and drive plain /
// instrumented builds. Instrumentation runs the target project's compile through
// csc-mutato — a type-aware Roslyn schemata rewrite, so the real compiler emits the
// mutants and the IL is valid by construction — and returns the emitted mutant catalog.
internal sealed class BuildTooling
{
    readonly string dotnetHost;
    readonly Task<ResolvedToolset> toolset;
    readonly string wrapperExe;
    readonly string? fscWrapperDll;
    readonly string fscWrapperPath;
    // Only decides whether live build progress is attached at all — see BuildProgress, which is
    // interactive-only. Mirrors RunUi.Create's rule so both halves of a run agree on plainness.
    readonly bool plain;
    // Every child `dotnet` (build / msbuild / --version) runs with this as its working
    // directory — the TARGET repo's tree — so global.json resolves the SAME SDK the real
    // build would, regardless of where mutato itself was launched from. Otherwise a global.json
    // pinning an older SDK there fails a newer TFM (NETSDK1045) or feeds the wrapper the wrong
    // Roslyn csc (CS9057).
    readonly string projectDir;
    readonly TimeProvider time;
    readonly PropertyReads propertyReads;
    // Redirects every build AND every property read into a private output tree (see
    // IsolationProps). Empty when --shared-output opts back out.
    readonly string[] isolation;
    // Resolved user MSBuild properties (config + CLI overrides/unsets), and the command-line
    // arguments derived from them for builds (merged with DefaultBuildProperties) and evaluations.
    readonly IReadOnlyDictionary<string, string?> userBuildProperties;
    readonly string[] buildProps;
    readonly string[] evalProps;

    private sealed record ResolvedToolset(string Dotnet, string CscDll, string FscPath, string? FscDll);

    /// <summary>The MSBuild Configuration every build AND every property read runs under
    /// (--configuration, default Debug). One value for both, or TargetPath /
    /// IntermediateOutputPath would name the other configuration's output. Release exists for
    /// suites that are only green optimised (allocation / GC-lifetime / timing assertions),
    /// and so that `#if DEBUG` code the target never ships is not mutated and scored.</summary>
    public string Configuration
    {
        get;
    }

    /// <summary>Stable key for user-configured MSBuild properties (empty when none are set), for run-history setup
    /// scoping.</summary>
    public string BuildPropertiesKey => BuildPropertiesHash(userBuildProperties);

    /// <summary>A failed build throws <see cref="BuildFailedException"/> instead of printing its errors and ending the
    /// process: set while a run builds suites discovery found, which it can leave out.</summary>
    public bool FailSoft
    {
        get; set;
    }

    /// <summary>The run's Ctrl-C: kills a build under way. A Ctrl-C at a terminal reaches the build's process group too,
    /// but a signal sent to mutato's process alone (<c>kill -INT</c>) doesn't, and that build would run on to its
    /// end.</summary>
    public CancellationToken Abort
    {
        get; set;
    }

    /// <summary>The instrumentation records this run has said (<see cref="UnsaidRecoveryLines"/>): a target every suite
    /// reaches is read once per suite build, so each is said only once.</summary>
    internal HashSet<string> RecoverySaid
    {
        get;
    } = new(StringComparer.Ordinal);

    /// <summary>A build that failed under <see cref="FailSoft"/>: the project, MSBuild's first error, and where the full
    /// output was parked ("" when it couldn't be written).</summary>
    public sealed class BuildFailedException(string project, string firstError, string log) : Exception(
        $"build of {Path.GetFileName(project)} failed: {firstError}")
    {
        public string Project
        {
            get;
        } = project;
        public string FirstError
        {
            get;
        } = firstError;
        public string Log
        {
            get;
        } = log;
    }

    public const string DefaultConfiguration = "Debug";

    /// <summary>--configuration over the config file's key, else Debug. Blank counts as unset,
    /// not as a configuration: `-c ""` would hand MSBuild an empty one.</summary>
    public static string ResolveConfiguration(string? cli, string? config) =>
        new[] { cli, config }.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? DefaultConfiguration;

    public BuildTooling(string projectDir, string? wrapperOverride, bool plain, TimeProvider time,
        bool sharedOutput = false, string configuration = DefaultConfiguration,
        IReadOnlyDictionary<string, string?>? msbuildProperties = null)
    {
        this.time = time;
        this.projectDir = projectDir;
        Configuration = configuration;
        userBuildProperties = msbuildProperties ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        buildProps = BuildPropertyArgs(userBuildProperties);
        evalProps = EvalPropertyArgs(userBuildProperties);
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var roots = CandidateDotnetRoots(Environment.GetEnvironmentVariable, File.Exists);
        // The host we will interrogate and use for property reads right away; locating csc.dll
        // runs on a background task so it overlaps with the initial MSBuild property probes.
        dotnetHost = roots.Count > 0 ? Path.Combine(roots[0], hostName) : hostName;
        toolset = Task.Run(() => ResolveToolset(projectDir, roots, dotnetHost));
        propertyReads = new PropertyReads(ReadProps);
        wrapperExe = ResolveWrapper(wrapperOverride);
        // fsc-mutato is a plain managed dll (the Fsc task launches DotnetFscCompilerPath
        // as `dotnet <dll>` — no apphost needed), bundled beside the CLI like csc-mutato.
        var fscWrapper = Path.Combine(
            wrapperOverride is not null && Directory.Exists(wrapperOverride)
                ? wrapperOverride
                : AppContext.BaseDirectory,
            "fsc-mutato.dll");
        fscWrapperPath = fscWrapper;
        fscWrapperDll = File.Exists(fscWrapper) ? fscWrapper : null;
        this.plain = plain;
        isolation = sharedOutput ? [] : IsolationProps(projectDir);
    }

    ResolvedToolset Toolset() => toolset.GetAwaiter().GetResult();

    static ResolvedToolset ResolveToolset(string projectDir, List<string> roots, string host)
    {
        var (dotnet, cscDll) = FindCsc(projectDir, roots, host);
        // The real fsc ships in the SAME SDK as the resolved csc (<sdk>/FSharp/fsc.dll),
        // so deriving it keeps both compilers pinned to one SDK by construction.
        var fsc = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(cscDll)!)!)!,
            "FSharp",
            "fsc.dll");
        return new ResolvedToolset(dotnet, cscDll, fsc, File.Exists(fsc) ? fsc : null);
    }

    // A mutato build emits MUTANTS. They must never land where the target's normal build
    // output lives, because nothing downstream can tell them apart: mutato rewrites sources
    // into a scratch copy, so the real .cs timestamps never move, and CscToolPath/CscToolExe are
    // not tracked compile inputs — so from MSBuild's view NOTHING changed. The mutated dll is
    // simply newer than every input, the next `dotnet build` is a legitimate no-op, and the
    // mutants persist until something forces a recompile. A later Debug `pack`/`publish` then
    // ships them: inert at ActiveId 0, but bloated, with a IsActive/Hit call at every mutation
    // point and an env var (MUTANT_ACTIVE_ID) that switches them on.
    //
    // There is no cache-busting lever that fixes this, because the incremental check is
    // CORRECT — the inputs really are identical. So don't share the directory. Relative
    // paths resolve per project directory and global properties flow across ProjectReference,
    // so the whole graph relocates to its own obj/mutato + bin/mutato-<config>, and the user's own
    // obj/ keeps its incremental state.
    //
    // Overriding both base paths also wins cleanly over UseArtifactsOutput repos. ArtifactsPath is
    // NOT usable here: a repo that sets its own BaseOutputPath silently beats it. Global properties
    // can't be reassigned by a project, so the base-path pair always wins.
    //
    // The catch: the SDK derives its default-glob excludes FROM these paths
    // (DefaultItemExcludes gets "$(BaseOutputPath)/**;$(BaseIntermediateOutputPath)/**"), so
    // relocating them un-excludes the target's REAL obj/ — and a previous normal build's stale
    // obj/Debug/**/*.AssemblyInfo.cs then gets globbed into our compile as duplicate assembly
    // attributes (CS0579). Re-add the excludes through CustomBeforeMicrosoftCommonProps, which
    // is imported early enough to be seen by the glob and APPENDS rather than replaces, so every
    // SDK/user exclude survives. (Setting DefaultItemExcludes globally instead would clobber the
    // SDK's own list, including the hidden-directory exclusion.)
    //
    // One relative BaseIntermediateOutputPath also gives every project in a FOLDER the same restore
    // output, because MSBuildProjectExtensionsPath (project.assets.json, nuget.g.props/targets) defaults
    // to it, and relocating it forces a second NuGet restore even when the repo is already restored.
    // CustomBeforeDirectoryBuildProps sets a per-project fallback (obj/mutato/<project>/) right away
    // — so even if a repo's Directory.Build.props replaces CustomAfterDirectoryBuildProps, sibling
    // projects in one folder keep isolated restore paths — and chains mutato.restore.after.props onto
    // CustomAfterDirectoryBuildProps so it runs after Directory.Build.props and
    // UseArtifactsOutputPath.props, BEFORE Microsoft.Common.props defaults MSBuildProjectExtensionsPath
    // and imports nuget.g.props. When an existing restore is already on disk (artifacts/obj/<project>/
    // or a single-project folder's obj/), the after-hook replaces the fallback to reuse it without
    // touching build outputs; otherwise each project keeps its private obj/mutato/<project>/ restore
    // with NuGetAudit off.
    // RestoreOutputPath and ProjectAssetsFile follow MSBuildProjectExtensionsPath on their own.
    // Intermediate and bin output stay where they were: siblings already differ there by
    // project-named files, target framework or artifacts pivot.
    private const string IsolatedOutputPrefix = "bin/mutato-";

    internal static string[] IsolationProps(string projectDir)
    {
        // Lives inside the (already git-ignored, now glob-excluded) mutato output tree, so
        // `git clean` / deleting obj/ disposes of it with everything else.
        var dir = Path.Combine(projectDir, "obj", "mutato");
        Directory.CreateDirectory(dir);
        var props = Path.Combine(dir, "mutato.build.props");
        // Both files take over a hook as a global property, which shadows the repo's own value of it.
        // From the environment that value is still readable, so each file imports it in its place
        // (for CustomBeforeMicrosoftCommonProps, falling back to the SDK's default location, as
        // Microsoft.Common.props does). A relative value resolves against Microsoft.Common.props'
        // folder, as it would there, not against obj/mutato (Path.Combine keeps a rooted one as is).
        // A value from a Directory.Build.rsp or a Directory.Build.props can't be recovered this way:
        // ours replaces it outright, and --shared-output is the escape hatch.
        // Written only when the content differs: an imported props file is part of
        // $(MSBuildAllProjects), i.e. a tracked input of every target — rewriting it per run would
        // mark the WHOLE graph stale and defeat cross-run incrementality.
        WriteIfChanged(props, """
            <!-- Generated by mutato. Re-adds the default-item excludes that relocating
                 BaseIntermediateOutputPath/BaseOutputPath would otherwise drop, imports the
                 CustomBeforeMicrosoftCommonProps this file displaced, and routes only the
                 target project(s) through the compiler wrapper so every other project in the
                 graph compiles directly with the SDK's shared compiler. -->
            <Project>
              <PropertyGroup>
                <_MutatoDisplacedProps>$([System.Environment]::GetEnvironmentVariable('CustomBeforeMicrosoftCommonProps'))</_MutatoDisplacedProps>
                <_MutatoDisplacedProps Condition="'$(_MutatoDisplacedProps)' == ''">$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.Before.Microsoft.Common.props</_MutatoDisplacedProps>
                <_MutatoDisplacedProps>$([System.IO.Path]::Combine('$(MSBuildExtensionsPath)', '$(MSBuildToolsVersion)', '$(_MutatoDisplacedProps)'))</_MutatoDisplacedProps>
              </PropertyGroup>
              <Import Project="$(_MutatoDisplacedProps)" Condition="'$(_MutatoDisplacedProps)' != '$(MSBuildThisFileFullPath)' and Exists('$(_MutatoDisplacedProps)')" />
              <PropertyGroup>
                <DefaultItemExcludes>$(DefaultItemExcludes);bin/**;obj/**</DefaultItemExcludes>
              </PropertyGroup>
              <Target Name="_MutatoSelectWrapper" BeforeTargets="CoreCompile" Condition="'$(_MutatoWrapAssemblies)' != ''">
                <PropertyGroup Condition="$(_MutatoWrapAssemblies.Contains('|$(TargetFileName.ToLowerInvariant())|'))">
                  <CscToolPath Condition="'$(_MutatoCscToolPath)' != ''">$(_MutatoCscToolPath)</CscToolPath>
                  <CscToolExe Condition="'$(_MutatoCscToolExe)' != ''">$(_MutatoCscToolExe)</CscToolExe>
                  <UseSharedCompilation>false</UseSharedCompilation>
                  <DotnetFscCompilerPath Condition="'$(_MutatoFscCompilerPath)' != ''">&quot;$(_MutatoFscCompilerPath)&quot;</DotnetFscCompilerPath>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        var restore = Path.Combine(dir, "mutato.restore.props");
        WriteIfChanged(restore, """
            <!-- Generated by mutato. Imports any displaced CustomBeforeDirectoryBuildProps, sets a
                 per-project restore fallback (obj/mutato/<project>/) in case Directory.Build.props
                 replaces CustomAfterDirectoryBuildProps, and chains mutato.restore.after.props so
                 restore reuse runs after Directory.Build.props and UseArtifactsOutputPath.props. -->
            <Project>
              <PropertyGroup>
                <_MutatoDisplacedRestoreProps>$([System.Environment]::GetEnvironmentVariable('CustomBeforeDirectoryBuildProps'))</_MutatoDisplacedRestoreProps>
                <_MutatoDisplacedRestoreProps Condition="'$(_MutatoDisplacedRestoreProps)' != ''">$([System.IO.Path]::Combine('$(MSBuildExtensionsPath)', '$(MSBuildToolsVersion)', '$(_MutatoDisplacedRestoreProps)'))</_MutatoDisplacedRestoreProps>
              </PropertyGroup>
              <Import Project="$(_MutatoDisplacedRestoreProps)" Condition="'$(_MutatoDisplacedRestoreProps)' != '' and '$(_MutatoDisplacedRestoreProps)' != '$(MSBuildThisFileFullPath)'" />
              <PropertyGroup>
                <_MutatoFallbackExtPath Condition="'$(MSBuildProjectExtensionsPath)' == ''">$(BaseIntermediateOutputPath)$(MSBuildProjectName)/</_MutatoFallbackExtPath>
                <MSBuildProjectExtensionsPath Condition="'$(_MutatoFallbackExtPath)' != ''">$(_MutatoFallbackExtPath)</MSBuildProjectExtensionsPath>
                <CustomAfterDirectoryBuildProps Condition="'$(CustomAfterDirectoryBuildProps)' == ''">$(MSBuildThisFileDirectory)mutato.restore.after.props</CustomAfterDirectoryBuildProps>
                <CustomAfterDirectoryBuildProps Condition="'$(CustomAfterDirectoryBuildProps)' != '' and !$(CustomAfterDirectoryBuildProps.Contains('$(MSBuildThisFileDirectory)mutato.restore.after.props'))">$(CustomAfterDirectoryBuildProps);$(MSBuildThisFileDirectory)mutato.restore.after.props</CustomAfterDirectoryBuildProps>
              </PropertyGroup>
            </Project>
            """);
        var restoreAfter = Path.Combine(dir, "mutato.restore.after.props");
        WriteIfChanged(restoreAfter, """
            <!-- Generated by mutato. Reuses an existing NuGet restore (artifacts/obj/<project>/ or a
                 single-project folder's obj/) when already present so builds avoid a redundant second
                 restore without touching the user's build outputs; otherwise keeps each project's
                 private restore output inside obj/mutato/<project>/ with NuGetAudit disabled. -->
            <Project>
              <PropertyGroup Condition="'$(MSBuildProjectExtensionsPath)' == '' or ('$(_MutatoFallbackExtPath)' != '' and '$(MSBuildProjectExtensionsPath)' == '$(_MutatoFallbackExtPath)')">
                <_MutatoOrigExtPath Condition="'$(UseArtifactsOutput)' == 'true' and '$(ArtifactsPath)' != '' and '$(IncludeProjectNameInArtifactsPaths)' == 'true'">$(ArtifactsPath)/obj/$(ArtifactsProjectName)/</_MutatoOrigExtPath>
                <_MutatoOrigExtPath Condition="'$(_MutatoOrigExtPath)' == '' and '$(UseArtifactsOutput)' != 'true' and $([System.IO.Directory]::GetFiles('$(MSBuildProjectDirectory)', '*.*proj').Length) == 1">$(MSBuildProjectDirectory)/obj/</_MutatoOrigExtPath>
                <_MutatoReuseRestore Condition="'$(_MutatoOrigExtPath)' != '' and Exists('$(_MutatoOrigExtPath)project.assets.json') and Exists('$(_MutatoOrigExtPath)$(MSBuildProjectFile).nuget.g.props')">true</_MutatoReuseRestore>
                <MSBuildProjectExtensionsPath Condition="'$(_MutatoReuseRestore)' == 'true'">$(_MutatoOrigExtPath)</MSBuildProjectExtensionsPath>
                <MSBuildProjectExtensionsPath Condition="'$(_MutatoReuseRestore)' != 'true'">$(BaseIntermediateOutputPath)$(MSBuildProjectName)/</MSBuildProjectExtensionsPath>
                <NuGetAudit Condition="'$(_MutatoReuseRestore)' != 'true'">false</NuGetAudit>
              </PropertyGroup>
            </Project>
            """);
        return
        [
            "/p:BaseIntermediateOutputPath=obj/mutato/",
            // No trailing slash on purpose: a global property can't be re-slashed by the SDK, so
            // OutputPath composes to bin/mutato-Debug/<tfm>, the same DEPTH as bin/Debug/<tfm>. A
            // test that walks up from its output directory to find a fixture keeps working.
            "/p:BaseOutputPath=" + IsolatedOutputPrefix,
            $"/p:CustomBeforeMicrosoftCommonProps={props}",
            $"/p:CustomBeforeDirectoryBuildProps={restore}",
        ];
    }

    // A build step that hardcodes bin/$(Configuration) instead of $(OutDir) can't follow the
    // redirect, so on a fresh clone the build fails on a file that only mutato's tree holds, and
    // a plain `dotnet build` first makes it pass. Say so when
    // the errors name a missing bin/<config>/ path whose bin/mutato-<config>/ counterpart exists:
    // that shape is the redirect's doing, not the target's. Building the tool project normally is
    // safe (no wrapper, so no mutants), but mutato leaves the user's own output to the user.
    // The command it suggests is a plain build of <paramref name="builtProject"/>, the project whose
    // build failed, rather than of each project the errors name: MSBuild stops at the first missing
    // file, so naming only those takes one rerun per file. One plain
    // build of the project mutato built writes the output of every project it references; an owner
    // outside that graph is still named on its own.
    internal static string? OutputRedirectHint(string buildErrors, string configuration, string relativeTo,
        string? builtProject = null, bool? ignoreCase = null)
    {
        var missing = MissingRedirectedOutput(buildErrors.Split('\n'), configuration, ignoreCase);
        if (missing.Count == 0)
        {
            return null;
        }

        var (builds, outside) = PlainBuilds(missing.Select(x => x.Owner), configuration, relativeTo, builtProject);
        return string.Join(Environment.NewLine,
        [
            $"  hint: the build looked for output under bin/{configuration}/ that isn't there:",
            .. missing.Select(x => "    " + Path.GetRelativePath(relativeTo, x.Path)),
            $"  mutato builds every project into {IsolatedOutputPrefix}{configuration}/ instead, so mutants never reach",
            "  your real build output, and a build step that hardcodes bin/$(Configuration) can't follow it.",
            builtProject is null
                ? "  Build it normally once, then rerun mutato:"
                : outside > 0
                    ? $"  Build these normally once, in order ({Path.GetFileName(builtProject)}, last, writes the bin/{configuration}/"
                    + " output of every project it references), then rerun mutato:"
                    : $"  Build {Path.GetFileName(builtProject)} normally once, which writes the bin/{configuration}/ output of"
                    + " every project it references, then rerun mutato:",
            .. builds.Select(b => "    " + b),
            // A build-time input: a project can copy another's bin/$(Configuration) output as Content for the tests to
            // run. The plain build makes the copy, so what the tests run from it is never mutated.
            $"  What the build takes from bin/{configuration}/ is then your own, unmutated build: a test that runs that copy",
            "  runs none of that project's mutants.",
        ]);
    }

    /// <summary>The paths under a project's bin/&lt;config&gt;/ that <paramref name="lines"/> name, that aren't there,
    /// and whose bin/mutato-&lt;config&gt;/ counterpart is: the redirect's doing, not the project's. Each
    /// with the folder that owns it and the counterpart, in the order first named, once each.</summary>
    /// <param name="fallbackBase">Where a relative path resolves on a line that names no project or file to resolve it
    /// against: a test process's working directory, for a failure that names a process or file as the test gave it.
    /// </param>
    internal static IReadOnlyList<(string Path, string Owner, string Ours)> MissingRedirectedOutput(
        IEnumerable<string> lines, string configuration, bool? ignoreCase = null, string? fallbackBase = null)
    {
        // A path may hold spaces ("My Repo/…", "Code Gen.dll") and share a quoted command with
        // other paths, so no pattern can say where it starts or ends. Try each path start before a
        // bin/<config>/ segment and each word end after it; the filesystem picks the one meant. A
        // path that opens a quote ends only at the closing quote. A relative path (a Copy task names
        // its source item as written) resolves against the project MSBuild names in the line's
        // trailing brackets, else against the file the diagnostic came from; it may itself open at
        // bin/ ("bin/Debug/…" in a project's own copy step).
        // Windows and macOS file systems ignore case by default, so BIN\Debug there is bin\Debug.
        var segment = new Regex($@"(?<=^|[\\/\s""'=(\[-])bin[\\/]{Regex.Escape(configuration)}[\\/]",
            ignoreCase ?? (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                ? RegexOptions.IgnoreCase
                : RegexOptions.None);
        var origin = new Regex(@"^\s*(?:\d+>)?(?<file>\S.*?)\(\d+(?:,\d+)*\)\s*:");
        var project = new Regex(@"\[(?<file>[^\[\]]+?\.\w*proj)(?:::[^\]]*)?\]\s*$");
        var missing = new List<(string Path, string Owner, string Ours)>();
        foreach (var line in lines)
        {
            string[] bases = [.. new[] { project.Match(line), origin.Match(line) }
                    .Where(b => b.Success)
                    .Select(b => Path.GetDirectoryName(Path.GetFullPath(b.Groups["file"].Value.Replace('\\', '/')))!)
                    .Distinct()];
            if (bases.Length == 0 && fallbackBase is not null)
            {
                bases = [Path.GetFullPath(fallbackBase)];
            }
            foreach (Match m in segment.Matches(line))
            {
                var hit = (from start in PathStarts(line, m.Index, relative: bases.Length > 0)
                           let text = line[start..m.Index].Replace('\\', '/')
                           from owner in Rooted(line, start) ? [text] : bases.Select(b => Path.Combine(b, text))
                           from to in Ends(line, start, m.Index + m.Length)
                           let full = Path.GetFullPath(owner)
                           let rest = line[(m.Index + m.Length)..to].TrimEnd('.', ',', ';', ':', ')').Replace('\\', '/')
                           select (Path: Path.Combine(full, "bin", configuration, rest), Owner: full,
                               Ours: Path.Combine(full, IsolatedOutputPrefix + configuration, rest)))
                    .FirstOrDefault(c => !Exists(c.Path) && Exists(c.Ours));
                if (hit.Path is not null && missing.All(x => x.Path != hit.Path))
                {
                    missing.Add(hit);
                }
            }
        }

        return missing;

        static bool Boundary(string line, int i) =>
            i == 0 || char.IsWhiteSpace(line[i - 1]) || line[i - 1] is '"' or '\'' or '-' or '=' or '(' or '[';

        static bool Rooted(string line, int i) =>
            line[i] is '/' or '\\'
            || (char.IsAsciiLetter(line[i]) && i + 2 < line.Length && line[i + 1] == ':' && line[i + 2] is '/' or '\\');

        // Where a path can begin: at the start of a word, and rooted unless the line names the file
        // a relative one would resolve against. A start whose text crosses a quote is no path.
        static IEnumerable<int> PathStarts(string line, int before, bool relative) => Enumerable.Range(0, before + 1)
            .Where(
                i => Boundary(line, i) && (relative || Rooted(line, i)) && line.IndexOfAny(
                        ['"', '\''],
                        i,
                        before - i) < 0);

        static IEnumerable<int> Ends(string line, int start, int after)
        {
            if (start > 0 && line[start - 1] is '"' or '\'')
            {
                var close = line.IndexOf(line[start - 1], after);
                return close >= 0 ? [close] : [];
            }

            return Enumerable.Range(after + 1, line.Length - after)
                .Where(i => i == line.Length || char.IsWhiteSpace(line[i]) || line[i] is '"' or '\'');
        }

        static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
    }

    /// <summary>The plain builds that write the bin/&lt;config&gt;/ output of <paramref name="owners"/>: one of
    /// <paramref name="builtProject"/>, which writes the output of every project it references, after one of
    /// each owner outside its graph; one per owner when no project is given. With how many owners are outside.</summary>
    internal static (IReadOnlyList<string> Builds, int Outside) PlainBuilds(IEnumerable<string> owners,
        string configuration, string relativeTo, string? builtProject)
    {
        var projects = owners.Distinct().Select(owner => (Owner: owner, Project: ProjectIn(owner))).ToList();
        // An owner the built project doesn't reference gets its own build: a plain build of the built
        // project writes no output of a project outside its graph, hardcoded path or not.
        var reach = builtProject is null
            ? null
            : ProjectDiscovery.ReferenceClosure([Path.GetFullPath(builtProject)], built: true);
        var outside = reach is null
            ? []
            : projects.Where(p => p.Project is null || !reach.Contains(p.Project)).ToList();
        // Those come first: the built project's own build step is what reads their output.
        var builds = (builtProject is null ? projects : outside.Append((Owner: "", Project: builtProject)))
            .Select(p => Build(p.Owner, p.Project)).Distinct().ToList();
        return (builds, outside.Count);

        string Build(string owner, string? project)
        {
            if (project is not null)
            {
                return $"dotnet build {Arg(Path.GetRelativePath(relativeTo, project))} -c {Arg(configuration)}";
            }
            // A folder with several projects: name it and them, rather than a bare build from wherever the user is.
            var several = ProjectFiles(owner);
            return several.Length > 1
                ? $"dotnet build {Arg(Path.Combine(Path.GetRelativePath(relativeTo, owner), "<project>"))} -c {Arg(configuration)}"
                + $"   (one of: {string.Join(", ", several.Select(Path.GetFileName).Order(StringComparer.Ordinal))})"
                : $"dotnet build -c {Arg(configuration)}";
        }

        static string Arg(string s) => s.Any(char.IsWhiteSpace) ? $"\"{s}\"" : s;
    }

    /// <summary>The one project file in <paramref name="dir"/>, if it holds exactly one.</summary>
    internal static string? ProjectIn(string dir) => ProjectFiles(dir) is [var project] ? project : null;

    static string[] ProjectFiles(string dir) => Directory.Exists(dir)
        ? Directory.GetFiles(dir, "*.*proj")
            .Where(f => Path.GetExtension(f) is ".csproj" or ".fsproj" or ".vbproj")
            .ToArray()
        : [];

    /// <summary>Whether mutato builds into its own bin/mutato-&lt;config&gt;/ tree (no <c>--shared-output</c>).</summary>
    public bool Isolated => isolation.Length > 0;

    /// <summary>"bin/mutato-Debug/": where mutato builds each project under <paramref name="configuration"/>.</summary>
    internal static string IsolatedOutput(string configuration) => IsolatedOutputPrefix + configuration + "/";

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

        // Published by rename, so an evaluation running beside this one (another mutato run on the same tree) or an
        // interrupted write never reads half a file.
        AtomicFile.WriteAllText(path, content);
    }

    // The stamp for the cross-run instrumentation cache (see InstrumentCache): every input
    // that shapes the mutant set but is INVISIBLE to MSBuild's incremental check. Sources,
    // references and compile options are deliberately absent — MSBuild already tracks those,
    // and re-tracking them here would just be a second, worse implementation of its check.
    // The engine is captured by content (a SHA-256 of csc-mutato.dll, which embeds the
    // injected runtime source) so a dev-loop rebuild busts the cache without a version bump;
    // the stamp is stored verbatim, not hashed, so `cat obj/mutato/instrument.stamp` answers
    // "why did the cache bust".
    /// <param name="compiled">The target's obj assembly, when known: a stamp older than it doesn't vouch for it.</param>
    internal InstrumentCache CreateCache(string proj, string projTf, InstrumentationRequest request,
        string? compiled = null)
    {
        if (isolation.Length == 0)
        {
            return InstrumentCache.Disabled();
        }

        proj = PathCanon.Full(proj);
        var stamp = Stamp(EngineHash(), Toolset().CscDll, proj, projTf, Configuration, request,
            msbuildProperties: userBuildProperties);
        return new InstrumentCache(Path.Combine(Path.GetDirectoryName(proj)!, "obj", "mutato"), stamp, Configuration,
            compiled);
    }

    /// <param name="env">The environment the build inherits; the process's own when null.</param>
    internal static string Stamp(string engine, string csc, string proj, string projTf, string configuration,
        InstrumentationRequest request, Func<string, string?>? env = null,
        IReadOnlyDictionary<string, string?>? msbuildProperties = null) => string.Join("\n", new[]
    {
        "format: 1",
        $"mutato: {Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}",
        $"engine: {engine}",
        $"csc: {csc}",
        $"project: {proj}",
        $"tf: {projTf}",
        // A configuration switch is invisible to MSBuild's check — each configuration has
        // its own obj dir, up to date on its own terms — so a catalog is only ever valid for
        // the configuration that built it. The per-configuration catalog names
        // (InstrumentCache) already keep them apart; this line is what makes a stray reuse
        // across them impossible, and lets `cat` on the stamp say which one built it.
        $"configuration: {configuration}",
        // User MSBuild properties can alter conditional compilation, target outputs, or PDB metadata.
        // Omitted when none are set so existing stamps stay unchanged.
        BuildPropertiesLine(msbuildProperties),
        // The request's own lines (scope + flags) are DERIVED from the same fields its
        // env payload is written from — a knob added to the env cannot miss the stamp.
        // Includes the --since changed-file SET (not ranges — those filter CLI-side per
        // run): the same worktree diffed against a different ref changes the set with no
        // source mtime moving, which MSBuild's check can never see; the stamp must.
        request.CacheKey(),
        // The wrappers read these from the environment the build inherits, so they are as invisible to MSBuild
        // as the request is: switching MUTATO_FSHARP_TYPES between two runs must not reuse the first run's tier.
        // Only when one is set, so a run without any stamps as before.
        WrapperInputsLine(env ?? Environment.GetEnvironmentVariable),
        "",
    }.OfType<string>());

    static string? WrapperInputsLine(Func<string, string?> env) =>
        EnvKnobs.WrapperBuildInputs.Select(k => (k.Name, Value: env(k.Name)))
            .Where(k => !string.IsNullOrEmpty(k.Value))
            .Select(k => $"{k.Name}={k.Value}")
            .ToList() is { Count: > 0 } set
            ? "env: " + string.Join(' ', set)
            : null;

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
        && path.Replace('\\', '/').Contains("/" + IsolatedOutputPrefix, StringComparison.Ordinal);

    static void Say(string s) => SetupLog.Line(s);

    /// <summary>Which compiler wrapper instruments this target — the presentational name of
    /// <see cref="InstrumentationRequest.FrontEndFor"/>'s answer.</summary>
    public static string WrapperNameFor(string proj) =>
        InstrumentationRequest.FrontEndFor(proj) == InstrumentationFrontEnd.Fsc ? "fsc-mutato" : "csc-mutato";

    /// <summary>Why this build can't route <paramref name="proj"/>'s compile through its wrapper, or null when it can:
    /// <see cref="BuildViaWrapper"/> redirects the Fsc task only when fsc-mutato and the SDK's fsc.dll are both there,
    /// and otherwise the plain compiler builds an F# target.</summary>
    public string? NotWrappedWhy(string proj) => NotWrappedWhy(proj, fscWrapperPath, Toolset().FscPath);

    internal static string? NotWrappedWhy(string proj, string fscWrapper, string fsc) =>
        InstrumentationRequest.FrontEndFor(proj) != InstrumentationFrontEnd.Fsc ? null
            : !File.Exists(fscWrapper) ? $"fsc-mutato is missing ({fscWrapper})"
                : !File.Exists(fsc) ? $"the SDK has no F# compiler for fsc-mutato to hand on to ({fsc})"
                    : null;

    // The wrapper drops generated files by default and records them in a sidecar next to
    // the mutant catalog; surface the count as a run-summary one-liner (the per-file list
    // stays in the verbose [csc-mutato] log). No sidecar = nothing skipped. For a persisted
    // cache the sidecar is NOT consumed here: like the catalog it persists beside the stamp,
    // so a run that reuses the instrumented build still reports the same skip summary (the
    // wrapper resets it on every rewrite and InstrumentCache.Invalidate deletes it on a stamp
    // bust, so it can never outlive the build it describes). For the disabled cache the
    // catalog is a per-run temp with no reusing run to serve, so delete the sidecar after
    // reporting rather than leaking one per run.
    // Files from NuGet packages take the same route through their own sidecar.
    // A skip that takes most or all of the target's source is said as a warning naming the flag: hand-written source
    // can carry the generated header, and the one-liner alone wouldn't say why the run had nothing left.
    /// <returns>What the compile of <paramref name="target"/> skipped as generated, for the run to say why it has
    /// nothing to mutate.</returns>
    internal static GeneratedSkip ReportSkippedSources(string catFile, string target, bool persisted = true)
    {
        if (PackageSources.Summary(PackageSources.Read(catFile)) is { } packages)
        {
            Say("  " + packages);
        }
        if (!persisted)
        {
            TryDelete(PackageSources.PathFor(catFile));
        }

        var generated = GeneratedSources.Read(catFile);
        if (GeneratedSources.Summary(generated, target) is { } summary)
        {
            Say("  " + summary);
        }

        if (!persisted)
        {
            TryDelete(GeneratedSources.PathFor(catFile));
        }
        return generated;
    }

    /// <summary>What the compile beside <paramref name="catFile"/> declared; deleted once read when the catalog is a
    /// per-run temp file (<paramref name="persisted"/> false), like the other records beside it.</summary>
    internal static DeclaredCode? ReadDeclared(string catFile, bool persisted)
    {
        var declared = DeclaredCode.Read(catFile);
        if (!persisted)
        {
            TryDelete(DeclaredCode.PathFor(catFile));
        }
        return declared;
    }

    /// <summary>Read back the instrumentation's own ledger and print what it lost.
    /// Null when no record is on disk. On a bail it is returned without printing: the caller
    /// reports the verdict instead of a per-file breakdown.
    /// <para><paramref name="persisted"/> false is the disabled (--shared-output) cache,
    /// whose catalog is a per-run temp with no reusing run to serve: the sidecar is deleted
    /// once read, exactly like <see cref="ReportSkippedSources"/>'s. Both wrappers write a
    /// record on every run, clean ones included, so without this each such invocation would
    /// leave another <c>&lt;temp catalog&gt;.recovery</c> behind.</para>
    /// <para><paramref name="said"/>: the records already said this run, by <paramref name="target"/> (<see
    /// cref="RecoverySaid"/>), so each target's is said once however many suite builds read it; null says it every
    /// time.</para></summary>
    public static InstrumentationRecovery? ReportRecovery(string catFile, bool persisted = true,
        ISet<string>? said = null, (string Project, string Tf)? target = null)
    {
        var recovery = InstrumentationRecovery.Load(catFile);
        if (!persisted)
        {
            TryDelete(InstrumentationRecovery.PathFor(catFile));
        }

        if (recovery is null or { Bailed: true })
        {
            return recovery;
        }

        foreach (var line in target is var (project, tf)
            ? UnsaidRecoveryLines(recovery, project, tf, said)
            : recovery.BuildLines())
        {
            Say(line);
        }

        return recovery;
    }

    /// <summary><paramref name="recovery"/>'s build lines, unless <paramref name="said"/> holds the same lines for the
    /// same target project and framework: then none. A record that changed is said again. Keyed by the target, not its
    /// catalog: a --shared-output build writes a temp catalog of its own.</summary>
    internal static IReadOnlyList<string> UnsaidRecoveryLines(InstrumentationRecovery recovery, string project,
        string tf, ISet<string>? said)
    {
        var lines = recovery.BuildLines().ToList();
        return lines.Count == 0
            || said?.Add(PathCanon.Full(project) + "\n" + tf + "\n" + string.Join("\n", lines)) == false
            ? []
            : lines;
    }

    /// <summary>The compiles of the target the build just ran, read off the wrapper's ledger beside
    /// <paramref name="catFile"/> and then deleted: it describes one build, and each wrapper only appends.</summary>
    internal static IReadOnlyList<TargetCompile> TakeCompiles(string catFile)
    {
        var compiles = TargetCompiles.Read(catFile);
        TargetCompiles.Reset(catFile);
        return compiles;
    }

    /// <summary>More than one compile of the target was instrumented in one build, and each wrote the one catalog,
    /// so it describes whichever finished last, not necessarily the assembly the tests load. Returns the refusal, or
    /// null when the compiles don't compete; the caller refuses the run rather than report verdicts against mutants
    /// that may not be the ones that ran.</summary>
    internal static string? Competing(IReadOnlyList<TargetCompile> compiles, string targetFileName)
    {
        if (TargetCompiles.CompetingOutputs(compiles) is not { Count: > 0 } outputs)
        {
            return null;
        }

        return string.Join(Environment.NewLine, [
            $"the build instrumented {outputs.Count} compiles of {targetFileName}, and they share one "
            + "mutant catalog: it describes whichever finished last, which may not be the build the tests load:",
            .. compiles
                .Where(c => c.Instrumented)
                .Select(c => $"  {c.Output} ({(c.Framework.Length > 0 ? c.Framework : "framework unknown")})"),
            "  their frameworks could not be told apart (no TargetFrameworkAttribute, or the same one); "
            + "test through a project that reaches the target once",
        ]);
    }

    /// <summary>The wrapper bailed to pass-through: nothing was instrumented and the assembly built clean. The
    /// refusal says so, rather than leaving the reader to infer a missing catalog — which is what an empty project
    /// also looks like.</summary>
    public static string Bailed(InstrumentationRecovery bail)
    {
        List<string> said =
        [
            $"instrumentation bailed to pass-through — {bail.Reason}",
            // A wrapper that failed in itself records no files: what it collected went with the failure.
            bail.Collected == 0 && bail.Files.Length == 0
                ? "  the target built UNMUTATED, so there is nothing to score."
                : $"  {bail.Collected:N0} candidate(s) across {bail.Files.Length} file(s) were collected and none survived; "
                  + "the target built UNMUTATED, so there is nothing to score.",
        ];
        if (ExplainBail(bail.Reason) is { } why)
        {
            said.Add($"  {why}");
        }

        said.AddRange(bail
            .Files
            .SelectMany(f => f.Losses.Select(l => (f, l)))
            .Where(x => x.l.Diagnostic.Length > 0)
            .Take(5)
            .Select(x => $"    {Path.GetFileName(x.f.File)}: {x.l.Diagnostic}"));
        return string.Join(Environment.NewLine, said);
    }

    /// <summary>What the wrapper's verdict means, for the verdicts whose wording is worth
    /// unpacking. The bails are NOT one failure: an unattributable error is the engine
    /// failing open on something it could blame on nobody, while a non-convergence bail is
    /// its opposite — every error WAS attributed, the backstop simply ran out of passes
    /// while still making progress. Saying "could not attribute" of that one would send the
    /// reader hunting a mutant that was already found. A verdict this does not recognise
    /// (the reason travels as free text from another process) gets no gloss at all: the
    /// line above already states it verbatim.</summary>
    internal static string? ExplainBail(string reason) =>
        reason.StartsWith("injected runtime failed to compile", StringComparison.Ordinal)
            ? reason.Contains("error CS0103: The name 'AppDomain' does not exist", StringComparison.Ordinal)
                ? "mutato's own runtime, compiled into the target as __MutantContext.g.cs, needs AppDomain, which this "
                  + "target's framework lacks (.NET Standard 1.x and .NET Core 1.x have none). Retarget the project to "
                  + "netstandard2.0 or later for the run."
                : IsLanguageVersionError(reason)
                    ? "mutato's own runtime, compiled into the target as __MutantContext.g.cs, uses a C# feature this project's LangVersion doesn't have. " +
                      "That is a mutato bug, not yours: please report it. Raising <LangVersion> in the project works around it."
                    : "mutato's own runtime, compiled into the target as __MutantContext.g.cs, failed to compile there. That is a mutato bug, not the target's or a mutant's: please report it."
            : reason.StartsWith("error outside mutated files", StringComparison.Ordinal)
                ? "This is the engine failing open on a compile error it could not attribute to any one mutant."
                : reason.StartsWith("unlocated compile failure", StringComparison.Ordinal)
                    ? "The real compiler failed without naming a file and line, so no mutant could be blamed and the original sources were compiled instead."
                    : reason.StartsWith("backstop did not converge", StringComparison.Ordinal)
                        ? "The backstop was still dropping mutants when it ran out of passes, so the mutated sources were never confirmed clean and were not forwarded."
                        : reason.StartsWith("backstop made no progress", StringComparison.Ordinal)
                            ? "The errors landed in mutated files, but no remaining mutant could be blamed for them."
                            : reason.StartsWith("mutated compile failed", StringComparison.Ordinal)
                                ? "The real compiler rejected mutated sources the backstop had let through, so the wrapper compiled the original sources instead."
                                : reason.StartsWith("wrapper error", StringComparison.Ordinal)
                                    ? "The wrapper itself failed, so it compiled the original sources rather than break the build."
                                    : null;

    // Roslyn's "feature not available in C# N" errors (ERR_FeatureNotAvailableInVersion1..14),
    // its preview-feature error, and the two version-gated modifier/member errors. The list grows
    // with each C# release, so the shared message tail is matched too.
    private static readonly string[] LanguageVersionErrors =
    [
        "CS8022", "CS8023", "CS8024", "CS8025", "CS8026", "CS8059", "CS8107", "CS8302", "CS8320", "CS8370",
        "CS8400", "CS8652", "CS8703", "CS8706", "CS8773", "CS8936", "CS9058", "CS9202", "CS9260", "CS9327",
    ];

    internal static bool IsLanguageVersionError(string error) =>
        LanguageVersionErrors.Any(code => error.Contains($"error {code}:", StringComparison.Ordinal))
        || error.Contains("Please use language version", StringComparison.Ordinal);

    // Instrumentation: build the target project through the csc wrapper, which does a
    // type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
    // assembly references the real Mutato.Runtime (shared ActiveId/Hit state), so the
    // coverage / warm / cold / report pipeline all key off the same mutant ids.
    internal (IReadOnlyList<Mutant> Catalog, InstrumentationRecovery? Recovery, GeneratedSkip Generated, DeclaredCode? Declared)? InstrumentFromSource(
        string proj, string projTf, InstrumentationRequest request, string outTarget)
    {
        var cache = CreateCache(proj, projTf, request);
        var catFile = cache.CatalogPath;
        request = request with { CatalogPath = catFile };
        Say($"  source-rewrite: building {Path.GetFileName(proj)} ({projTf}) via {WrapperNameFor(proj)} …");
        var began = time.GetTimestamp();

        // Stamp matches -> build incrementally and let MSBuild's up-to-date check decide
        // whether the target recompiles (an unchanged target reuses the instrumented obj
        // assembly and the persisted catalog; a changed one rewrites both via the wrapper).
        // Stamp differs -> the whole graph recompiles.
        if (!cache.CanReuse)
        {
            cache.Invalidate();
        }

        var catBefore = File.Exists(catFile) ? File.GetLastWriteTimeUtc(catFile) : default;
        TargetCompiles.Reset(catFile);
        BuildViaWrapper(proj, projTf, request.ToEnvironment(), noIncremental: !cache.CanReuse,
            wrapAssemblies: request.OnlyAssembly.Length > 0 ? [request.OnlyAssembly] : null);
        if (Competing(TakeCompiles(catFile), request.OnlyAssembly) is { } competing)
        {
            SetupLog.Refuse(competing);
            cache.Invalidate(); // the overwritten catalog must not be reused by an unchanged next run
            return null;
        }
        var generated = ReportSkippedSources(catFile, request.OnlyAssembly ?? Path.GetFileName(proj), cache.Persisted);
        var declared = ReadDeclared(catFile, cache.Persisted);
        var recovery = ReportRecovery(catFile, cache.Persisted, RecoverySaid, (proj, projTf));
        if (recovery is { Bailed: true } bailed)
        {
            // The build SUCCEEDED — it just built an unmutated assembly. Say so, or a missing
            // catalog reads as a mutato bug rather than as the engine failing open.
            SetupLog.Refuse(Bailed(bailed));
            return null;
        }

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
        SetupLog.Fact(SetupFact.Build, reused
            ? $"  build up-to-date in {time.GetElapsedTime(began).TotalSeconds:F1}s — reused instrumented {request.OnlyAssembly} + mutant catalog -> {Path.GetFileName(outTarget)}"
            : $"  instrumented in {time.GetElapsedTime(began).TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}",
            reused
                ? $"up to date · reused instrumented {RunCards.Esc(request.OnlyAssembly ?? "")} and its mutant catalog [{RunCards.Faint}]· {time.GetElapsedTime(began).TotalSeconds:F1}s[/]"
                : $"instrumented {RunCards.Esc(request.OnlyAssembly ?? "")} via {WrapperNameFor(proj)} [{RunCards.Faint}]· {time.GetElapsedTime(began).TotalSeconds:F1}s[/]");

        return (catalog, recovery, generated, declared);
    }

    public static IReadOnlyList<Mutant> LoadCatalog(string catFile)
    {
        return MutantCatalog.Read(catFile).Select(w => new Mutant
        {
            Id = w.Id,
            DeclaringType = w.DeclaringType,
            MethodName = w.MethodName,
            Operator = w.Category,
            Owner = w.Owner,
            Symbol = w.Symbol,
            Replacement = w.Replacement,
            IsData = w.Data,
            IsStaticInit = w.StaticInit,
            IsLazyInit = w.LazyInit,
            MemberHash = w.Member,
            Idiom = w.Idiom,
            Disabled = w.Disabled,
            Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
        }).ToList();
    }

    // A mutato build is private and non-authoritative: it only has to compile to valid IL and run.
    // Analyzer and code-style feedback on it is meaningless, and a repo that runs TreatWarningsAsErrors
    // is one newer-SDK analyzer-severity bump away from a build that fails on rules its own CI never
    // flagged. The wrapper shields the instrumented target itself
    // (/warnaserror- + a severity=none analyzerconfig), but the test project and its sibling deps build
    // unrewritten. Global /p: values beat project-set ones, so these cover every project in the build.
    //
    // RunAnalyzers=false hands csc /skipanalyzers+: no diagnostic analyzer runs, while source
    // generators and diagnostic SUPPRESSORS still do, so a warning a suppressor hid stays hidden.
    // Skipping analyzers rather than hiding their diagnostics saves their CPU, and also covers a rule
    // an .editorconfig sets to `severity = error`, which the demotions below can't reach.
    // TreatWarningsAsErrors=false leaves a per-ID WarningsAsErrors list (`nullable`, CS-numbers) in
    // force, and a newer SDK's new warnings in it fail the build the same way, so it is cleared too.
    // A compiler warning an .editorconfig raises to error still fails, as it does in the repo's own
    // build. Real compiler errors (CSxxxx) still fail the build.
    internal static readonly IReadOnlyList<(string Name, string Value)> DefaultBuildProperties =
    [
        ("RunAnalyzers", "false"),
        ("TreatWarningsAsErrors", "false"),
        ("WarningsAsErrors", ""),
        ("EnforceCodeStyleInBuild", "false"),
        ("CodeAnalysisTreatWarningsAsErrors", "false"),
        ("EnableSourceLink", "false"),
        ("EmbedUntrackedSources", "false"),
    ];

    internal static readonly string[] NonAuthoritative =
        [.. DefaultBuildProperties.Select(p => $"/p:{p.Name}={p.Value}")];

    static readonly HashSet<string> ManagedBuildProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "BaseIntermediateOutputPath",
        "BaseOutputPath",
        "OutDir",
        "OutputPath",
        "IntermediateOutputPath",
        "CscToolPath",
        "CscToolExe",
        "DotnetFscCompilerPath",
        "CustomBeforeMicrosoftCommonTargets",
        "CustomAfterMicrosoftCommonTargets",
    };

    static readonly Regex ValidMsbuildPropertyName = new(@"^[A-Za-z_][A-Za-z0-9_-]*$", RegexOptions.Compiled);

    /// <summary>Merges config <c>msbuild-properties</c> and CLI <c>--msbuild-property</c> (<c>Name=Value</c>) into a
    /// validated case-insensitive map. CLI wins per key; a <c>null</c> value in config unsets a default or inherited
    /// property so the project's own MSBuild settings decide.</summary>
    internal static IReadOnlyDictionary<string, string?> ResolveBuildProperties(
        string[]? cli, IReadOnlyDictionary<string, string?>? config)
    {
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (config is not null)
        {
            foreach (var (name, value) in config)
            {
                ValidatePropertyName(name);
                merged[name] = value;
            }
        }
        if (cli is not null)
        {
            foreach (var entry in cli)
            {
                var eq = entry.IndexOf('=');
                if (eq < 0)
                {
                    throw ExitException.Refused(
                        $"--msbuild-property '{entry}' must be Name=Value");
                }
                var name = entry[..eq];
                ValidatePropertyName(name);
                merged[name] = entry[(eq + 1)..];
            }
        }
        return merged;
    }

    static void ValidatePropertyName(string name)
    {
        if (string.IsNullOrEmpty(name) || !ValidMsbuildPropertyName.IsMatch(name))
        {
            throw ExitException.Refused($"invalid MSBuild property name '{name}'");
        }
        if (string.Equals(name, "Configuration", StringComparison.OrdinalIgnoreCase))
        {
            throw ExitException.Refused(
                $"use --configuration (or configuration in config) instead of MSBuild property '{name}'");
        }
        if (string.Equals(name, "TargetFramework", StringComparison.OrdinalIgnoreCase))
        {
            throw ExitException.Refused(
                $"use --target-framework (or target-framework in config) instead of MSBuild property '{name}'");
        }
        if (ManagedBuildProperties.Contains(name) || name.StartsWith("_Mutato", StringComparison.OrdinalIgnoreCase))
        {
            throw ExitException.Refused(
                $"MSBuild property '{name}' is managed by mutato and cannot be overridden");
        }
    }

    static string FormatPropArg(string prefix, string name, string value) =>
        $"{prefix}{name}={value.Replace(";", "%3B").Replace(",", "%2C")}";

    /// <summary>The <c>/p:Name=Value</c> arguments for <c>dotnet build</c>: <see cref="DefaultBuildProperties"/>
    /// with any user overrides applied, any <c>null</c>-unset defaults omitted, and any extra user properties
    /// appended.</summary>
    internal static string[] BuildPropertyArgs(IReadOnlyDictionary<string, string?>? userProperties)
    {
        if (userProperties is not { Count: > 0 })
        {
            return NonAuthoritative;
        }
        var args = new List<string>(DefaultBuildProperties.Count + userProperties.Count);
        var defaultNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, defaultValue) in DefaultBuildProperties)
        {
            defaultNames.Add(name);
            if (userProperties.TryGetValue(name, out var overrideValue))
            {
                if (overrideValue is not null)
                {
                    args.Add(FormatPropArg("/p:", name, overrideValue));
                }
            }
            else
            {
                args.Add(FormatPropArg("/p:", name, defaultValue));
            }
        }
        foreach (var (name, value) in userProperties)
        {
            if (!defaultNames.Contains(name) && value is not null)
            {
                args.Add(FormatPropArg("/p:", name, value));
            }
        }
        return [.. args];
    }

    /// <summary>The <see cref="DefaultBuildProperties"/> NuGet hashes to decide whether a restore is up to date.</summary>
    static readonly string[] RestoreHashed = ["TreatWarningsAsErrors", "WarningsAsErrors"];

    /// <summary>The build's property arguments (<see cref="BuildPropertyArgs"/>) less the <see cref="RestoreHashed"/>
    /// defaults, for the restore ahead of it. The others go to both, as a project can put a condition on a reference
    /// that reads one, and the restore has to find the references the build will.</summary>
    internal static string[] RestorePropertyArgs(IReadOnlyDictionary<string, string?>? userProperties) =>
        [
            .. BuildPropertyArgs(userProperties).Where(arg => !RestoreHashed.Any(name =>
                arg.StartsWith($"/p:{name}=", StringComparison.OrdinalIgnoreCase)
                && userProperties?.GetValueOrDefault(name) is null))
        ];

    /// <summary>The <c>-p:Name=Value</c> arguments for <c>dotnet msbuild -getProperty:</c>: non-null user properties
    /// so conditional project logic evaluates the same way as during builds.</summary>
    internal static string[] EvalPropertyArgs(IReadOnlyDictionary<string, string?>? userProperties) =>
        userProperties is not { Count: > 0 }
            ? []
            : [
                .. userProperties.Where(kv => kv.Value is not null).Select(
                    kv => FormatPropArg("-p:", kv.Key, kv.Value!))
            ];

    static string? BuildPropertiesLine(IReadOnlyDictionary<string, string?>? userProperties) =>
        userProperties is not { Count: > 0 }
            ? null
            : "msbuild: " + string.Join(", ", userProperties
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value is null
                    ? $"{kv.Key.ToLowerInvariant()}=null"
                    : $"{kv.Key.ToLowerInvariant()}=\"{JsonEncodedText.Encode(kv.Value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\""));

    /// <summary>Human-readable summary of user-set MSBuild properties for setup output.</summary>
    internal static string FormatBuildProperties(IReadOnlyDictionary<string, string?> userProperties) =>
        string.Join(", ", userProperties
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Value is null ? $"{kv.Key}=(project default)" : $"{kv.Key}={kv.Value}"));

    static string BuildPropertiesHash(IReadOnlyDictionary<string, string?>? userProperties)
    {
        if (userProperties is not { Count: > 0 })
        {
            return "";
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, value) in userProperties.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var entry = value is null
                ? $"{name.ToLowerInvariant()}\0unset\0"
                : $"{name.ToLowerInvariant()}\0set\0{value}\0";
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(entry));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    // Plain (incremental) build — used for the TEST project, which is never instrumented.
    public void Build(string proj, string projTf)
    {
        var errFile = RunTemp.Current.NewFile("build-errors");
        var psi = new ProcessStartInfo(Toolset().Dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = projectDir
        };
        foreach (var a in new[] { "build", proj, "-c", Configuration, "-f", projTf, ErrorsOnlyLogger(errFile) }
            .Concat(buildProps).Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        using var progress = BuildProgress.Start(plain, time);
        if (progress is not null)
        {
            psi.ArgumentList.Add(progress.LoggerArgument);
        }

        var startedUtc = RunTrace.SpanClock.GetUtcNow().UtcDateTime;
        var bp = Process.Start(psi)!;
        progress?.Attach(bp);
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        WaitOrAbort(bp);
        ReportToTrace(proj, "tests", startedUtc, bp.ExitCode, progress);
        if (bp.ExitCode != 0)
        {
            // Give the terminal back before anything else prints: neither of these paths returns.
            progress?.Dispose();
            AbortedOrFail(proj, bp.ExitCode, bout.Result, berr.Result, errFile, progress);
        }

        TryDelete(errFile);
    }

    void WaitOrAbort(Process build)
    {
        using var kill = Abort.Register(() =>
        {
            try
            {
                build.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        });
        build.WaitForExit();
    }

    // After the build's process is gone, and before a failed build leaves this process.
    void ReportToTrace(string proj, string kind, DateTime startedUtc, int exitCode, BuildProgress? progress)
    {
        if (RunTrace.Build is { } timeline)
        {
            var duration = RunTrace.SpanClock.GetUtcNow().UtcDateTime - startedUtc;
            progress?.Dispose(); // drains the pipe, and a second Dispose is harmless
            timeline.BuildFinished(proj, kind, startedUtc, duration, exitCode);
        }
    }

    // Ctrl-C during the build is a user decision, not a build failure — FailBuild's "here is why
    // your build broke" banner would be actively misleading. Same exit code as the sweep's abort.
    void AbortedOrFail(
        string proj,
        int exitCode,
        string stdout,
        string stderr,
        string errorsFile,
        BuildProgress? progress)
    {
        if (progress is { Aborted: true } || Abort.IsCancellationRequested)
        {
            TryDelete(errorsFile);
            throw ExitException.Aborted("  build aborted.");
        }

        throw FailBuild(proj, exitCode, stdout, stderr, errorsFile);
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
    internal static string WrapAssembliesProp(IEnumerable<string> assemblies) =>
        "|" + string.Join('|', assemblies.Select(a => a.ToLowerInvariant())) + "|";

    public void BuildViaWrapper(string proj, string projTf, Dictionary<string, string> extraEnv, bool noIncremental,
        IReadOnlyList<string>? wrapAssemblies = null)
    {
        var resolved = Toolset();
        var errFile = RunTemp.Current.NewFile("build-errors");
        var psi = new ProcessStartInfo(resolved.Dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = projectDir
        };
        var targetScoped = Isolated && wrapAssemblies is { Count: > 0 };
        var args = new List<string>
        {
            "build",
            proj,
            "-c",
            Configuration,
            "-f",
            projTf,
        };
        if (targetScoped)
        {
            args.Add("/p:_MutatoWrapAssemblies=" + WrapAssembliesProp(wrapAssemblies!));
            args.Add($"/p:_MutatoCscToolPath={Path.GetDirectoryName(wrapperExe)}");
            args.Add("/p:_MutatoCscToolExe=" + Path.GetFileName(wrapperExe));
        }
        else
        {
            args.Add($"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}");
            args.Add("/p:CscToolExe=" + Path.GetFileName(wrapperExe));
            args.Add("/p:UseSharedCompilation=false");
        }
        args.Add(ErrorsOnlyLogger(errFile));
        foreach (var a in args.Concat(buildProps).Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        if (noIncremental)
        {
            psi.ArgumentList.Add("--no-incremental");
        }

        var startedUtc = RunTrace.SpanClock.GetUtcNow().UtcDateTime;
        using var progress = BuildProgress.Start(plain, time);
        if (progress is not null)
        {
            psi.ArgumentList.Add(progress.LoggerArgument);
        }
        if (Restored(proj, progress))
        {
            psi.ArgumentList.Add("--no-restore");
        }

        // F# targets: redirect the Fsc task the same way (the property is inert on
        // C#-only graphs; fsc-mutato scopes itself with the same MUTATO_ONLY env).
        // Under target-scoped wrapping, _MutatoSelectWrapper wraps the path in quotes;
        // otherwise quote it directly like the SDK's own default.
        if (fscWrapperDll is not null && resolved.FscDll is not null)
        {
            psi.ArgumentList.Add(targetScoped
                ? $"/p:_MutatoFscCompilerPath={fscWrapperDll}"
                : $"/p:DotnetFscCompilerPath=\"{fscWrapperDll}\"");
            psi.Environment[EnvKnobs.RealFsc.Name] = resolved.FscDll;
        }

        psi.Environment[EnvKnobs.DotnetHost.Name] = resolved.Dotnet;
        psi.Environment[EnvKnobs.RealCsc.Name] = resolved.CscDll;
        // No MUTATO_RUNTIME: with it unset the wrapper INJECTS the runtime source into the
        // target (self-contained) rather than /reference-ing a shared Mutato.Runtime.dll.
        // Only the request decides what is instrumented: a payload key inherited from the caller's shell would, under a
        // stamp that doesn't say so (an await-guard or optimize opt-out, a target list, an exclusion).
        foreach (var knob in InstrumentationRequest.Keys)
        {
            psi.Environment.Remove(knob.Name);
        }

        foreach (var (k, v) in extraEnv)
        {
            psi.Environment[k] = v;
        }

        // Set on the build process directly, not through the instrumentation request: the request also feeds the cache
        // stamp, and tracing must not invalidate the cache.
        if (RunTrace.Build is { } timeline && timeline.TryWrapperDir() is { } wrapperDir)
        {
            psi.Environment[EnvKnobs.TraceBuildDir.Name] = wrapperDir;
        }
        else
        {
            // One inherited from the shell would have the wrappers write timings nobody reads.
            psi.Environment.Remove(EnvKnobs.TraceBuildDir.Name);
        }

        var bp = Process.Start(psi)!;
        progress?.Attach(bp);
        var bout = bp.StandardOutput.ReadToEndAsync();
        var berr = bp.StandardError.ReadToEndAsync();
        WaitOrAbort(bp);
        ReportToTrace(proj, "instrument", startedUtc, bp.ExitCode, progress);
        if (bp.ExitCode != 0)
        {
            // Give the terminal back before anything else prints: neither of these paths returns.
            progress?.Dispose();
            AbortedOrFail(proj, bp.ExitCode, bout.Result, berr.Result, errFile, progress);
        }

        TryDelete(errFile);
    }

    /// <summary>Restores <paramref name="proj"/>'s graph ahead of its instrumented build, and says whether that
    /// worked. The private tree reuses the user's own restore (<see cref="IsolationProps"/>), which NuGet leaves alone
    /// only while the inputs it hashes are the user's. Two of the warning switches the build sets
    /// (<see cref="RestoreHashed"/>) are among them: restored with those, a repo that sets one itself has its
    /// project.assets.json written again, and the user's next build is no longer up to date. On a failure, such as a
    /// NuGet warning the repo treats as an error, the build restores for itself, switches and all.</summary>
    bool Restored(string proj, BuildProgress? progress)
    {
        var psi = new ProcessStartInfo(Toolset().Dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = projectDir
        };
        foreach (var a in new[] { "restore", proj, $"-p:Configuration={Configuration}" }
            .Concat(RestorePropertyArgs(userBuildProperties)).Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }
        if (progress is not null)
        {
            psi.ArgumentList.Add(progress.LoggerArgument);
        }
        using var restore = Process.Start(psi)!;
        progress?.Attach(restore);
        var output = restore.StandardOutput.ReadToEndAsync();
        var errors = restore.StandardError.ReadToEndAsync();
        WaitOrAbort(restore);
        Task.WaitAll(output, errors);
        if (progress is { Aborted: true } || Abort.IsCancellationRequested)
        {
            // Give the terminal back before the message prints.
            progress?.Dispose();
            throw ExitException.Aborted("  build aborted.");
        }
        return restore.ExitCode == 0;
    }

    // MSBuild's own file logger, restricted to error diagnostics: MSBuild distills the
    // failure's actual errors (a compile break, a crashing build task, …) into this file,
    // formatted and locale-correct, so we don't scrape stdout to find the "why".
    static string ErrorsOnlyLogger(string file) => $"-flp:logfile={file};errorsonly";

    static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch { /* temp file; best-effort */ }
    }

    // Surface a failed child build legibly: a clear banner, the error diagnostics MSBuild
    // itself flagged, and a pointer to the full captured output parked on disk. A target that
    // simply won't build (its own compile error, a shallow-clone versioning task that throws,
    // …) then reads as such, instead of a wall of MSBuild output ending in a terse line.
    ExitException FailBuild(string proj, int exitCode, string stdout, string stderr, string errorsFile)
    {
        var full = (stdout + Environment.NewLine + stderr).TrimEnd();

        var logPath = Path.Combine(
            Path.GetTempPath(),
            $"mutato-build-{Path.GetFileNameWithoutExtension(proj)}-{Environment.ProcessId}.log");
        try
        {
            File.WriteAllText(logPath, full);
        }
        catch
        {
            logPath = "";
        }

        var errors = "";
        try
        {
            errors = File.Exists(errorsFile) ? File.ReadAllText(errorsFile).Trim() : "";
        }
        catch { /* fall back below */ }

        // The distilled errors when MSBuild produced any; otherwise the raw output, so a
        // failure that emits no error-level diagnostic is never silently swallowed.
        var shown = errors.Length > 0 ? errors : full;
        if (FailSoft)
        {
            TryDelete(errorsFile);
            throw new BuildFailedException(proj, FirstError(shown), logPath);
        }

        List<string> said = ["", $"── BUILD FAILED ──  {Path.GetFileName(proj)}  (exit {exitCode})", "", shown];
        if (ExecToolErrors(errors, full) is { } toolErrors)
        {
            said.AddRange(["", toolErrors]);
        }
        if (RejectedMutantsHint(errors) is { } rejected)
        {
            said.AddRange(["", rejected]);
        }
        // The hint reads MSBuild's error diagnostics only: raw output can name a bin/<config>/
        // path in an informational line, and a build that failed without an error diagnostic
        // didn't fail on a missing file.
        if (isolation.Length > 0
            && OutputRedirectHint(errors, Configuration, Environment.CurrentDirectory, proj) is { } hint)
        {
            said.AddRange(["", hint]);
        }

        if (logPath.Length > 0)
        {
            said.AddRange(["", $"  full build log: {logPath}"]);
        }

        return ExitException.Refused(said);
    }

    /// <summary>What to do about a build step after the compiler that rejected a mutated file: compile-error recovery
    /// sees only csc's errors, so a weaver that can't read a mutant's IL fails the whole build. Names each such file as
    /// <c>--exclude-files</c> takes it; null when <paramref name="errors"/> name no file under csc-mutato's
    /// <c>obj/…/mutants/</c>.</summary>
    internal static string? RejectedMutantsHint(string errors)
    {
        var files = errors.Split('\n')
            .Where(l => !CompilerError.IsMatch(l))
            .SelectMany(l => MutatedSource.Matches(l))
            .Select(m => m.Groups["file"].Value.Replace('\\', '/'))
            .Where(f => f != "__MutantContext.g.cs")
            // A source from outside the project folder sits under a hash of its own folder, which no glob matches.
            .Select(f => f.StartsWith("_external/", StringComparison.Ordinal) ? Path.GetFileName(f) : f)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            return null;
        }

        var them = files.Count == 1 ? "it" : "them";
        return string.Join(Environment.NewLine,
        [
            $"  hint: a build step after the compiler failed on {(files.Count == 1 ? "a file" : "files")} mutato mutated:",
            .. files.Select(f => "    " + f),
            $"  If it builds without mutato, the step (an IL weaver, say) can't read the mutants. Leave {them} unmutated:",
            $"    --exclude-files \"{string.Join(',', files)}\"",
        ]);
    }

    static readonly Regex CompilerError = new(@"\berror CS\d+\b");
    // …/obj/mutato/Debug/net10.0/mutants/Retry/RetryHelper.cs: the path under mutants/ is the source's own, relative to
    // its project.
    static readonly Regex MutatedSource =
        new(@"[\\/]obj[\\/](?:[^\\/:""<>|]+[\\/])*?mutants[\\/](?<file>[^:""<>|(]+?\.cs)\b", RegexOptions.IgnoreCase);

    /// <summary>The lines a command MSBuild ran printed as its own errors, when the build failed on that command:
    /// MSB3073 (an <c>Exec</c>), MSB3075 or MSB6006 (a tool task) say only that it exited with a code, and its reason is
    /// in the full output (GitVersion's "Please ensure that the repository is an unshallow clone" on a shallow CI clone).
    /// A line that says <c>error</c>, <c>fatal</c> or <c>Unhandled exception</c>, not MSBuild's own diagnostics or
    /// summary nor a stack frame, with the line after one that ends in a colon; null when the failure is no such
    /// command's, or it printed none.</summary>
    internal static string? ExecToolErrors(string errors, string fullOutput)
    {
        if (!CommandExited.IsMatch(errors))
        {
            return null;
        }

        var lines = fullOutput.Split('\n').Select(l => l.Trim()).ToList();
        var picked = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!IsToolError(line))
            {
                continue;
            }

            // A heading repeated ("error:") is shown once, but what follows each one is its own reason.
            if (!picked.Contains(line))
            {
                picked.Add(line);
            }
            // "An unexpected error occurred:" says what follows: the reason itself.
            if (line.EndsWith(':') && lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0) is { } next
                && !IsMsBuildLine(next) && !next.StartsWith("at ", StringComparison.Ordinal) && !picked.Contains(next))
            {
                picked.Add(next);
            }
        }

        if (picked.Count == 0)
        {
            return null;
        }

        return string.Join(Environment.NewLine,
        [
            "  the command's own errors, from the full build log:",
            .. picked.Take(MaxToolErrorLines).Select(l => "    " + l),
            .. picked.Count > MaxToolErrorLines
                ? [$"    … {picked.Count - MaxToolErrorLines} more in the full build log"]
                : Array.Empty<string>(),
        ]);

        static bool IsToolError(string line) =>
            line.Length > 0 && ToolErrorWord.IsMatch(line) && !IsMsBuildLine(line)
            && !line.StartsWith("at ", StringComparison.Ordinal);

        static bool IsMsBuildLine(string line) => MsBuildDiagnostic.IsMatch(line) || MsBuildSummary.IsMatch(line);
    }

    const int MaxToolErrorLines = 8;

    // The MSBuild errors that say only that a command it ran exited with a code.
    static readonly Regex CommandExited = new(@"\berror (?:MSB3073|MSB3075|MSB6006):");
    static readonly Regex ToolErrorWord = new(@"\b(?:error|fatal)\b|\bunhandled exception\b", RegexOptions.IgnoreCase);
    // "file(1,2): error MSB3073: …", "error CS1002: …", "warning NU1903: …": MSBuild's diagnostics, not the tool's.
    static readonly Regex MsBuildDiagnostic = new(@"(?:^|[\s:>])(?:error|warning) [A-Z]+\d+\s*:");
    // "Build FAILED.", "1 Error(s)", "0 Warning(s)".
    static readonly Regex MsBuildSummary = new(@"^(?:Build FAILED\.|\d+ (?:Error|Warning)\(s\))$");

    /// <summary>The first line of a failed build's errors, without the node MSBuild prefixes it with (<c>"1>"</c>) or
    /// the project it appends to it (<c>" [/src/Foo.csproj::TargetFramework=net10.0]"</c>).</summary>
    internal static string FirstError(string errors)
    {
        var line = errors.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (line.IndexOf('>') is var node and > 0 && line[..node].All(char.IsAsciiDigit))
        {
            line = line[(node + 1)..].TrimStart();
        }
        return line.EndsWith(']') && line.LastIndexOf(" [", StringComparison.Ordinal) is var open and > 0
            ? line[..open]
            : line;
    }

    // A project's TFMs: TargetFramework (single) or TargetFrameworks (multi). Which of
    // them to build is TfmPolicy's decision — this only reads what MSBuild declares.
    /// <param name="alsoRead">Properties the caller will next read with <see cref="GetProps"/> for the framework it
    /// picks: read in the same evaluation, and kept for that call when the project declares a single framework.</param>
    public string[] DetectTfms(string proj, params string[] alsoRead)
    {
        var read = propertyReads.Tfms(proj, alsoRead);
        // Under FailSoft a suite discovery found is left out, as a failed build leaves it out, and the run goes on.
        if (FailSoft && (!read.Evaluated || read.Tfms.Length == 0))
        {
            throw new BuildFailedException(proj, read.Evaluated
                ? "it declares no TargetFramework"
                : $"its TargetFramework could not be read: {FirstError(read.Stdout + "\n" + read.Stderr)}", "");
        }
        if (!read.Evaluated)
        {
            throw PropertyReadFailed(proj, null, PropertyReads.TfmProps, read.ExitCode, read.Stdout, read.Stderr);
        }
        if (read.Tfms.Length == 0)
        {
            throw ExitException.Refused($"could not detect a TargetFramework for {proj}");
        }
        return read.Tfms;
    }

    /// <summary>As <see cref="DetectTfms"/>, but null where the project can't be evaluated or declares no TFM, rather
    /// than ending the run: for a suite discovery found, which its build may still leave out.</summary>
    public string[]? TryDetectTfms(string proj) => propertyReads.Tfms(proj) is
    {
        Evaluated: true,
        Tfms.Length: > 0
    } read
        ? read.Tfms
        : null;

    /// <summary>Evaluates each project's frameworks, with <c>AlsoRead</c> beside them (<see cref="DetectTfms"/>), all
    /// at once. A read that fails fails when <see cref="DetectTfms"/> takes it.</summary>
    public void ReadTfmsAhead(IEnumerable<(string Proj, string[] AlsoRead)> reads) => propertyReads.TfmsAhead(reads);

    /// <summary>Evaluates each read at once, for <see cref="GetProps"/> to take with the same project, framework and
    /// names. A read that fails fails when it is taken.</summary>
    public void ReadPropsAhead(IEnumerable<(string Proj, string? Tf, string[] Names)> reads) =>
        propertyReads.PropsAhead(reads);

    public string GetProp(string proj, string? projTf, string name) => GetProps(proj, projTf, name)[0];

    // Several properties in ONE msbuild evaluation (~1s each, so batching matters).
    // With multiple -getProperty names msbuild prints JSON: {"Properties":{"A":"…"}};
    // with exactly one it prints the bare value, so both shapes have to be read.
    public string[] GetProps(string proj, string? projTf, params string[] names)
    {
        var (ok, values, exitCode, stdout, stderr) = propertyReads.Props(proj, projTf, names);
        if (!ok)
        {
            throw PropertyReadFailed(proj, projTf, names, exitCode, stdout, stderr);
        }

        return values!;
    }

    // One evaluation's read of names: whether it succeeded, the values, and what MSBuild said.
    PropertyRead ReadProps(string proj, string? projTf, string[] names) =>
        ReadPropsWithFallback(
            dotnetHost,
            () => toolset.IsCompletedSuccessfully ? toolset.Result.Dotnet : null,
            () => Toolset().Dotnet,
            host => RunReadProps(host, proj, projTf, names));

    /// <summary>Uses the already-resolved host once toolset discovery has finished; otherwise
    /// overlaps with it on <paramref name="initialHost"/> and retries on the resolved host if the
    /// initial host fails and <see cref="FindCsc"/> selected a different SDK host (e.g. when
    /// <c>DOTNET_HOST_PATH</c> points to a runtime-only install).</summary>
    internal static PropertyRead ReadPropsWithFallback(
        string initialHost,
        Func<string?> tryResolvedHost,
        Func<string> waitResolvedHost,
        Func<string, PropertyRead> run)
    {
        var alreadyResolved = tryResolvedHost();
        var host = alreadyResolved ?? initialHost;
        PropertyRead read;
        try
        {
            read = run(host);
        }
        catch (Exception) when (alreadyResolved is null)
        {
            var fallback = waitResolvedHost();
            if (PathCanon.Comparer.Equals(fallback, host))
            {
                throw;
            }

            return run(fallback);
        }

        if (read.Ok || alreadyResolved is not null)
        {
            return read;
        }

        var resolved = waitResolvedHost();
        return PathCanon.Comparer.Equals(resolved, host) ? read : run(resolved);
    }

    PropertyRead RunReadProps(string host, string proj, string? projTf, string[] names)
    {
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = projectDir
        };
        // The isolation properties must be on the property READS too, or TargetPath /
        // IntermediateOutputPath would report the target's normal obj/bin while the build
        // emitted into obj/mutato — the single-pass "force the target's Csc" delete would
        // miss, and the two-step instrumented-assembly copy would read a stale path.
        foreach (var a in new[]
        {
            "msbuild",
            proj,
            $"-getProperty:{string.Join(',', names)}",
            $"-p:Configuration={Configuration}",
            "-nologo"
        }.Concat(evalProps).Concat(isolation))
        {
            psi.ArgumentList.Add(a);
        }

        if (projTf is not null)
        {
            psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
        }

        var p = Process.Start(psi)!;
        var pout = p.StandardOutput.ReadToEndAsync();
        var perr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        var outp = pout.Result.Trim();

        // An evaluation that fails prints its diagnostic on STDOUT where the value/JSON would
        // be ("MSBUILD : error MSB4025: The project file could not be loaded…") and exits
        // non-zero. Read as a property value, that text would stand in for a TargetPath or break
        // the JSON parser, so fail here instead, printing what MSBuild said verbatim.
        var read = TryReadProps(names, outp, out var values);
        return new PropertyRead(p.ExitCode == 0 && read, values, p.ExitCode, outp, perr.Result.Trim());
    }

    // The two shapes `msbuild -getProperty:` emits, and nothing else: one name → the bare
    // value (which may legitimately be empty, e.g. an unset TargetFrameworks); several →
    // {"Properties":{…}}. Anything unparseable is a failed evaluation, not a value.
    internal static bool TryReadProps(string[] names, string stdout, out string[]? values)
    {
        values = null;
        if (names.Length == 1)
        {
            values = [stdout];
            return true;
        }

        JsonNode? props;
        try
        {
            props = JsonNode.Parse(stdout)?["Properties"];
        }
        catch (JsonException)
        {
            return false;
        }
        if (props is null)
        {
            return false;
        }

        values = names.Select(n => props[n]?.GetValue<string>() ?? "").ToArray();
        return true;
    }

    // Same contract as FailBuild: say which read broke and hand back MSBuild's own words.
    static ExitException PropertyReadFailed(
        string proj,
        string? projTf,
        string[] names,
        int exitCode,
        string stdout,
        string stderr)
    {
        var tf = projTf is null ? "" : $" ({projTf})";
        return ExitException.Refused([
            "",
            $"── PROPERTY READ FAILED ──  {Path.GetFileName(proj)}{tf}  (exit {exitCode})",
            $"   reading: {string.Join(", ", names)}",
            "",
            (stdout + Environment.NewLine + stderr).Trim()
        ]);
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
            throw ExitException.Refused($"csc-mutato not found: {p}");
        }
        return p;
    }

    // Locate the real csc that MSBuild will use for the target build:
    // <dotnet root>/sdk/<version>/Roslyn/bincore/csc.dll — the layout the SDK's own
    // $(RoslynCoreAssembliesPath) points at. We have to work it out ahead of the build
    // rather than read it off one: setting CscToolPath/CscToolExe REPLACES the Csc task's
    // resolution, so the one component that knows the answer is the one we switch off, and
    // the wrapper needs the real csc before MSBuild is in the room. See CandidateDotnetRoots
    // for how the search mirrors what the task would have done. We must match the SDK the target
    // dir actually resolves to (its global.json), NOT merely the machine-newest SDK — csc
    // and the analyzers MSBuild feeds it come from the same Roslyn, and a mismatch trips
    // CS9057 ("analyzer references a newer compiler than the currently running version"),
    // e.g. with side-by-side previews. So resolve the target's SDK version first and use its csc.
    static (string dotnet, string cscDll) FindCsc(string projectDir, List<string> roots, string host)
    {
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

        // The SDK version `dotnet` resolves from the TARGET repo's directory — this walks up
        // to its global.json, so it is exactly what the build (also run there) will use. Must
        // match the build's SDK: the wrapper hands these csc/analyzers to the same Roslyn.
        // Both asks run at once: neither needs the other's answer, and each starts a host.
        var listing = Task.Run(() => RunDotnet(host, "--list-sdks", projectDir));
        var pinned = ResolveSdkVersion(host, projectDir);

        // Where that host keeps its SDKs, straight from its own mouth. A `dotnet` on PATH is
        // not always a muxer with sdk/ beside it: version managers (asdf, mise, rbenv-style
        // layouts) put a wrapper SHIM on PATH — ~/.asdf/shims/dotnet is an executable script,
        // not a symlink, so there is no link to resolve and nothing but shims in its directory.
        // Deriving the SDK path from where the host FILE lives guesses wrong for every such
        // install; `dotnet --list-sdks` reports the truth for all of them.
        var listed = ParseSdkList(listing.GetAwaiter().GetResult());
        if (pinned is not null && listed.TryGetValue(pinned, out var pinnedDir) && CscIn(
                pinnedDir,
                pinned) is { } pinnedCsc)
        {
            return (host, pinnedCsc);
        }

        // That host could not place the pinned SDK (it predates --list-sdks, or the pin is only
        // installed under a root further down the chain), so fall back to the beside-the-host
        // layout, which is what every non-shim install is.
        foreach (var root in roots)
        {
            var dn = Path.Combine(root, hostName);
            if (pinned is not null && File.Exists(dn) && CscIn(Path.Combine(root, "sdk"), pinned) is { } csc)
            {
                return (dn, csc);
            }
        }

        // Fallback: newest installed SDK, prerelease-aware (a plain Version.Parse on the
        // numeric part alone ties all previews of a band and lets directory order decide).
        var newest = listed.Keys.OrderBy(v => v, SdkVersionComparer.Instance)
            .Select(v => CscIn(listed[v], v)).LastOrDefault(c => c is not null);
        if (newest is not null)
        {
            return (host, newest);
        }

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
            var dn = Path.Combine(root, hostName);
            if (csc is not null && File.Exists(dn))
            {
                return (dn, csc);
            }
        }
        throw new InvalidOperationException(
            "could not locate the real csc.dll. Searched these .NET roots: "
            + (roots.Count == 0 ? "(none found)" : string.Join(", ", roots))
            + $". `{host} --list-sdks` reported: "
            + (listed.Count == 0 ? "(nothing)" : string.Join(", ", listed.Select(s => $"{s.Key} in {s.Value}")))
            + ". mutato resolves csc the way the Csc task does — from DOTNET_HOST_PATH, or the "
            + "`dotnet` on PATH — so a shell that can `dotnet build` this repo can find it.");
    }

    // The .NET roots a traditional build would use, best first. This mirrors Roslyn's
    // RuntimeHostInfo.GetDotNetPathOrDefault(), which is how the Csc task itself locates the
    // host it runs csc.dll on: DOTNET_HOST_PATH, then DOTNET_EXPERIMENTAL_HOST_PATH, then a
    // scan of PATH. The SDK's F# props spell the same chain out in XML —
    // <FscToolPath>$([System.IO.Path]::GetDirectoryName($(DOTNET_HOST_PATH)))</FscToolPath>.
    //
    // DOTNET_ROOT is NOT part of that chain. It tells an apphost where to find a RUNTIME; no
    // part of the build consults it to find a compiler. It comes last, because it is a common
    // manual override and costs nothing to honour once the real chain has had its say.
    internal static List<string> CandidateDotnetRoots(
        Func<string, string?> getEnv,
        Func<string, bool> fileExists,
        Func<string, string>? resolveLink = null)
    {
        resolveLink ??= ResolveLink;
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var roots = new List<string>();

        void AddRoot(string? dir)
        {
            if (!string.IsNullOrEmpty(dir) && fileExists(Path.Combine(dir, hostName)) && seen.Add(dir))
            {
                roots.Add(dir);
            }
        }

        // A host path names the muxer itself; the root is the directory holding it.
        void AddHost(string? hostPath)
        {
            if (!string.IsNullOrEmpty(hostPath) && fileExists(hostPath))
            {
                AddRoot(Path.GetDirectoryName(resolveLink(hostPath)));
            }
        }

        AddHost(getEnv("DOTNET_HOST_PATH"));
        AddHost(getEnv("DOTNET_EXPERIMENTAL_HOST_PATH"));
        foreach (var entry in (getEnv("PATH") ?? "").Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddHost(Path.Combine(entry, hostName));
        }

        AddRoot(getEnv("DOTNET_ROOT"));
        AddRoot(OperatingSystem.IsWindows()
            ? Path.Combine(getEnv("ProgramFiles") ?? @"C:\Program Files", "dotnet")
            : "/usr/local/share/dotnet");
        AddRoot("/usr/share/dotnet");
        return roots;
    }

    // `dotnet` on PATH is routinely a symlink into the real root (/usr/bin/dotnet ->
    // /usr/share/dotnet/dotnet). sdk/ sits beside the TARGET, never beside the link.
    static string ResolveLink(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch
        {
            return path;
        }
    }

    // The csc.dll an SDK of this version would ship, if that SDK is really installed under
    // `sdkDir` (the directory holding version-named SDK directories, e.g. .../dotnet/sdk).
    static string? CscIn(string sdkDir, string version)
    {
        var csc = Path.Combine(sdkDir, version, "Roslyn", "bincore", "csc.dll");
        return File.Exists(csc) ? csc : null;
    }

    // `dotnet --version` in the cwd → the SDK version resolved from the target's global.json
    // (or the machine default when there is none). Null if the query fails for any reason,
    // in which case FindCsc falls back to the newest installed SDK.
    static string? ResolveSdkVersion(string dotnetHost, string workingDir)
        => RunDotnet(dotnetHost, "--version", workingDir)?.Trim() is { Length: > 0 } version ? version : null;

    // `dotnet --list-sdks` prints one "<version> [<directory holding the version dirs>]" per
    // line. Split on the FIRST " [": install paths routinely contain spaces (and on Windows
    // a drive letter), while an SDK version never contains a bracket.
    internal static Dictionary<string, string> ParseSdkList(string? output)
    {
        var sdks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in (output ?? "").Split('\n'))
        {
            var trimmed = line.Trim();
            var open = trimmed.IndexOf(" [", StringComparison.Ordinal);
            if (open > 0 && trimmed.EndsWith(']'))
            {
                // Indexer, not Add: a machine can list the same version twice (two roots on
                // PATH, a bind mount), and a duplicate must not take the whole run down.
                sdks[trimmed[..open]] = trimmed[(open + 2)..^1];
            }
        }

        return sdks;
    }

    // Null on any failure — a missing host, a non-zero exit, a muxer too old for the verb.
    // Every caller has a fallback, so a failed query must degrade, never throw.
    static string? RunDotnet(string dotnetHost, string args, string workingDir)
    {
        try
        {
            var psi = new ProcessStartInfo(dotnetHost, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = workingDir
            };
            var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var outp = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? outp : null;
        }
        catch
        {
            return null;
        }
    }
}
