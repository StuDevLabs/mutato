using System.Diagnostics;
using System.Reflection;

namespace Mutato.Cli;

// `mutato init` — the one-command on-ramp (docs/ERGONOMICS.md):
//   1. find the target/test pair (flags or discovery),
//   2. (opt-in, `--hooks`) add the Mutato.Testing hooks package to the test
//      project (pinned to the tool's own version — the packages ship in lockstep),
//   3. set up the `.mutato/` home (#224): a starter config.toml + the .gitignore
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

        // 2. The `.mutato/` home (#224): committed config.toml + a .gitignore hiding only
        //    reports/. A bare-run-created directory carries the self-hiding .gitignore
        //    (`*`) — upgrade exactly that variant; anything the user edited stays theirs.
        var mutatoDir = Path.Combine(cwd, MutatoDir.Name);
        Directory.CreateDirectory(mutatoDir);
        var gitignorePath = Path.Combine(mutatoDir, ".gitignore");
        if (!File.Exists(gitignorePath) || File.ReadAllText(gitignorePath) == MutatoDir.SelfHidingGitIgnore)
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
            // (they were cwd-relative, and config.toml resolves against the same directory
            // — the parent of .mutato/). The old file stays put; config.toml wins.
            var legacyPath = Path.Combine(cwd, MutationConfig.LegacyFileName);
            var legacy = File.Exists(legacyPath) ? MutationConfig.TryLoadLegacyRaw(legacyPath) : null;
            File.WriteAllText(cfgPath, StarterToml(Rel(project), Rel(testsProject), legacy));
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

    // The starter config: the resolved pair, any values migrated from a legacy
    // mutation-config.json (minus its own pair — flags/discovery just re-resolved that),
    // and the common knobs as comments a user uncomments in place.
    static string StarterToml(string project, string testsProject, MutationConfig? legacy)
    {
        var w = new StringWriter();
        w.WriteLine("# Read by `mutato`; any CLI flag overrides. Keys mirror the CLI flag names.");
        w.WriteLine("# Relative paths resolve against this file's parent directory (the folder holding .mutato/).");
        w.WriteLine($"project       = {TomlStr(project)}");
        w.WriteLine($"tests-project = {TomlStr(testsProject)}");
        if (legacy is not null)
        {
            void S(string key, string? v) { if (v is not null) { w.WriteLine($"{key} = {TomlStr(v)}"); } }
            void I(string key, int? v) { if (v is { } i) { w.WriteLine($"{key} = {i}"); } }
            void B(string key, bool? v) { if (v is { } b) { w.WriteLine($"{key} = {(b ? "true" : "false")}"); } }
            S("tests", legacy.Tests);
            S("tf", legacy.Tf);
            S("configuration", legacy.Configuration);
            S("filter", legacy.Filter);
            S("files", legacy.Files);
            S("since", legacy.Since);
            S("test-class", legacy.TestClass);
            S("host", legacy.Host);
            I("workers", legacy.Workers);
            I("timeout", legacy.Timeout);
            I("audit", legacy.Audit);
            B("recheck", legacy.Recheck);
            B("numeric-literals", legacy.NumericLiterals);
            B("data-detail", legacy.DataDetail);
            B(GatedOperators.CollectionLiterals, legacy.CollectionLiterals);
            B(GatedOperators.PatternConstants, legacy.PatternConstants);
            B(GatedOperators.ForceConditionals, legacy.ForceConditionals);
            B(GatedOperators.OptionDefaults, legacy.OptionDefaults);
            B(GatedOperators.BlankPredicates, legacy.BlankPredicates);
            B(GatedOperators.GuardRemoval, legacy.GuardRemoval);
            B(GatedOperators.AssignmentRemoval, legacy.AssignmentRemoval);
            B("include-generated", legacy.IncludeGenerated);
            B("shared-output", legacy.SharedOutput);
            S("json", legacy.Json);
            S("html", legacy.Html);
        }
        w.WriteLine();
        w.WriteLine("# Common knobs (uncomment to use):");
        w.WriteLine("# filter    = \"My.Namespace.OrType\"  # restrict what gets mutated");
        w.WriteLine("# since     = \"origin/main\"          # incremental: only mutate code changed since this git ref");
        w.WriteLine("# workers   = 4                      # parallel warm hosts (default: CPUs-1)");
        w.WriteLine("# timeout   = 10                     # per-mutant budget ceiling, seconds");
        w.WriteLine("# configuration = \"Release\"          # build configuration (default Debug): match what your CI tests");
        w.WriteLine("# audit     = 25                     # re-decide 25% of mutants in a 2nd pass to detect leaked static state");
        w.WriteLine("# recheck   = true                   # run the suite twice at baseline: idempotence check + cold-route first-touch mutants");
        w.WriteLine("# json      = \".mutato/reports/mutation-report.json\"  # Stryker-schema report");
        w.WriteLine($"# html      = \".mutato/reports/my-report.html\"        # HTML report (default: {MutatoDir.DefaultHtmlReportRelative}; --no-html skips it)");
        w.WriteLine();
        if (legacy?.Thresholds is { } th)
        {
            w.WriteLine("[thresholds]");
            if (th.High is { } high) { w.WriteLine($"high  = {high}"); }
            if (th.Break is { } brk) { w.WriteLine($"break = {brk}"); }
        }
        else
        {
            w.WriteLine("# [thresholds]");
            w.WriteLine("# high  = 80");
            w.WriteLine("# break = 60");
        }
        return w.ToString();
    }

    // Forward slashes so the config is portable across OSes.
    static string TomlStr(string s) => $"\"{s.Replace('\\', '/').Replace("\"", "\\\"")}\"";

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
