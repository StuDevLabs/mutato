using System.CommandLine;

namespace Mutato.Cli;

// The mutato command line. `mutato` runs the mutate pipeline; `mutato init` sets a repo
// up; `--worker` is the hidden self-relaunch the orchestrator spawns per warm host.
// Parsing lives here (System.CommandLine); the work lives in Orchestrator / InitCommand.
public static class CliApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Shared options (the mutate run, and — for --tests/--host/--test-class — the
        // hidden worker relaunch too). Nullable value options stay null when unset so the
        // orchestrator can tell "unset" from "default" when merging the config file.
        var config = new Option<string?>("--config")
        { Description = "config file (default: ./mutation-config.json); CLI flags override its values" };
        var project = new Option<string?>("--project", "--source-project")
        { Description = "project to mutate (config / auto-discovered if omitted)" };
        var tests = new Option<string?>("--tests")
        { Description = "test assembly (.dll) that exercises the target" };
        var testsProject = new Option<string?>("--tests-project")
        { Description = "single-pass build: build the test project through csc-mutato (target instrumented, rest passthrough+incremental) and locate the test assembly from it — no separate instrument build" };
        var tf = new Option<string?>("--tf")
        { Description = "target framework to build (default: auto-detect, matched to the test assembly's runtime)" };
        var target = new Option<string?>("--target")
        { Description = "the test-dir copy of the target to overwrite (default: derived from the project)" };
        var filter = new Option<string?>("--filter")
        { Description = "restrict mutation to this type / namespace prefix" };
        var files = new Option<string?>("--files")
        { Description = "restrict mutation to source files matching these globs (comma-separated, e.g. \"Window*.cs,**/Retry/*.cs\"); scopes single-partial-type libraries a type --filter can't" };
        var testClass = new Option<string?>("--test-class")
        { Description = "restrict the tests run to this class (default: all)" };
        var host = new Option<string?>("--host")
        { Description = "warm-host flavour: xunit (in-process xUnit v3), mtp (framework-agnostic Microsoft.Testing.Platform), tunit-direct (opt-in fast TUnit). Default: auto-detect" };
        var workers = new Option<int?>("--workers", "-w")
        { Description = "parallel warm workers (default: CPUs-1)" };
        var timeout = new Option<int?>("--timeout")
        { Description = "per-mutant budget ceiling in seconds (default 10)" };
        var numericLiterals = new Option<bool>("--numeric-literals")
        { Description = "also mutate numeric literals (noisy; off by default)" };
        var dataDetail = new Option<bool>("--data-detail")
        { Description = "mutate every entry of large static data tables as a separate 'data coverage' bucket (excluded from the score). Default: each table is one collapsed mutant" };
        var plain = new Option<bool>("--plain")
        { Description = "line-oriented output (no live dashboard); automatic when output is redirected or NO_COLOR is set" };
        var baselineOnly = new Option<bool>("--baseline-only")
        { Description = "instrument + baseline, then stop" };
        var json = new Option<string?>("--json")
        { Description = "write a Stryker-schema mutation report to this file" };
        var html = new Option<string?>("--html")
        { Description = "write a self-contained HTML report to this file" };
        var wrapper = new Option<string?>("--wrapper")
        { Description = "csc-mutato override (default: bundled beside mutato)" };

        // Internal self-relaunch: the orchestrator spawns `--worker` warm/coverage hosts,
        // reusing --tests/--host/--test-class above. Hidden from help.
        var worker = new Option<bool>("--worker") { Hidden = true };

        var root = new RootCommand(RootDescription)
        {
            config, project, tests, testsProject, tf, target, filter, files, testClass, host,
            workers, timeout, numericLiterals, dataDetail, plain, baselineOnly, json, html, wrapper, worker,
        };
        root.SetAction(async (pr, _) =>
        {
            if (pr.GetValue(worker))
            {
                if (pr.GetValue(tests) is not { } workerTests)
                {
                    Console.Error.WriteLine("--worker requires --tests <dll>");
                    return 1;
                }
                return await WorkerEntry.RunAsync(workerTests, pr.GetValue(host), pr.GetValue(testClass));
            }

            var opts = new MutateOptions(
                Config: pr.GetValue(config),
                Project: pr.GetValue(project),
                Tests: pr.GetValue(tests),
                TestsProject: pr.GetValue(testsProject),
                Tf: pr.GetValue(tf),
                Target: pr.GetValue(target),
                Filter: pr.GetValue(filter),
                Files: pr.GetValue(files),
                TestClass: pr.GetValue(testClass),
                Host: pr.GetValue(host),
                Workers: pr.GetValue(workers),
                Timeout: pr.GetValue(timeout),
                NumericLiterals: pr.GetValue(numericLiterals),
                DataDetail: pr.GetValue(dataDetail),
                Plain: pr.GetValue(plain),
                BaselineOnly: pr.GetValue(baselineOnly),
                Json: pr.GetValue(json),
                Html: pr.GetValue(html),
                Wrapper: pr.GetValue(wrapper));
            return await Orchestrator.RunAsync(opts);
        });

        root.Subcommands.Add(BuildInitCommand());

        return await root.Parse(args).InvokeAsync();
    }

    // `mutato init` — the one-command repo on-ramp (docs/ERGONOMICS.md).
    static Command BuildInitCommand()
    {
        var project = new Option<string?>("--project")
        { Description = "project to mutate (auto-discovered if omitted)" };
        var testsProject = new Option<string?>("--tests-project")
        { Description = "its test project (auto-discovered if omitted)" };
        var source = new Option<string?>("--source")
        { Description = "extra NuGet source for the package add (e.g. a local artifacts folder while unpublished)" };

        var init = new Command("init",
            "Set a repo up for mutation testing: add the Mutato.Testing hooks package to the "
          + "test project, write a starter mutation-config.json, and suggest a pinned tool "
          + "manifest for CI.")
        { project, testsProject, source };
        init.SetAction(pr => InitCommand.Run(
            pr.GetValue(project), pr.GetValue(testsProject), pr.GetValue(source), Directory.GetCurrentDirectory()));
        return init;
    }

    const string RootDescription = """
        mutato — mutation testing via type-aware source rewrite (csc-mutato).

        First time in a repo? `mutato init` adds the Mutato.Testing hooks package to the
        test project and writes a starter mutation-config.json. With no --project/--tests,
        mutato reads ./mutation-config.json if present, else auto-discovers a target/test
        project pair under the current directory (preferring tests that reference
        Mutato.Testing).

        Cooperative hooks (optional): reference Mutato.Testing from the test project and wire
        MutationTesting.CancellationToken/DeclareOperationSize or MutationTimeGuard.Wrap(timeProvider) where your
        tests control time/waiting — slow/deadlocking mutants then die at the request site
        instead of hanging to the timeout. Inert under a normal test run.

        e.g.  mutato --project src/Polly.Core/Polly.Core.csproj \
                     --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
                     --filter Polly.Retry.RetryHelper -w 4
        """;
}
