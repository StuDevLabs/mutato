using System.CommandLine;
using System.CommandLine.StaticCompletions;
using Mutato.Cli.Infra;
using Mutato.Cli.Records;
using Mutato.Cli.Run;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Commands;

// The mutato command line. `mutato` runs the mutate pipeline; `mutato init` sets a repo
// up. The warm workers are not mutato processes: see WorkerPool and the agent (src/Mutato.Agent).
// Parsing lives here (System.CommandLine); the work lives in Orchestrator / InitCommand.
internal static class CliApp
{
    public static Task<int> RunAsync(string[] args) =>
        // Ctrl-C is owned by the orchestrator's AbortSignal (graceful abort: stop scheduling,
        // report partial results, exit 130). System.CommandLine's own termination handling
        // would hard-kill the process 2s after the signal, cutting that wind-down off mid-report.
        BuildRoot().Parse(args).InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null });

    /// <summary>Runs a command that may stop early: an <see cref="ExitException"/> from below ends it with its code,
    /// once its message is said.</summary>
    internal static async Task<int> UntilStopped(Func<Task<int>> command)
    {
        try
        {
            return await command();
        }
        catch (ExitException stop)
        {
            if (stop.Message.Length > 0)
            {
                Console.Error.WriteLine(stop.Message);
            }

            return stop.ExitCode;
        }
    }

    /// <summary>The whole command line: <c>mutato</c> (the mutate run), its verbs and their actions.</summary>
    internal static RootCommand BuildRoot()
    {
        var time = TimeProvider.System;
        // Shared options (the mutate run and its `run` verb). Nullable value options stay null when unset so the
        // orchestrator can tell "unset" from "default" when merging the config file.
        var config = new Option<string?>("--config")
        {
            Description = "config file (default: .mutato/config.json, or .mutato/config.jsonc); CLI flags override its values"
        };
        var project = new Option<string[]>("--project")
        {
            Description = "project to mutate (config / auto-discovered if omitted). Repeatable: every target the tests project reaches is mutated and scored in one run"
        };
        var tests = new Option<string?>("--test-assembly", "--tests")
        {
            Description = "a prebuilt test assembly (.dll) that exercises the target, run instead of building a test project"
        };
        var testsProject = new Option<string[]>("--test-project")
        {
            Description = "single-pass build: build the test project through csc-mutato (target instrumented, rest passthrough+incremental) and locate the test assembly from it — no separate instrument build. Repeatable: each suite is scored in turn, and a mutant one kills is not run by the next"
        };
        var tf = new Option<string?>("--target-framework", "--tf")
        {
            Description = "target framework to build, for the project under mutation (its nearest build when it has no such one) and for the test project when it targets it (default: the test project's newest, and the project's build matched to it)"
        };
        var configuration = new Option<string?>("--configuration", "-c")
        {
            Description = "MSBuild configuration to build and mutate (default: Debug). Use the one the suite's own CI runs: a suite that is only green in Release (allocation, GC-lifetime or timing assertions) needs Release, which also stops #if DEBUG code that never ships from being mutated and scored"
        };
        var msbuildProperty = new Option<string[]>("--msbuild-property", "-p")
        {
            Description = "MSBuild global property to pass to builds and property evaluations, as Name=Value (repeatable, e.g. -p:EnableSourceLink=true or --msbuild-property MyFlag=1). Overrides mutato's non-authoritative build defaults and merges over msbuild-properties in the config"
        };
        var filter = new Option<string?>("--filter")
        {
            Description = "restrict mutation to these namespaces, types or members, by full name (comma-separated, e.g. \"MyLib.Retry,MyLib.Parsing.Lexer.Next\"; one overload as \"MyLib.Parsing.Lexer.Next(string, int)\" or its signature, as survivors prints it). An entry that names nothing stops the run with exit 1 and suggests the nearest names"
        };
        var files = new Option<string[]>("--files")
        {
            Description = "restrict mutation to source files matching these globs (repeatable or comma-separated, e.g. \"Window*.cs,**/Retry/*.cs\"), each optionally narrowed to a line range: \"src/Parser.cs:400-420\" or \"Parser.cs:57\" takes the mutants whose span overlaps those lines. An entry that matches no source file, or whose range starts past the end of every file it matches, stops the run with exit 1"
        };
        var excludeFiles = new Option<string[]>("--exclude-files")
        {
            Description = "never mutate source files matching these globs (repeatable or comma-separated, same globs as --files, e.g. \"**/*DbGen.fs\"): for checked-in generator output the generated-file check doesn't catch. Not a scope: it combines with --files, --filter and --since, and wins over --files and --include-generated"
        };
        var since = new Option<string?>("--since")
        {
            Description = "only mutate code changed since this git ref (branch, tag, commit hash — full or abbreviated to 4+ digits — optional ~N/^N). Merge-base semantics like a PR diff: the working tree — uncommitted changes included — is compared against merge-base(<ref>, HEAD). The score covers only the changed lines, not the project, and every report says so. \"auto\" picks the base: a pull request's or a merge queue's own in GitHub Actions (fetch-depth: 2 is enough for the merge commit actions/checkout takes by default; a checked-out head commit needs fetch-depth: 0), the default branch outside CI, and no scope at all on a GitHub event without a pull request, such as a push; it says which, and stops with exit 1 when it can't tell. A ref named auto is refs/heads/auto"
        };
        var testClass = new Option<string[]>("--test-class")
        {
            Description = "run only the tests in these classes (repeatable or comma-separated; default: all). A full name (MyLib.Tests.ParserTests), or a bare name (ParserTests); * matches anything (MyLib.Tests.*, *Parser*). Applies to the coverage pass and every rerun, warm and cold, so no other test decides a verdict"
        };
        var excludeTestClass = new Option<string[]>("--exclude-test-class")
        {
            Description = "never run the tests in these classes (repeatable or comma-separated; same patterns as --test-class, e.g. *EndToEnd*): for slow or flaky tests that shouldn't decide verdicts. Combines with --test-class, and wins over it"
        };
        var excludeTest = new Option<string[]>("--exclude-test")
        {
            Description = "never run these tests (repeatable or comma-separated): a test's class and method (ParserTests.Reads_a_date), with or without the namespace, or a method name alone; * matches anything. Every row of a data-driven test goes together. Combines with the other test options, and wins over --test-class"
        };
        var excludeTestCategory = new Option<string[]>("--exclude-test-category")
        {
            Description = "never run the tests in these categories (repeatable or comma-separated, e.g. Slow,Integration): [Category], [TestCategory] or [Trait(\"Category\", …)], on the test, its class or the assembly. Another trait or property as name=value (Stress=Connection). Case doesn't matter"
        };
        var host = new Option<string?>("--host")
        {
            Description = "warm-host flavour: xunit (in-process xUnit v3, 3.x and 4.x; other majors auto-route to mtp), mtp (framework-agnostic Microsoft.Testing.Platform, driven in an isolated load context so the suite's own MTP version wins), tunit (the TUnit default: runs TUnit's own engine in-process, a session per run, so hooks, injection and conditional skips run as TUnit runs them; mtp where it can't bind the suite's TUnit; tunit-runner is an alias), nunit (the NUnit default from 3.14: drives the suite's own NUnit in-process, without the VSTest adapter), mstest (the default for an MSTest app on Microsoft.Testing.Platform 2.3.1+ in 2.x: MSTest's own runner with its testconfig.json and .runsettings, tests serial in each worker), vstest (in-process VSTest adapter — xUnit v2/older NUnit/classic MSTest, MSTest on other MTP versions; auto-selected last). Default: auto-detect"
        };
        var workers = new Option<int?>("--workers", "-w")
        { Description = "parallel warm workers (default: physical cores, at most CPUs-1)" };
        var timeout = new Option<int?>("--timeout")
        { Description = "per-mutant budget ceiling in seconds (default 10, at least 2)" };
        var recheck = new Option<bool>("--recheck")
        {
            Description = "run the unmutated suite a SECOND time at baseline and diff it: reports whether the suite is idempotent in-process, and reroutes mutants that only execute on first touch (static cache / Lazy / one-time init) to cold one-shot runs where they can be honestly evaluated. ON by default, except that the default stands down when the coverage pass alone takes over 60s; this flag forces it, and overrides \"recheck\": false in the config. On a run scoped by --since, --files or --filter the default re-runs only the tests that reach its mutants; this flag re-runs them all. Costs one extra serial suite run, plus a cold run per rerouted mutant"
        };
        var noRecheck = new Option<bool>("--no-recheck")
        {
            Description = "skip the second unmutated pass. Faster by one suite run, but a mutant that only executes on first touch (code reached only from a static initializer, a Lazy, a one-time registration) is then scored in a warm lane where it never runs, and reads as a false survivor"
        };
        var audit = new Option<int?>("--audit-percent", "--audit")
        {
            Description = "isolation audit: re-decide this PERCENT of the warm mutants in a second pass with different lane composition, and report any whose verdict changed — proof that the code under test (or a dependency) leaks state between mutants. Costs roughly that share of the warm phase again. Try --audit-percent 25. Default: off"
        };
        var numericLiterals = new Option<bool>("--numeric-literals")
        { Description = "also mutate numeric literals (noisy; off by default)" };
        var dataDetail = new Option<bool>("--data-detail")
        {
            Description = "mutate every entry of large static data tables as a separate 'data coverage' bucket (excluded from the score). Default: each table is one collapsed mutant"
        };
        // The gated operators: one flag per row of GatedOperators.All, named and described there.
        var gated = GatedOperators.All
            .Select(op => (Op: op, Flag: new Option<bool>("--" + GatedOperators.Name(op))
                {
                    Description = GatedOperators.Description(op)
                }))
            .ToArray();
        var includeGenerated = new Option<bool>("--include-generated")
        {
            Description = "also mutate generated files (.g.cs/.designer.cs/.generated.cs, or an <auto-generated> header with \"generat…\" or \"do not edit\" wording beside it). Default: generated code is skipped — it's third-party-like and belongs to its generator's own suite"
        };
        var plain = new Option<bool>("--plain")
        {
            Description = "line-oriented output (no live dashboard); automatic when output is redirected or NO_COLOR is set"
        };
        var gui = new Option<bool>("--gui")
        {
            Description = "open a window beside the terminal that shows the run as it goes: its phases, a map of every mutant by source file coloured as the warm workers take and score them, and each file's source with its mutants marked. The window stays open after the run. Needs the mutato-gui binary the tool package carries (or MUTATO_GUI pointing at one) and a display; without either the run goes on without it"
        };
        var guiFeed = new Option<string?>("--gui-feed")
        {
            // Hidden: the window's own wire format, for recording a run to replay into it (mutato-gui --replay).
            Hidden = true,
            Description = "also write the window's event feed (docs/run-gui/FEED.md) to this file, with or without --gui"
        };
        var baselineOnly = new Option<bool>("--baseline-only")
        { Description = "instrument + baseline, then stop" };
        var json = new Option<string?>("--json")
        { Description = "write a Stryker-schema mutation report to this file" };
        var sarif = new Option<string?>("--sarif")
        {
            Description = "write the surviving and uncovered mutants to this file as a SARIF 2.1.0 log, for GitHub code scanning and other tools that read one"
        };
        var html = new Option<string?>("--html")
        {
            Description = "write the self-contained HTML report to this file (default: .mutato/reports/mutation-report.html)"
        };
        var noHtml = new Option<bool>("--no-html")
        { Description = "skip the HTML report; surviving mutants are dumped to stdout as source diffs instead" };
        var wrapper = new Option<string?>("--wrapper")
        { Description = "csc-mutato override (default: bundled beside mutato)" };
        var thresholdBreak = new Option<int?>("--threshold-break")
        {
            Description = "fail the run (exit 2) when the mutation score is below this percentage, 0-100. A --since run is excused one undetected mutant, since one can decide a small diff's score: it fails only if the score would still be below with one more killed (overrides thresholds.break in the config; Stryker's flag of the same name). Default: no gate — a completed run exits 0 whatever its score"
        };
        var history = new Option<string?>("--history")
        {
            Description = "the run history file: each mutant's last verdict and the test that killed it, read so a known killer runs first and merged back when the run ends (default: in the user's cache, shared by every clone and worktree of the repository; MUTATO_CACHE_DIR moves the cache)"
        };
        var noHistory = new Option<bool>("--no-history")
        { Description = "neither read nor write the run history" };
        var reuse = new Option<bool>("--reuse")
        {
            Description = "take steady survivors and repeated hangs from the run history instead of re-running them. A survivor runs only the covering tests that are new or changed since it survived, and isn't run at all when none is. A mutant that hung three runs running (two, if each ran five times its tests' own time or more, or crashed the test process) isn't run again while its covering tests are unchanged. Either way its source lines, the rest of its member, mutato's verdict epoch and the host must be unchanged and its verdict never have flipped. Every other kill is run again, its known killer first. A change elsewhere in the code under test, a file a test reads or a package version is not seen; the report says which verdicts were reused. Default: every verdict is observed in the run that reports it"
        };
        var noReuse = new Option<bool>("--no-reuse")
        {
            Description = "take nothing from the run history but which test runs first: no reused verdicts (overrides --reuse and reuse: true), and the second unmutated pass and repeat kills are read again rather than remembered"
        };
        var noAwaitGuard = new Option<bool>("--no-await-guard")
        {
            Description = "don't route the target's waits on a task (await, .Wait(), .Result, .GetAwaiter().GetResult()) through mutato's deadline guard. By default a mutant that leaves a task forever incomplete is unwound in-process when its time runs out, instead of the worker being killed and respawned"
        };
        var noPrecompile = new Option<bool>("--no-precompile")
        {
            Description = "don't precompile the suite's assemblies to native code before the run. By default crossgen2 (downloaded once through your NuGet sources) compiles them after the build, so the run's test processes don't each JIT-compile the same code; only optimized assemblies are compiled (a Debug build is left to the JIT), and images are cached across runs"
        };
        var noOptimize = new Option<bool>("--no-optimize")
        {
            Description = "compile the instrumented C# projects without optimizations, as the configuration builds them. By default mutato compiles them with /optimize+ and keeps the configuration's defines (DEBUG, so Debug.Assert still runs) and the test projects as built: instrumented Debug code runs several times slower, and its larger stack frames can overflow deep-recursion tests that pass in your own build"
        };
        var sharedOutput = new Option<bool>("--shared-output")
        {
            // Hidden, and command-line only: an escape hatch for a build that can't take the private tree, never a
            // setting to commit.
            Hidden = true,
            Description = "build mutants into the project's normal obj/bin instead of the private obj/mutato + bin/mutato-<config> tree. Legacy escape hatch: it leaves MUTATED assemblies in your real build output, where a later Debug pack/publish will ship them"
        };

        // Detached runs: start the run in the background and return its id at once.
        var detach = new Option<bool>("--detach")
        {
            Description = "start the run in the background and print its id: it outlives this shell, and mutato status / mutato cancel follow and stop it (.mutato/runs/<id>/ holds its status, log and report). With no --since/--files/--filter here or in the config, it mutates only the working tree's changes against the default branch; --all widens it. One run at a time per clone"
        };
        var all = new Option<bool>("--all")
        {
            Description = "with --detach: mutate the whole repo instead of the default scope (the changes against the default branch)"
        };
        // Set by a detached run's supervisor: report to this run folder.
        var runDir = new Option<string?>(DetachedRun.RunDirOption) { Hidden = true };

        Option[] mutateOptions =
        [
            config,
            project,
            tests,
            testsProject,
            tf,
            configuration,
            msbuildProperty,
            filter,
            files,
            excludeFiles,
            since,
            testClass,
            excludeTestClass,
            excludeTest,
            excludeTestCategory,
            host,
            workers,
            timeout,
            audit,
            recheck,
            noRecheck,
            numericLiterals,
            dataDetail,
            .. gated.Select(g => g.Flag),
            includeGenerated,
            plain,
            gui,
            guiFeed,
            baselineOnly,
            json,
            sarif,
            html,
            noHtml,
            wrapper,
            sharedOutput,
            thresholdBreak,
            history,
            noHistory,
            reuse,
            noReuse,
            noAwaitGuard,
            noPrecompile,
            noOptimize,
            detach,
            all,
            runDir,
        ];
        var root = new RootCommand(RootDescription);
        // `mutato run` is `mutato`: the same flags and the same run, named for scripts and for --detach.
        var runCommand = new Command("run", "Run mutation testing (the same as mutato with no command).");
        foreach (var o in mutateOptions)
        {
            root.Options.Add(o);
            runCommand.Options.Add(o);
        }

        async Task<int> Mutate(ParseResult pr)
        {
            if (pr.GetValue(detach) && (pr.GetValue(gui) || pr.GetValue(guiFeed) is not null))
            {
                // A detached run outlives this shell, and the window would follow a process that isn't this one.
                Console.Error.WriteLine(
                    "--gui and --gui-feed don't apply with --detach: the run goes on in the background, with no window to follow it");
                return ExitCodes.NoResult;
            }
            if (pr.GetValue(detach))
            {
                return await RunCommands.StartDetachedAsync(
                    RunCommands.ForwardedArgs(pr, detach, all),
                    new DetachedRun.ScopeFlags(pr.GetValue(since), Joined(pr.GetValue(files)), pr.GetValue(filter),
                        pr.GetValue(all), pr.GetValue(config)), time);
            }
            if (pr.GetValue(all))
            {
                Console.Error.WriteLine(
                    "--all only applies with --detach (a run in the foreground already mutates everything in scope)");
                return ExitCodes.NoResult;
            }

            var opts = new MutateOptions(
                Config: pr.GetValue(config),
                Project: pr.GetValue(project) is { Length: > 0 } projects ? projects : null,
                Tests: pr.GetValue(tests),
                TestProject: pr.GetValue(testsProject) is { Length: > 0 } suites ? suites : null,
                Tf: pr.GetValue(tf),
                Configuration: pr.GetValue(configuration),
                Filter: pr.GetValue(filter),
                Files: Joined(pr.GetValue(files)),
                ExcludeFiles: Joined(pr.GetValue(excludeFiles)),
                Since: pr.GetValue(since),
                TestClass: Joined(pr.GetValue(testClass)),
                ExcludeTestClass: Joined(pr.GetValue(excludeTestClass)),
                ExcludeTest: Joined(pr.GetValue(excludeTest)),
                ExcludeTestCategory: Joined(pr.GetValue(excludeTestCategory)),
                Host: pr.GetValue(host),
                Workers: pr.GetValue(workers),
                Timeout: pr.GetValue(timeout),
                Audit: pr.GetValue(audit),
                Recheck: pr.GetValue(recheck),
                NoRecheck: pr.GetValue(noRecheck),
                NumericLiterals: pr.GetValue(numericLiterals),
                DataDetail: pr.GetValue(dataDetail),
                Gated: gated.Where(g => pr.GetValue(g.Flag)).Select(g => g.Op).ToHashSet(),
                IncludeGenerated: pr.GetValue(includeGenerated),
                Plain: pr.GetValue(plain),
                BaselineOnly: pr.GetValue(baselineOnly),
                Json: pr.GetValue(json),
                Sarif: pr.GetValue(sarif),
                Html: pr.GetValue(html),
                NoHtml: pr.GetValue(noHtml),
                Wrapper: pr.GetValue(wrapper),
                SharedOutput: pr.GetValue(sharedOutput),
                ThresholdBreak: pr.GetValue(thresholdBreak),
                History: pr.GetValue(history),
                NoHistory: pr.GetValue(noHistory),
                Reuse: pr.GetValue(reuse),
                NoReuse: pr.GetValue(noReuse),
                NoAwaitGuard: pr.GetValue(noAwaitGuard),
                NoPrecompile: pr.GetValue(noPrecompile),
                NoOptimize: pr.GetValue(noOptimize),
                Gui: pr.GetValue(gui),
                GuiFeed: pr.GetValue(guiFeed),
                MsbuildProperty: pr.GetValue(msbuildProperty) is { Length: > 0 } msbuildProps ? msbuildProps : null);
            if (pr.GetValue(runDir) is { } reportTo)
            {
                using var reporter = RunReporter.Start(reportTo, time);
                return await Orchestrator.RunAsync(opts, time);
            }
            return await Orchestrator.RunAsync(opts, time);
        }

        root.SetAction((pr, _) => UntilStopped(() => Mutate(pr)));
        runCommand.SetAction((pr, _) => UntilStopped(() => Mutate(pr)));

        root.Subcommands.Add(runCommand);
        root.Subcommands.Add(RunCommands.BuildStatusCommand(time));
        root.Subcommands.Add(RunCommands.BuildCancelCommand(time));
        root.Subcommands.Add(RunCommands.BuildSurvivorsCommand(time));
        root.Subcommands.Add(RunCommands.BuildSetupCommand(time));
        root.Subcommands.Add(RunCommands.BuildMutantCommand());
        root.Subcommands.Add(RunCommands.BuildRecheckCommand(time));
        var mcp = new Command("mcp",
            "Serve mutato to a coding agent over MCP (stdio): describe the setup, start a detached run, follow it, list "
          + "its survivors, read one, recheck them after new tests, cancel it. Runs outlive the server. Set up with e.g. `claude mcp add mutato -- dnx --yes mutato mcp`.");
        mcp.SetAction((_, _) => McpServer.RunOnStdioAsync(time));
        root.Subcommands.Add(mcp);
        root.Subcommands.Add(RunCommands.BuildSuperviseCommand(time));
        root.Subcommands.Add(BuildDoctorCommand(time));
        root.Subcommands.Add(BuildInitCommand());
        root.Subcommands.Add(BuildProbeCommand(time));
        root.Subcommands.Add(BuildCompletionsCommand(root));
        return root;
    }

    // `mutato doctor` — the checks to run before `mutato init` (DoctorCommand; docs: before-getting-started.md).
    static Command BuildDoctorCommand(TimeProvider time)
    {
        var project = new Option<string[]>("--project")
        {
            Description = "with --run: the project to mutate (repeatable); default: the config's, else derived from each test project"
        };
        var testsProject = new Option<string[]>("--test-project")
        {
            Description = "a test project to check (repeatable); default: the config's, else every test project here that tests another project"
        };
        var config = new Option<string?>("--config")
        { Description = "config file (default: .mutato/config.json, or .mutato/config.jsonc)" };
        var run = new Option<bool>("--run")
        {
            Description = "also build and run each suite once, unmutated, through mutato's baseline pass, and report slow tests, a suite that mostly waits and state that leaks between runs. Asked on a terminal; off otherwise"
        };
        var noRestore = new Option<bool>("--no-restore")
        { Description = "don't restore a test project to read its packages; report it unread instead" };
        var plain = new Option<bool>("--plain")
        {
            Description = "never prompt, and line-oriented output for the run; automatic when output is redirected or CI is set"
        };

        var doctor = new Command("doctor",
            "Check the test projects before mutation testing: the test framework and its version (and the host mutato runs it "
          + "on), libraries that matter under mutation (Verify, browser automation, containers), and test code that makes "
          + "runs slow or noisy (sleeps, fixed delays, spinning, disk, processes, categories mutato can't select). With "
          + "--run, it also times each suite once through mutato's own baseline pass. Exits 1 when it finds a problem "
          + "that would stop or mislead a run, 0 otherwise. Read-only, apart from a restore and, with --run, a build.")
        { project, testsProject, config, run, noRestore, plain };
        doctor.SetAction((pr, _) => UntilStopped(() => DoctorCommand.RunAsync(
            Directory.GetCurrentDirectory(), pr.GetValue(project), pr.GetValue(testsProject), pr.GetValue(config),
            pr.GetValue(run), pr.GetValue(noRestore), pr.GetValue(plain), Console.Out, time)));
        return doctor;
    }

    // `mutato init` — the one-command repo on-ramp (docs/ERGONOMICS.md).
    static Command BuildInitCommand()
    {
        var project = new Option<string[]>("--project")
        {
            Description = "project to mutate (picked from a list, or discovered, if omitted). Repeatable: one run mutates every target given"
        };
        var testsProject = new Option<string[]>("--test-project")
        {
            Description = "a test project to run against them (picked from a list of those that reach the targets, or discovered, if omitted). Repeatable"
        };
        var source = new Option<string?>("--source")
        { Description = "extra NuGet source for the package add (e.g. a local artifacts folder while unpublished)" };
        var hooks = new Option<bool>("--hooks")
        {
            Description = "also add the optional Mutato.Testing hooks package to every chosen test project (off by default)"
        };
        var plain = new Option<bool>("--plain")
        {
            Description = "never prompt: when the targets or test projects need choosing, print the suggestion as a pasteable command, with the test project → target table to edit it from, and exit. Automatic when output is redirected, stdin is not a terminal, or NO_COLOR/CI is set"
        };
        var mascot = new Option<string?>("--mascot")
        {
            Description = "draw the mascot: auto (default — only on a terminal that reports image support, not under tmux/ssh), always, never. Also MUTATO_MASCOT"
        };
        var fromStryker = new Option<string?>("--from-stryker")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "import an existing Stryker.NET config into the new .mutato/config.json without asking (thresholds high/break, since target, concurrency, configuration, target-framework, faithfully-mappable mutate globs; everything else is listed as not imported). With no path, uses the one Stryker would find: stryker-config.json/.yml/.yaml here, else in the test project's folder. Default: ask on a terminal, skip otherwise",
        };
        var noStryker = new Option<bool>("--no-stryker")
        { Description = "leave an existing Stryker.NET config alone: don't ask, don't import" };
        var yes = new Option<bool>("--yes", "-y")
        {
            Description = "when the targets or test projects need choosing, take the suggestion (the boxes checked by default) instead of asking (or, without a terminal, printing it and exiting). Decides nothing else: a Stryker.NET config is still left alone unless --from-stryker"
        };

        var init = new Command("init",
            "Set a repo up for mutation testing: create the .mutato/ home (a starter config.json, "
          + "plus a .gitignore that keeps reports/ untracked) and suggest "
          + "a pinned tool manifest for CI. With no --project/--test-project it asks for the projects to mutate, "
          + "then for the test projects that reach them, as two checklists with suggestions checked (a repo with one "
          + "of each asks nothing). Pass --hooks to also "
          + "add the optional Mutato.Testing hooks package to the test projects. A Stryker.NET config "
          + "(stryker-config.json) is offered for import on a terminal; --from-stryker / --no-stryker decide without asking. "
          + "--yes takes the suggestions without asking.")
        { project, testsProject, source, hooks, plain, mascot, fromStryker, noStryker, yes };
        init.Validators.Add(r =>
        {
            if (r.GetResult(fromStryker) is not null && r.GetValue(noStryker))
            {
                r.AddError("--from-stryker and --no-stryker can't be combined");
            }
        });
        init.SetAction(pr => InitCommand.Run(
            pr.GetValue(project), pr.GetValue(testsProject), pr.GetValue(source), pr.GetValue(hooks),
            pr.GetValue(plain), Directory.GetCurrentDirectory(), pr.GetValue(mascot),
            stryker: pr.GetResult(fromStryker) is not null ? InitCommand.StrykerMode.Import
                : pr.GetValue(noStryker) ? InitCommand.StrykerMode.Skip
                    : InitCommand.StrykerMode.Ask,
            strykerPath: pr.GetValue(fromStryker), yes: pr.GetValue(yes)));
        return init;
    }

    // `mutato completions script <shell>`: a static tab-completion script for bash, zsh, pwsh, fish or
    // nushell, generated from this command tree (docs: web/src/content/docs/docs/getting-started.md).
    // The library names the script's command after the root command, and RootCommand's name is the
    // running assembly's (Mutato.Cli, even from the installed tool's shim), so its scripts would
    // complete a `Mutato.Cli` command nobody types. Generate from a copy of the tree named `mutato`
    // instead, built only when a script is asked for, so the real tree keeps one parent per symbol
    // for help.
    static Command BuildCompletionsCommand(RootCommand root)
    {
        var completions = new CompletionsCommandDefinition();
        CompletionsCommandParser.ConfigureCommand(completions);
        var generate = completions.GenerateScriptCommand;
        generate.SetAction(pr =>
        {
            var shell = pr.GetValue(generate.ShellArgument) ?? ShellNames.GetShellNameFromEnvironment();
            if (!CompletionsCommandParser.ShellProviders.TryGetValue(shell, out var provider))
            {
                Console.Error.WriteLine(
                    $"no completions for shell '{shell}': pick one of {string.Join(", ", CompletionsCommandParser.ShellProviders.Keys)}");
                return 1;
            }
            var named = new Command("mutato", root.Description);
            foreach (var option in root.Options)
            {
                named.Options.Add(option);
            }
            foreach (var argument in root.Arguments)
            {
                named.Arguments.Add(argument);
            }
            foreach (var command in root.Subcommands)
            {
                named.Subcommands.Add(command);
            }
            // The library's templates mix CRLF into LF output, and bash runs a stray \r as a command (an error
            // on every new shell). Every supported shell takes LF, PowerShell on Windows included. The scripts
            // also end mid-line; end them with a newline, as a text file should.
            Console.Out.Write(provider.GenerateCompletions(named).ReplaceLineEndings("\n").TrimEnd('\n') + "\n");
            return 0;
        });
        return completions;
    }

    // `mutato probe` — the discovery-only server-mode probe (ServerModeProbe). Separate from a
    // mutation run on purpose: it answers "can this suite be driven at all, and how many tests
    // does it have" without building, instrumenting, or binding a single platform type, which is
    // exactly the question left open when a host gate refuses a suite or a baseline runs no tests.
    static Command BuildProbeCommand(TimeProvider time)
    {
        var tests = new Argument<string>("tests")
        { Description = "the built test assembly (.dll) to probe" };
        var timeout = new Option<int?>("--timeout")
        {
            Description = $"probe budget in seconds (default {ServerModeProbe.DefaultTimeout.TotalSeconds:N0}) — covers process launch, connect and discovery"
        };

        var probe = new Command("probe",
            "Launch a test assembly over Microsoft.Testing.Platform server mode and report what it "
          + "discovers — no tests are run and nothing is mutated. The client speaks JSON over a "
          + "loopback socket instead of binding platform types, so the suite runs on its OWN MTP "
          + "version: use it to tell a suite mutato cannot HOST from a suite that is genuinely broken.")
        { tests, timeout };
        probe.SetAction(async (pr, _) =>
        {
            var dll = pr.GetValue(tests)!;
            var budget = pr.GetValue(timeout) is { } secs ? TimeSpan.FromSeconds(secs) : ServerModeProbe.DefaultTimeout;
            return await ProbeCommand.RunAsync(dll, budget, time);
        });
        return probe;
    }

    /// <summary>A repeatable list flag as one comma-separated value, the config file's spelling; null when unset.</summary>
    internal static string? Joined(string[]? values) => values is { Length: > 0 } ? string.Join(',', values) : null;

    const string RootDescription = """
        mutato — mutation testing via type-aware source rewrite (csc-mutato).

        First time in a repo? `mutato doctor` checks the test projects for what makes mutation
        testing slow or noisy (--run also times each suite). Then `mutato init` sets up the .mutato/ home — a starter config.json
        (keys share the flag names) plus a .gitignore that keeps reports/ untracked (and, with
        --hooks, adds the optional Mutato.Testing hooks package to the test project). With no
        --project/--test-assembly, mutato reads .mutato/config.json (or config.jsonc) if present, else auto-discovers a target/test project pair under the current directory
        (preferring tests that reference Mutato.Testing).

        Cooperative hooks (optional): reference Mutato.Testing from the test project and wire
        MutationTesting.CancellationToken/DeclareOperationSize or MutationTimeGuard.Wrap(timeProvider) where your
        tests control time/waiting — slow/deadlocking mutants then die at the request site
        instead of hanging to the timeout. Inert under a normal test run.

        Exit codes:
          0    the run completed, whatever the score (survivors are not a failure)
          1    no trustworthy result: red or empty baseline, build/instrumentation failure, bad flag
          2    the score is below the break threshold (--threshold-break, or thresholds.break in config);
               a --since run is excused one undetected mutant, and the summary says when that is why it passed
          130  aborted with Ctrl-C; the partial results are still reported

        e.g.  mutato --project src/Polly.Core/Polly.Core.csproj \
                     --test-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
                     --filter Polly.Retry.RetryHelper -w 4
        """;
}
