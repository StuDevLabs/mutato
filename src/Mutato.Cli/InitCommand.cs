using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;

namespace Mutato.Cli;

// `mutato init` — the one-command on-ramp (docs/ERGONOMICS.md):
//   1. find the targets and their test projects (flags, discovery, or two checklists, ADR 0002),
//   2. (opt-in, `--hooks`) add the Mutato.Testing hooks package to every test
//      project (pinned to the tool's own version — the packages ship in lockstep),
//   3. set up the `.mutato/` home (#224): a starter config.json + the .gitignore
//      that keeps reports/ untracked, migrating a legacy mutation-config.json and —
//      when asked — importing an existing Stryker.NET config (StrykerImport),
//   4. hint at a pinned tool manifest if the repo has none (the CI-friendly setup).
// The hooks package is optional — `mutato` runs fine without it — so init leaves
// it off by default and only adds it when asked with `--hooks`.
// Idempotent: every step skips (with a note) when its output already exists.
public static class InitCommand
{
    /// <summary>What to do with a Stryker.NET config init finds: ask on a terminal (and skip
    /// without one), import it (`--from-stryker`), or leave it be (`--no-stryker`).</summary>
    public enum StrykerMode
    {
        Ask,
        Import,
        Skip
    }

    /// <summary>What the Stryker config at <paramref name="strykerConfig"/> says about the defaults: the project it names
    /// and its test-projects as full paths. Null for no config, a YAML one, or one that doesn't parse.</summary>
    internal static ProjectPicker.StrykerHint? StrykerHint(string? strykerConfig)
    {
        if (strykerConfig is not { } rs || StrykerImport.IsYaml(rs)
            || StrykerImport.Parse(File.ReadAllText(rs), out _) is not { } options)
        {
            return null;
        }
        var named = StrykerImport.Map(options, "");
        var dir = Path.GetDirectoryName(rs)!;
        return new ProjectPicker.StrykerHint(
            named.ProjectName,
            [.. named.TestProjects.Select(t => Path.GetFullPath(Path.Combine(dir, t.Replace('\\', '/'))))]);
    }

    public static int Run(IReadOnlyList<string>? projects, IReadOnlyList<string>? testsProjects, string? source, bool addHooks,
        bool plain, string cwd, string? mascot = null, StrykerMode stryker = StrykerMode.Ask, string? strykerPath = null,
        bool yes = false)
    {
        string Rel(string p) => Path.GetRelativePath(cwd, p);

        projects = projects is { Count: > 0 } ? projects : null;
        testsProjects = testsProjects is { Count: > 0 } ? testsProjects : null;
        // A --tests-project given to init wins over a Stryker config's test-projects, as any flag wins.
        var testsGiven = testsProjects is not null;

        // The mascot lives here and nowhere else on the hot path: init is a one-time, interactive
        // ceremony, so his rows cost a user nothing on the runs they actually repeat. (A splash on
        // every `mutato` would spend a dozen scrollback rows per run forever — the same trade
        // LiveRunUi's progressive reveal exists to refuse.)
        var mascotMode = Mascot.ParseMode(mascot);
        if (mascotMode == Mascot.Mode.Debug)
        {
            Mascot.Diagnose(mascotMode, plain, Console.Error);
        }

        if (Mascot.ShouldShow(mascotMode, plain))
        {
            var drawn = Mascot.Write(
                captionMarkup: "[bold cyan]mutato[/]\n[dim]mutation testing[/]\n[dim]for .NET[/]\n\n[dim]let's set this repo up.[/]",
                debug: mascotMode == Mascot.Mode.Debug);

            // Ctrl-C through the splash is Ctrl-C through init. He has already settled and parked
            // the cursor below himself by the time this is read, so leaving is just a return —
            // 130 being the shell's "died of SIGINT", the same code AbortSignal's aborts use.
            if (drawn == Mascot.WriteResult.Interrupted)
            {
                return 130;
            }

            Console.WriteLine();
        }

        // An explicit --from-stryker <path> must exist — the user asked for that file. Checked
        // before anything is written.
        string? explicitStryker = null;
        if (strykerPath is not null)
        {
            explicitStryker = Path.GetFullPath(strykerPath, cwd);
            if (!File.Exists(explicitStryker))
            {
                Console.Error.WriteLine($"stryker config not found: {explicitStryker}");
                return 1;
            }
        }

        // A Stryker config beside init that names its project / test-projects shapes the defaults: its project is
        // the checked target when it names one, its test-projects the checked suites. Never a flag. Not with --no-stryker.
        var rootStryker = explicitStryker ?? StrykerImport.Find(cwd);
        var hint = stryker != StrykerMode.Skip ? StrykerHint(rootStryker) : null;

        // init's other options, for the command it prints in place of a prompt.
        var flags = (addHooks ? " --hooks" : "")
            + (source is null ? "" : $" --source {ProjectPicker.Quote(source)}")
            + stryker switch
            {
                StrykerMode.Import => strykerPath is null
                    ? " --from-stryker"
                    : $" --from-stryker {ProjectPicker.Quote(strykerPath)}",
                StrykerMode.Skip => " --no-stryker",
                _ => "",
            };

        var how = ProjectPicker.How.Settled;
        string? why = null;
        if (projects is null || testsProjects is null)
        {
            if (ProjectPicker.ResolveSets(
                    cwd,
                    projects,
                    testsProjects,
                    plain,
                    Console.Error,
                    hint,
                    yes,
                    flags) is not { } choice)
            {
                return 1;
            }

            how = choice.How;
            why = choice.Why;
            projects ??= choice.Targets;
            testsProjects ??= choice.Suites;
        }
        projects = [.. projects.Select(p => Path.GetFullPath(p, cwd)).Distinct(PathCanon.Comparer)];
        testsProjects = [.. testsProjects.Select(p => Path.GetFullPath(p, cwd)).Distinct(PathCanon.Comparer)];
        if (projects.FirstOrDefault(p => !File.Exists(p)) is { } missingProject)
        {
            Console.Error.WriteLine($"project not found: {missingProject}");
            return 1;
        }
        if (testsProjects.FirstOrDefault(p => !File.Exists(p)) is { } missingTests)
        {
            Console.Error.WriteLine($"tests project not found: {missingTests}");
            return 1;
        }
        for (var i = 0; i < projects.Count; i++)
        {
            Console.WriteLine($"  {(i == 0 ? "target:" : "       ")} {Rel(projects[i])}");
        }
        for (var i = 0; i < testsProjects.Count; i++)
        {
            Console.WriteLine($"  {(i == 0 ? "tests :" : "       ")} {Rel(testsProjects[i])}");
        }
        // The lists shouldn't hide the CLI they're a front-end for: show the flags that skip them.
        var command = ProjectPicker.CommandFor(cwd, projects, testsProjects);
        switch (how)
        {
            case ProjectPicker.How.Prompted:
                Console.WriteLine($"  flags : {command}");
                break;
            case ProjectPicker.How.Hinted:
                Console.WriteLine($"  flags : {command}  (picked by {Rel(rootStryker!)}'s project/test-projects)");
                break;
            case ProjectPicker.How.TookDefaults:
                // --yes settled an ambiguous repo: say so, and how to pick otherwise.
                Console.WriteLine(why is null
                    ? $"  flags : {command}  (--yes took the suggestion)"
                    : $"  flags : {command}  (--yes took the top suggestion: {why})");
                break;
        }

        // The Stryker config Stryker itself would read: from init's root, else (the folder its
        // docs recommend) the test project's, else the nearest folder between the two (a config
        // kept beside the solution). Decided before any file is written, so a Ctrl-C at the
        // prompt leaves the repo untouched.
        var cfgPath = MutatoDir.ConfigPath(cwd);
        MutationConfig? fromStryker = null;
        var testsDir = Path.GetDirectoryName(testsProjects[0])!;
        if ((rootStryker ?? StrykerImport.FindAbove(testsDir, cwd)) is { } strykerFile)
        {
            var interactive = !(RunUi.IsPlain(plain) || Console.IsInputRedirected);
            if (!TryImportStryker(strykerFile, stryker, File.Exists(cfgPath), interactive, cwd,
                    projects, testsProjects, testsGiven, shapedDefaults: strykerFile == rootStryker, out fromStryker))
            {
                Console.Error.WriteLine("cancelled — nothing written.");
                return 130;
            }
        }

        // Source-level Stryker scoping: report each `// Stryker disable` with its tool-neutral
        // equivalent (#466). Read-only, so it runs whether or not the config was imported.
        if (stryker != StrykerMode.Skip)
        {
            foreach (var dir in projects.Select(p => Path.GetDirectoryName(p)!).Distinct(PathCanon.Comparer))
            {
                ReportStrykerComments(dir, cwd);
            }
        }

        // 1. Hooks package on every test project (also the discovery marker for later runs).
        //    Optional and off by default — `mutato` runs fine without it — so only add
        //    it when `--hooks` is passed.
        foreach (var testsProject in testsProjects)
        {
            if (!AddHooks(testsProject, addHooks, source))
            {
                return 1;
            }
        }
        if (!addHooks && !testsProjects.All(ProjectDiscovery.HasHooksPackage))
        {
            Console.WriteLine("  hooks : skipped (optional; pass --hooks to add the Mutato.Testing package)");
        }

        // 2. The `.mutato/` home (#224): committed config.json + a .gitignore hiding only
        //    reports/. A bare-run-created directory carries the self-hiding .gitignore
        //    (`*`) — upgrade exactly that variant (current or earlier text); anything the
        //    user edited stays theirs.
        var mutatoDir = Path.Combine(cwd, MutatoDir.Name);
        Directory.CreateDirectory(mutatoDir);
        var gitignorePath = Path.Combine(mutatoDir, ".gitignore");
        if (!File.Exists(gitignorePath) || MutatoDir.IsGeneratedSelfHiding(File.ReadAllText(gitignorePath)))
        {
            File.WriteAllText(gitignorePath, MutatoDir.CommittableGitIgnore);
        }

        var cfgRel = Rel(cfgPath);
        if (File.Exists(cfgPath))
        {
            Console.WriteLine($"  config: {cfgRel} already exists — skipped");
        }
        else
        {
            // A pre-.mutato mutation-config.json migrates: its values carry over verbatim
            // (they were cwd-relative, and config.json resolves against the same directory
            // — the parent of .mutato/). The old file stays put; config.json wins.
            var legacyPath = Path.Combine(cwd, MutationConfig.LegacyFileName);
            var legacy = File.Exists(legacyPath) ? MutationConfig.TryLoadLegacyRaw(legacyPath) : null;
            File.WriteAllText(
                cfgPath,
                StarterConfig([.. projects.Select(Rel)], [.. testsProjects.Select(Rel)], legacy, fromStryker));
            Console.WriteLine((legacy, fromStryker) switch
            {
                (not null, _) => $"  config: wrote {cfgRel} (migrated from {MutationConfig.LegacyFileName} — the old file can be deleted)",
                (null, not null) => $"  config: wrote {cfgRel} (with the Stryker settings above)",
                _ => $"  config: wrote {cfgRel}",
            });
        }

        // 3. CI tip: a pinned local tool beats a globally installed one in a pipeline.
        if (FindToolManifest(cwd) is { } manifest)
        {
            Console.WriteLine(
                $"  tool  : manifest found ({Rel(manifest)}) — `dotnet tool install dotnet-mutato` there pins it for CI");
        }
        else
        {
            Console.WriteLine(
                "  tip   : pin the tool for CI:  dotnet new tool-manifest && dotnet tool install dotnet-mutato");
        }

        Console.WriteLine();
        Console.WriteLine("done — run `mutato` for your first score.");
        return 0;
    }

    // Add the hooks package to one test project when asked, and say what was done. False when `dotnet add` failed.
    static bool AddHooks(string testsProject, bool addHooks, string? source)
    {
        var name = Path.GetFileName(testsProject);
        if (ProjectDiscovery.HasHooksPackage(testsProject))
        {
            Console.WriteLine($"  hooks : Mutato.Testing already referenced by {name} — skipped");
            return true;
        }
        if (!addHooks)
        {
            return true;
        }

        var addArgs = new List<string>
        {
            "add",
            testsProject,
            "package",
            "Mutato.Testing",
            "--version",
            ToolVersion()
        };
        if (source is { } src)
        {
            addArgs.Add("--source");
            addArgs.Add(Directory.Exists(src) ? Path.GetFullPath(src) : src);
        }
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in addArgs)
        {
            psi.ArgumentList.Add(a);
        }

        var p = Process.Start(psi)!;
        var pout = p.StandardOutput.ReadToEndAsync();
        var perr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            Console.Error.WriteLine(pout.Result);
            Console.Error.WriteLine(perr.Result);
            Console.Error.WriteLine(
                "adding Mutato.Testing failed — is the package feed configured? (--source <dir|url> for a local feed)");
            return false;
        }
        Console.WriteLine($"  hooks : added Mutato.Testing {ToolVersion()} to {name}");
        return true;
    }

    /// <summary>
    /// The report for a Stryker config's test-projects (<paramref name="strykerSuites"/>, relative to
    /// <paramref name="cwd"/>), which init never imports over its own <paramref name="suites"/>: each one init left out,
    /// by path, so a dropped suite is visible; or, with none left out, the key alone.
    /// </summary>
    internal static IReadOnlyList<StrykerImport.Dropped> SuitesNotImported(IReadOnlyList<string> strykerSuites,
        IReadOnlyList<string> suites, string cwd, bool testsGiven, bool shapedDefaults)
    {
        var leftOut = strykerSuites
            .Where(s => !suites.Contains(Path.GetFullPath(s, cwd), PathCanon.Comparer))
            .ToList();
        if (leftOut.Count == 0)
        {
            return [new("test-projects", testsGiven
                ? "--tests-project given to init wins"
                : shapedDefaults
                    ? "init chose the test projects above, with these checked by default"
                    : "init chose the test projects above")];
        }
        var why = testsGiven
            ? "not among the --tests-project given to init, which wins"
            : "not among the test projects init chose above";
        return [.. leftOut.Select(s => new StrykerImport.Dropped($"test-projects {s}", why))];
    }

    // Report a found Stryker config and, when the mode (or the user, at the prompt) says so,
    // map it. Always prints what was or wasn't done. `imported` is the config keys to write, or
    // null. Returns false only when the user hit Ctrl-C at the prompt.
    //
    // Non-interactive runs default to NOT importing: init in a script or CI must not change
    // what later runs do based on a file the caller never mentioned — an imported since narrows
    // every run to the diff, and thresholds.break gates the exit code. --from-stryker opts in.
    //
    // The test projects init writes are the ones it chose (flags, lists or defaults): a Stryker config's test-projects
    // shape the second list's defaults, so they are never imported over that choice.
    static bool TryImportStryker(string file, StrykerMode mode, bool configExists, bool interactive, string cwd,
        IReadOnlyList<string> targets, IReadOnlyList<string> suites, bool testsGiven, bool shapedDefaults,
        out MutationConfig? imported)
    {
        imported = null;
        var rel = Path.GetRelativePath(cwd, file);
        const string Indent = "           ";

        if (StrykerImport.IsYaml(file))
        {
            Console.WriteLine(
                $"  stryker: found {rel} — not imported: YAML Stryker configs aren't read; copy its settings into .mutato/config.json by hand");
            return true;
        }
        if (mode == StrykerMode.Skip)
        {
            Console.WriteLine($"  stryker: found {rel} — not imported (--no-stryker)");
            return true;
        }
        if (configExists)
        {
            Console.WriteLine(
                $"  stryker: found {rel} — not imported: {MutatoDir.Name}/{MutatoDir.ConfigFileName} already exists (init never rewrites it)");
            return true;
        }
        if (StrykerImport.Parse(File.ReadAllText(file), out var error) is not { } options)
        {
            Console.WriteLine($"  stryker: found {rel} — not imported: can't read it as a Stryker config ({error})");
            return true;
        }

        // Stryker's mutate globs are relative to its one project's folder, and mutato's files scopes every target of a
        // run: with several targets, globs anchored on one would leave the others with no mutants at all. So they're
        // mapped only for a single target, and otherwise left for the user to set (StrykerImport.MapMutate).
        var anchor = targets.Count == 1 ? targets[0] : null;
        var projectDir = anchor is null
            ? null
            : Path.GetRelativePath(cwd, Path.GetDirectoryName(anchor)!).Replace('\\', '/');
        var configDir = Path.GetRelativePath(cwd, Path.GetDirectoryName(file)!).Replace('\\', '/');
        var mapping = StrykerImport.Map(
            options,
            projectDir == "." ? "" : projectDir,
            configDir == "." ? "" : configDir);
        if (mapping.Config.TestsProject is { } strykerSuites)
        {
            // The test projects are init's choice above; the Stryker list was only its default, or lost to a flag.
            mapping.Config.TestsProject = null;
            mapping = mapping with
            {
                Imported = [.. mapping.Imported.Where(i => !i.StartsWith("tests-project ", StringComparison.Ordinal))],
                NotImported = [.. mapping.NotImported, .. SuitesNotImported(strykerSuites, suites, cwd, testsGiven,
                    shapedDefaults)],
            };
        }
        if (mapping.Imported.Count == 0)
        {
            Console.WriteLine($"  stryker: found {rel} — nothing in it maps to a mutato setting");
            PrintDropped();
            return true;
        }

        var answer = mode == StrykerMode.Import ? StrykerPrompt.Answer.Import : StrykerPrompt.Answer.Skip;
        if (mode == StrykerMode.Ask && interactive)
        {
            try
            {
                answer = StrykerPrompt.Ask(rel, mapping);
            }
            catch
            {
                // The terminal refused live rendering: fall back to the non-interactive answer.
                interactive = false;
            }
        }
        if (answer == StrykerPrompt.Answer.Abort)
        {
            return false;
        }
        if (answer == StrykerPrompt.Answer.Skip)
        {
            Console.WriteLine(interactive
                ? $"  stryker: found {rel} — not imported (declined)"
                : $"  stryker: found {rel} — not imported; pass --from-stryker to carry over {string.Join(", ", mapping.Imported.Select(i => i.Split(' ')[0]))}");
            return true;
        }

        imported = mapping.Config;
        Console.WriteLine($"  stryker: found {rel} — imported:");
        foreach (var i in mapping.Imported)
        {
            Console.WriteLine($"{Indent}  {i}");
        }
        PrintDropped();
        var above = targets.Count == 1 && suites.Count == 1 ? "the pair above" : "the projects above";
        switch (StrykerImport.Agrees(mapping, Path.GetDirectoryName(file)!, targets, suites))
        {
            case true:
                Console.WriteLine($"{Indent}its {Named()} matches {above}");
                break;
            case false:
                // Discovery (or the flags) stays in charge — say so rather than override it.
                Console.WriteLine(
                    $"{Indent}its {Named()} doesn't match {above} — kept them; pass --project/--tests-project to change it");
                break;
        }
        return true;

        void PrintDropped()
        {
            if (mapping.NotImported.Count == 0)
            {
                return;
            }
            Console.WriteLine($"{Indent}not imported:");
            foreach (var d in mapping.NotImported)
            {
                Console.WriteLine($"{Indent}  {d.Key} — {d.Why}");
            }
        }

        string Named() => string.Join(" + ", new[]
        {
            mapping.ProjectName is { } p ? $"project {p}" : null,
            mapping.TestProjects.Count > 0
                ? $"test-projects {string.Join(", ", mapping.TestProjects)}"
                : null,
        }.OfType<string>());
    }

    // The starter config: the `$schema` link, the resolved pair, any values migrated from a
    // legacy mutation-config.json (minus its own pair — flags/discovery just re-resolved
    // that) or imported from a Stryker config (the legacy file wins a key both set), then the
    // common knobs not already set, as `//` lines a user uncomments in place. Every property
    // line ends in a comma (the loader and the schema both allow trailing commas), so any
    // subset of the commented lines can be uncommented without touching its neighbours.
    // mutato doesn't read Stryker's comments. A region of whole declarations maps to
    // [ExcludeFromCodeCoverage]; anything else is named with the reason it has no equivalent.
    static void ReportStrykerComments(string projectDir, string cwd)
    {
        const string Indent = "             ";
        var found = StrykerComments.Sources(projectDir)
            .SelectMany(f => StrykerComments.Scan(File.ReadAllText(f)).Select(r => (File: f, Region: r)))
            .ToList();
        if (found.Count == 0)
        {
            return;
        }

        Console.WriteLine(
            $"  stryker: {found.Count} `// Stryker disable` comment{(found.Count == 1 ? "" : "s")} in the source; mutato doesn't read them:");
        foreach (var (file, r) in found)
        {
            var at = $"{Path.GetRelativePath(cwd, file).Replace('\\', '/')}:{r.Line}";
            Console.WriteLine(r.Why is null
                ? $"{Indent}{at}  add {r.Attribute} to {string.Join(", ", r.Declarations)}"
                : $"{Indent}{at}  no equivalent: it {r.Why}");
        }
    }

    static string StarterConfig(
        IReadOnlyList<string> projects,
        IReadOnlyList<string> testsProjects,
        MutationConfig? legacy,
        MutationConfig? stryker = null)
    {
        var cfg = legacy ?? new MutationConfig();
        if (stryker is not null)
        {
            cfg.Since ??= stryker.Since;
            cfg.Files ??= stryker.Files;
            cfg.Workers ??= stryker.Workers;
            cfg.Configuration ??= stryker.Configuration;
            cfg.Tf ??= stryker.Tf;
            cfg.IgnoreMethods ??= stryker.IgnoreMethods;
            if (stryker.Thresholds is { } t)
            {
                // A legacy threshold wins, and keeps the basis it was written for (covered, unless it says
                // otherwise): adopting Stryker's "all" under it would change what its break gates (CodeRabbit).
                bool legacyThresholds = cfg.Thresholds is { High: not null } or { Break: not null };
                cfg.Thresholds ??= new MutationConfig.ThresholdConfig();
                cfg.Thresholds.High ??= t.High;
                cfg.Thresholds.Break ??= t.Break;
                if (!legacyThresholds)
                {
                    cfg.Thresholds.Basis ??= t.Basis;
                }
            }
        }
        cfg.Schema = MutationConfig.SchemaUrl;
        // A plain string for one value, an array for several (StringOrArrayConverter, ADR 0002).
        cfg.Project = [.. projects.Select(p => Portable(p))];
        cfg.TestsProject = [.. testsProjects.Select(p => Portable(p))];
        cfg.Tests = Portable(cfg.Tests);
        cfg.Json = Portable(cfg.Json);
        cfg.Html = Portable(cfg.Html);

        var json = cfg.ToJson().TrimEnd();
        var w = new StringWriter();
        w.Write(json[..^1].TrimEnd()); // drop the closing brace, re-added below
        w.WriteLine(",");
        w.WriteLine();
        w.WriteLine("  // Common settings (uncomment to use). Keys mirror the CLI flag names; any flag");
        w.WriteLine("  // overrides its key. Relative paths resolve against the folder holding .mutato/.");
        (string Setting, string? Note)[] knobs =
        [
            ("\"filter\": \"My.Namespace.OrType\",", "restrict what gets mutated"),
            ("\"since\": \"origin/main\",", "incremental: only mutate code changed since this git ref"),
            ("\"workers\": 4,", "parallel warm hosts (default: physical cores, at most CPUs-1)"),
            ("\"timeout\": 10,", "per-mutant budget ceiling, seconds"),
            ("\"configuration\": \"Release\",", "build configuration (default Debug): match what your CI tests"),
            ("\"audit\": 25,", "re-decide 25% of mutants in a 2nd pass to detect leaked static state"),
            ("\"recheck\": false,", "skip the 2nd baseline pass (on by default: idempotence check + cold-route first-touch mutants)"),
            ("\"json\": \".mutato/reports/mutation-report.json\",", "Stryker-schema report"),
            ("\"html\": \".mutato/reports/my-report.html\",", $"HTML report (default: {MutatoDir.DefaultHtmlReportRelative})"),
            .. cfg.Thresholds is null
                ? [("\"thresholds\": { \"high\": 80, \"break\": 60 },", "score colours; below break exits 2 (CI gate)")]
                : Array.Empty<(string, string?)>(),
        ];
        // A key the config already sets (migrated or imported) isn't offered again as a comment.
        using var written = JsonDocument.Parse(json);
        var present = written.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        knobs = [.. knobs.Where(k => !present.Contains(k.Setting[1..k.Setting.IndexOf('"', 1)]))];
        // Empty when a migrated config already sets every knob: nothing to pad, and Max would throw.
        var width = knobs.Select(k => k.Setting.Length).DefaultIfEmpty().Max();
        foreach (var (setting, note) in knobs)
        {
            w.WriteLine(note is null ? $"  // {setting}" : $"  // {setting.PadRight(width)}  // {note}");
        }
        w.WriteLine("}");
        return w.ToString();
    }

    // Forward slashes so the config is portable across OSes.
    [return: NotNullIfNotNull(nameof(p))]
    static string? Portable(string? p) => p?.Replace('\\', '/');

    static string ToolVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.0-alpha";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    static string? FindToolManifest(string from)
    {
        for (var dir = new DirectoryInfo(from); dir is not null; dir = dir.Parent)
        {
            var m = Path.Combine(dir.FullName, ".config", "dotnet-tools.json");
            if (File.Exists(m))
            {
                return m;
            }
        }
        return null;
    }
}
