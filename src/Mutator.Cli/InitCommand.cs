using System.Diagnostics;
using System.Reflection;

namespace Mutator.Cli;

// `mutate init` — the one-command on-ramp (docs/ERGONOMICS.md):
//   1. find the target/test pair (flags or discovery),
//   2. add the DotNetMutate.Testing hooks package to the test project (pinned to
//      the tool's own version — the packages ship in lockstep),
//   3. write a starter mutation-config.json beside the current directory,
//   4. hint at a pinned tool manifest if the repo has none (the CI-friendly setup).
// Idempotent: every step skips (with a note) when its output already exists.
public static class InitCommand
{
    public static int Run(string[] args, string cwd)
    {
        string? Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        string Rel(string p) => Path.GetRelativePath(cwd, p);

        if (args.Contains("--help"))
        {
            Console.WriteLine("""
                mutate init — set a repo up for mutation testing

                  --project <csproj>        project to mutate (auto-discovered if omitted)
                  --tests-project <csproj>  its test project (auto-discovered if omitted)
                  --source <dir|url>        extra NuGet source for the package add
                                            (e.g. a local artifacts folder while unpublished)

                Adds the DotNetMutate.Testing hooks package to the test project, writes
                mutation-config.json, and suggests a pinned tool manifest for CI.
                """);
            return 0;
        }

        var project = Arg("--project");
        var testsProject = Arg("--tests-project");
        if (project is null || testsProject is null)
        {
            if (ProjectDiscovery.Discover(cwd, Console.Error) is not { } pair)
            {
                return 1;
            }

            project ??= pair.Project;
            testsProject ??= pair.TestsProject;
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

        // 1. Hooks package on the test project (also the discovery marker for later runs).
        if (ProjectDiscovery.HasHooksPackage(testsProject))
        {
            Console.WriteLine("  hooks : DotNetMutate.Testing already referenced — skipped");
        }
        else
        {
            var addArgs = new List<string> { "add", testsProject, "package", "DotNetMutate.Testing", "--version", ToolVersion() };
            if (Arg("--source") is { } src)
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
                Console.Error.WriteLine("adding DotNetMutate.Testing failed — is the package feed configured? (--source <dir|url> for a local feed)");
                return 1;
            }
            Console.WriteLine($"  hooks : added DotNetMutate.Testing {ToolVersion()} to {Path.GetFileName(testsProject)}");
        }

        // 2. Starter config. Comments are fine — the loader skips them.
        var cfgPath = Path.Combine(cwd, MutationConfig.DefaultFileName);
        if (File.Exists(cfgPath))
        {
            Console.WriteLine($"  config: {MutationConfig.DefaultFileName} already exists — skipped");
        }
        else
        {
            File.WriteAllText(cfgPath, $$"""
                {
                  // Read by `mutate`; any CLI flag overrides. Relative paths resolve
                  // against this file's directory.
                  "project":      "{{Json(Rel(project))}}",
                  "testsProject": "{{Json(Rel(testsProject))}}",

                  // Common knobs (uncomment to use; the loader allows trailing commas):
                  // "filter":     "My.Namespace.OrType",   // restrict what gets mutated
                  // "workers":    4,                       // parallel warm hosts (default: CPUs-1)
                  // "timeout":    10,                      // per-mutant budget ceiling, seconds
                  // "json":       "mutation-report.json",  // Stryker-schema report
                  // "html":       "mutation-report.html",  // self-contained HTML report
                  // "thresholds": { "high": 80, "break": 60 }
                }

                """);
            Console.WriteLine($"  config: wrote {MutationConfig.DefaultFileName}");
        }

        // 3. CI tip: a pinned local tool beats a globally installed one in a pipeline.
        if (FindToolManifest(cwd) is { } manifest)
        {
            Console.WriteLine($"  tool  : manifest found ({Rel(manifest)}) — `dotnet tool install dotnet-mutate` there pins it for CI");
        }
        else
        {
            Console.WriteLine("  tip   : pin the tool for CI:  dotnet new tool-manifest && dotnet tool install dotnet-mutate");
        }

        Console.WriteLine();
        Console.WriteLine("done — run `mutate` for your first score.");
        return 0;
    }

    // Forward slashes so the config is portable across OSes.
    static string Json(string path) => path.Replace('\\', '/');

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
