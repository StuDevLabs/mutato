using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Mutato.Cli;

// `mutato init` — the one-command on-ramp (docs/ERGONOMICS.md):
//   1. find the target/test pair (flags or discovery),
//   2. (opt-in, `--hooks`) add the Mutato.Testing hooks package to the test
//      project (pinned to the tool's own version — the packages ship in lockstep),
//   3. set up the `.mutato/` home (#224): a starter config.json + the .gitignore
//      that keeps reports/ untracked, migrating a legacy mutation-config.json,
//   4. hint at a pinned tool manifest if the repo has none (the CI-friendly setup).
// The hooks package is optional — `mutato` runs fine without it — so init leaves
// it off by default and only adds it when asked with `--hooks`.
// Idempotent: every step skips (with a note) when its output already exists.
public static class InitCommand
{
    public static int Run(string? project, string? testsProject, string? source, bool addHooks, bool plain, string cwd, string? mascot = null)
    {
        string Rel(string p) => Path.GetRelativePath(cwd, p);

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

        var prompted = false;
        if (project is null || testsProject is null)
        {
            if (ProjectPicker.Resolve(cwd, project, testsProject, plain, Console.Error) is not { } choice)
            {
                return 1;
            }

            prompted = choice.Prompted;
            project ??= choice.Pair.Project;
            testsProject ??= choice.Pair.TestsProject;
        }
        project = Path.GetFullPath(project);
        testsProject = Path.GetFullPath(testsProject);
        if (!File.Exists(project))
        {
            Console.Error.WriteLine($"project not found: {project}");
            return 1;
        }
        if (!File.Exists(testsProject))
        {
            Console.Error.WriteLine($"tests project not found: {testsProject}");
            return 1;
        }
        Console.WriteLine($"  target: {Rel(project)}");
        Console.WriteLine($"  tests : {Rel(testsProject)}");
        if (prompted)
        {
            // The picker shouldn't hide the CLI it's a front-end for: show the flags that skip it.
            Console.WriteLine($"  flags : {ProjectPicker.CommandFor(cwd, new ProjectDiscovery.Pair(project, testsProject))}");
        }

        // 1. Hooks package on the test project (also the discovery marker for later runs).
        //    Optional and off by default — `mutato` runs fine without it — so only add
        //    it when `--hooks` is passed.
        if (ProjectDiscovery.HasHooksPackage(testsProject))
        {
            Console.WriteLine("  hooks : Mutato.Testing already referenced — skipped");
        }
        else if (!addHooks)
        {
            Console.WriteLine("  hooks : skipped (optional; pass --hooks to add the Mutato.Testing package)");
        }
        else
        {
            var addArgs = new List<string> { "add", testsProject, "package", "Mutato.Testing", "--version", ToolVersion() };
            if (source is { } src)
            {
                addArgs.Add("--source");
                addArgs.Add(Directory.Exists(src) ? Path.GetFullPath(src) : src);
            }
            var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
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
                Console.Error.WriteLine("adding Mutato.Testing failed — is the package feed configured? (--source <dir|url> for a local feed)");
                return 1;
            }
            Console.WriteLine($"  hooks : added Mutato.Testing {ToolVersion()} to {Path.GetFileName(testsProject)}");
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

        var cfgPath = MutatoDir.ConfigPath(cwd);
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
            File.WriteAllText(cfgPath, StarterConfig(Rel(project), Rel(testsProject), legacy));
            Console.WriteLine(legacy is not null
                ? $"  config: wrote {cfgRel} (migrated from {MutationConfig.LegacyFileName} — the old file can be deleted)"
                : $"  config: wrote {cfgRel}");
        }

        // 3. CI tip: a pinned local tool beats a globally installed one in a pipeline.
        if (FindToolManifest(cwd) is { } manifest)
        {
            Console.WriteLine($"  tool  : manifest found ({Rel(manifest)}) — `dotnet tool install dotnet-mutato` there pins it for CI");
        }
        else
        {
            Console.WriteLine("  tip   : pin the tool for CI:  dotnet new tool-manifest && dotnet tool install dotnet-mutato");
        }

        Console.WriteLine();
        Console.WriteLine("done — run `mutato` for your first score.");
        return 0;
    }

    // The starter config: the `$schema` link, the resolved pair, any values migrated from a
    // legacy mutation-config.json (minus its own pair — flags/discovery just re-resolved
    // that), then the common knobs as `//` lines a user uncomments in place. Every property
    // line ends in a comma (the loader and the schema both allow trailing commas), so any
    // subset of the commented lines can be uncommented without touching its neighbours.
    static string StarterConfig(string project, string testsProject, MutationConfig? legacy)
    {
        var cfg = legacy ?? new MutationConfig();
        cfg.Schema = MutationConfig.SchemaUrl;
        cfg.Project = Portable(project);
        cfg.TestsProject = Portable(testsProject);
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
            ("\"workers\": 4,", "parallel warm hosts (default: CPUs-1)"),
            ("\"timeout\": 10,", "per-mutant budget ceiling, seconds"),
            ("\"configuration\": \"Release\",", "build configuration (default Debug): match what your CI tests"),
            ("\"audit\": 25,", "re-decide 25% of mutants in a 2nd pass to detect leaked static state"),
            ("\"recheck\": false,", "skip the 2nd baseline pass (on by default: idempotence check + cold-route first-touch mutants)"),
            ("\"json\": \".mutato/reports/mutation-report.json\",", "Stryker-schema report"),
            ("\"html\": \".mutato/reports/my-report.html\",", $"HTML report (default: {MutatoDir.DefaultHtmlReportRelative})"),
            .. cfg.Thresholds is null ? [("\"thresholds\": { \"high\": 80, \"break\": 60 },", "score colours; below break exits 2 (CI gate)")] : Array.Empty<(string, string?)>(),
        ];
        var width = knobs.Max(k => k.Setting.Length);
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
        var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.1.0-alpha";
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
