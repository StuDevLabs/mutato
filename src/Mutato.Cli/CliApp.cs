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
        {
            Description = "config file (default: .mutato/config.json, else the legacy ./mutation-config.json); CLI flags override its values"
        };
        var project = new Option<string[]>("--project", "--source-project")
        {
            Description = "project to mutate (config / auto-discovered if omitted). Repeatable: every target the tests project reaches is mutated and scored in one run"
        };
        var tests = new Option<string?>("--tests")
        { Description = "test assembly (.dll) that exercises the target" };
        var testsProject = new Option<string[]>("--tests-project")
        {
            Description = "single-pass build: build the test project through csc-mutato (target instrumented, rest passthrough+incremental) and locate the test assembly from it — no separate instrument build. Repeatable: each suite is scored in turn, and a mutant one kills is not run by the next"
        };
        var tf = new Option<string?>("--tf")
        { Description = "target framework to build (default: auto-detect, matched to the test assembly's runtime)" };
        var configuration = new Option<string?>("--configuration", "-c")
        {
            Description = "MSBuild configuration to build and mutate (default: Debug). Use the one the suite's own CI runs: a suite that is only green in Release (allocation, GC-lifetime or timing assertions) needs Release, which also stops #if DEBUG code that never ships from being mutated and scored"
        };
        var target = new Option<string?>("--target")
        { Description = "the test-dir copy of the target to overwrite (default: derived from the project)" };
        var filter = new Option<string?>("--filter")
        { Description = "restrict mutation to this type / namespace prefix" };
        var files = new Option<string?>("--files")
        {
            Description = "restrict mutation to source files matching these globs (comma-separated, e.g. \"Window*.cs,**/Retry/*.cs\"); scopes single-partial-type libraries a type --filter can't"
        };
        var since = new Option<string?>("--since")
        {
            Description = "only mutate code changed since this git ref (branch, tag, commit hash — full or abbreviated to 4+ digits — optional ~N/^N). Merge-base semantics like a PR diff: the working tree — uncommitted changes included — is compared against merge-base(<ref>, HEAD). The report and score cover only the changed code"
        };
        var testClass = new Option<string[]>("--test-class")
        {
            Description = "run only the tests in these classes (repeatable or comma-separated; default: all). A full name (MyLib.Tests.ParserTests), or a bare name (ParserTests); * matches anything (MyLib.Tests.*, *Parser*). Applies to the coverage pass and every rerun, warm and cold, so no other test decides a verdict"
        };
        var excludeTestClass = new Option<string[]>("--exclude-test-class")
        {
            Description = "never run the tests in these classes (repeatable or comma-separated; same patterns as --test-class, e.g. *EndToEnd*): for slow or flaky tests that shouldn't decide verdicts. Combines with --test-class, and wins over it"
        };
        var host = new Option<string?>("--host")
        {
            Description = "warm-host flavour: xunit (in-process xUnit v3, 3.x and 4.x; other majors auto-route to mtp), mtp (framework-agnostic Microsoft.Testing.Platform, driven in an isolated load context so the suite's own MTP version wins; mtp-isolated is an alias, mtp-inproc the legacy default-context variant), tunit-runner (the TUnit default: runs TUnit's own engine in-process, a session per run, so hooks, injection and conditional skips run as TUnit runs them; mtp where it can't bind the suite's TUnit), tunit-direct (opt-in: drives TUnit's generated test delegates itself, a few percent faster on the suites it can run, and falls back to mtp on the rest), nunit (the NUnit default from 3.14: drives the suite's own NUnit in-process, without the VSTest adapter), vstest (in-process VSTest adapter — xUnit v2/older NUnit/classic MSTest; auto-selected last). Default: auto-detect"
        };
        var workers = new Option<int?>("--workers", "-w")
        { Description = "parallel warm workers (default: physical cores, at most CPUs-1)" };
        var timeout = new Option<int?>("--timeout")
        { Description = "per-mutant budget ceiling in seconds (default 10)" };
        var recheck = new Option<bool>("--recheck")
        {
            Description = "run the unmutated suite a SECOND time at baseline and diff it: reports whether the suite is idempotent in-process, and reroutes mutants that only execute on first touch (static cache / Lazy / one-time init) to cold one-shot runs where they can be honestly evaluated. ON by default, except that the default stands down when the coverage pass alone takes over 60s; this flag forces it, and overrides \"recheck\": false in the config. Costs one extra serial suite run, plus a cold run per rerouted mutant"
        };
        var noRecheck = new Option<bool>("--no-recheck")
        {
            Description = "skip the second unmutated pass. Faster by one suite run, but a mutant that only executes on first touch (code reached only from a static initializer, a Lazy, a one-time registration) is then scored in a warm lane where it never runs, and reads as a false survivor"
        };
        var audit = new Option<int?>("--audit")
        {
            Description = "isolation audit: re-decide this PERCENT of the warm mutants in a second pass with different lane composition, and report any whose verdict changed — proof that the code under test (or a dependency) leaks state between mutants. Costs roughly that share of the warm phase again. Try --audit 25. Default: off"
        };
        var numericLiterals = new Option<bool>("--numeric-literals")
        { Description = "also mutate numeric literals (noisy; off by default)" };
        var dataDetail = new Option<bool>("--data-detail")
        {
            Description = "mutate every entry of large static data tables as a separate 'data coverage' bucket (excluded from the score). Default: each table is one collapsed mutant"
        };
        // The gated operators (#191) — rows that clear both of the rubric's law-gates and
        // fail a Stage-2 floor, so each ships behind its own flag with the floor named. They
        // collapse to one MUTATO_GATED entry at the wrapper boundary; the separate booleans
        // here are the same spelling --numeric-literals and --data-detail already use.
        var collectionLiterals = new Option<bool>("--" + GatedOperators.CollectionLiterals)
        {
            Description = "F#: also remove one element at a time from small collection literals ([ GET; HEAD ] -> [ GET ]). Off by default: noise floor"
        };
        var patternConstants = new Option<bool>("--" + GatedOperators.PatternConstants)
        {
            Description = "F# and C#: also mutate char/string constants in patterns (F#: | 'b' -> … becomes | '\\000' -> …; C#: is \"ul\" or \"ol\", { Name: \"b\" }, switch arms and case labels). Off by default: noise floor, and in a match or switch the site is the whole match, so each mutant duplicates it"
        };
        var forceConditionals = new Option<bool>("--" + GatedOperators.ForceConditionals)
        {
            Description = "Also force conditions to true and to false (F#: if-conditions; C#: if conditions, ternaries over a comparison, negation, pattern or compound condition, and loop conditions forced false; a C# ternary over a bare bool is forced by default). Off by default: survivors above the shipped rate or mostly message text, the kills coverage-shaped, and it adds about a third to the mutant count"
        };
        var optionDefaults = new Option<bool>("--" + GatedOperators.OptionDefaults)
        {
            Description = "F#: also neutralize option fallbacks (Option.defaultValue d x -> d, defaultArg x d -> d). Off by default: observable only where the Some path is asserted"
        };
        var blankPredicates = new Option<bool>("--" + GatedOperators.BlankPredicates)
        {
            Description = "F#: also swap String.IsNullOrEmpty with String.IsNullOrWhiteSpace. Off by default: observable only on whitespace-only input, which suites rarely pin"
        };
        var guardRemoval = new Option<bool>("--" + GatedOperators.GuardRemoval)
        {
            Description = "C#: also DELETE guard clauses — an else-less `if` whose whole body is a throw or return (if (x is null) throw …;). Not the same mutant as flipping the condition, which ships already: a flipped guard fires on VALID input so any happy-path test kills it, while a REMOVED guard is killable only by a test that asserts the rejection. Off by default on the noise floor: survivors run at roughly twice the shipped set's rate, and fast-path guards — where both paths agree by design — are equivalents no carve-out can spot"
        };
        var assignmentRemoval = new Option<bool>("--" + GatedOperators.AssignmentRemoval)
        {
            Description = "C#: also DELETE simple assignment statements (_x = x; this.Prop = value; items[i] = v;) — the largest shape no shipped operator reaches (12.4 sites/kLOC, present in every corpus target). Locals are removed only where they are already definitely assigned, so no mutant can read an unassigned variable. Off by default on the noise floor, a close call: survivors run at the shipped set's own rate, but on an assertion library most of them are one idiom — a value re-normalised only to appear in a failure message — that no carve-out can spot, and an options object whose defaults the tests never read survives every one of them"
        };
        var callRemoval = new Option<bool>("--" + GatedOperators.CallRemoval)
        {
            Description = "C#: also DELETE call statements whose result is discarded (list.Remove(x); sb.Append(y); dict.TryAdd(k, v);) — BlockRemoval's statement-position rule extended past void calls. Diagnostic calls in the carve-out registry, awaited calls and calls that declare a variable are left alone. Off by default on the noise floor: survivors run at half the shipped set's rate, but most of them repeat state another statement already sets — a builder cleared on both rent and return, a reader advanced to the token it is on, a stack popped before it is dropped — which no carve-out can spot. Fluent calls whose result is unused (sb.Append(x);) are almost all killed"
        };
        var linqUnwrap = new Option<bool>("--" + GatedOperators.LinqUnwrap)
        {
            Description = "C#: also unwrap Enumerable.Where / Distinct / Reverse to their receiver (xs.Where(p) -> xs) where the receiver already has the call's type. Off by default on the noise floor: measured on four full suites, survivors run at three times the shipped set's rate (6 of 11 covered against 17%), and five of the six are filters whose removal no test can see — a Where(s => s.Length != 0) before an Append, a Where(t => t != null) after a lookup that never misses"
        };
        var mathMethods = new Option<bool>("--" + GatedOperators.MathMethods)
        {
            Description = "C#: also swap System.Math and System.MathF methods for their opposite (Min/Max, Floor/Ceiling, Round/Truncate), only where the resolved overload has a twin, so Round(x, digits) and Round(x, MidpointRounding) are left alone and every mutant compiles. Off by default on the noise floor: survivors run well above the shipped set's rate, a third of covered mutants against a fifth, though nearly all of them are genuine gaps (a length bound or batch cap no test drives past)"
        };
        var dateTimeUnits = new Option<bool>("--" + GatedOperators.DateTimeUnits)
        {
            Description = "C#: also swap the unit of DateTime/DateTimeOffset adders (AddDays/AddHours, AddMinutes/AddSeconds, AddMilliseconds->AddSeconds, AddYears/AddMonths) and TimeSpan factories (FromDays/FromHours, FromMinutes/FromSeconds, FromMilliseconds->FromSeconds). Float-taking and int-taking units never cross, and a zero amount is left alone. Off by default on the noise floor: most covered mutants survive, and most of those survivors are default or constant timeouts (a visibility timeout, a retention period, a timer interval) that no test reads"
        };
        var numericUnary = new Option<bool>("--" + GatedOperators.NumericUnary)
        {
            Description = "C#: also flip the sign of a numeric operand (-x <-> +x) and drop a bitwise complement (~x -> x), reported as Unary beside !x -> x. Unsigned operands and constants that only convert because they are constant are left alone. Off by default on the noise floor: survivors run at the shipped set's own rate, but on five corpus targets every sign flip it offered was a -1 literal, so it acts as the opt-in numeric-literal operator, and its survivors are -1 sentinels overwritten or guarded before they are read"
        };
        var forIncrements = new Option<bool>("--" + GatedOperators.ForIncrements)
        {
            Description = "C#: also swap ++ and -- in a for loop's incrementor (for (...; ...; i++) -> i--). Off by default on the value floor: on six corpus targets none of 88 covered survived and four in five died of an index fault or the loop budget rather than a failed assertion, so a kill says the loop ran, which coverage already says. ++ and -- everywhere else (a statement, buf[pos++], if (--refs == 0)) are mutated by default"
        };
        var includeGenerated = new Option<bool>("--include-generated")
        {
            Description = "also mutate generated files (.g.cs/.designer.cs/.generated.cs or an <auto-generated> header). Default: generated code is skipped — it's third-party-like and belongs to its generator's own suite"
        };
        var plain = new Option<bool>("--plain")
        {
            Description = "line-oriented output (no live dashboard); automatic when output is redirected or NO_COLOR is set"
        };
        var baselineOnly = new Option<bool>("--baseline-only")
        { Description = "instrument + baseline, then stop" };
        var json = new Option<string?>("--json")
        { Description = "write a Stryker-schema mutation report to this file" };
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
            Description = "fail the run (exit 2) when the mutation score is below this percentage, 0-100 (overrides thresholds.break in the config; Stryker's flag of the same name). Default: no gate — a completed run exits 0 whatever its score"
        };
        var thresholdBasis = new Option<string?>("--threshold-basis")
        {
            Description = "the score the verdict and --threshold-break read: 'covered' (default; mutants no test reaches are left out) or 'all' (they count as survived, as in Stryker's score) (overrides thresholds.basis in the config)"
        };
        var history = new Option<string?>("--history")
        {
            Description = "the run history file: each mutant's last verdict and the test that killed it, read so a known killer runs first and merged back when the run ends (default: in the user's cache, shared by every worktree of the clone; MUTATO_CACHE_DIR moves the cache)"
        };
        var noHistory = new Option<bool>("--no-history")
        { Description = "neither read nor write the run history" };
        var noReuse = new Option<bool>("--no-reuse")
        {
            Description = "re-run every mutant instead of taking steady verdicts from the run history. By default a survivor, a mutant a named test killed two runs running, or one that hung three runs running (two, if each ran five times its tests' own time or more, or crashed the test process) is not run again when its source lines, the names and code of its covering tests, mutato's verdict epoch and the host are all unchanged and its verdict has never flipped; the report says which verdicts were reused"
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
            Description = "build mutants into the project's normal obj/bin instead of the private obj/mutato + bin/mutato-<config> tree. Legacy escape hatch: it leaves MUTATED assemblies in your real build output, where a later Debug pack/publish will ship them"
        };

        // Internal self-relaunch: the orchestrator spawns `--worker` warm/coverage hosts,
        // reusing --tests/--host/--test-class above. Hidden from help. --cold-run is the
        // VSTest cold one-shot (run the suite once, exit with the verdict).
        var worker = new Option<bool>("--worker") { Hidden = true };
        var coldRun = new Option<bool>("--cold-run") { Hidden = true };

        // Detached runs (#641): start the run in the background and return its id at once.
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
            target,
            filter,
            files,
            since,
            testClass,
            excludeTestClass,
            host,
            workers,
            timeout,
            audit,
            recheck,
            noRecheck,
            numericLiterals,
            dataDetail,
            collectionLiterals,
            patternConstants,
            forceConditionals,
            optionDefaults,
            blankPredicates,
            guardRemoval,
            assignmentRemoval,
            callRemoval,
            linqUnwrap,
            mathMethods,
            dateTimeUnits,
            numericUnary,
            forIncrements,
            includeGenerated,
            plain,
            baselineOnly,
            json,
            html,
            noHtml,
            wrapper,
            sharedOutput,
            thresholdBreak,
            thresholdBasis,
            history,
            noHistory,
            noReuse,
            noAwaitGuard,
            noPrecompile,
            noOptimize,
            detach,
            all,
            runDir,
        ];
        var root = new RootCommand(RootDescription) { worker, coldRun };
        // `mutato run` is `mutato`: the same flags and the same run, named for scripts and for --detach.
        var runCommand = new Command("run", "Run mutation testing (the same as mutato with no command).");
        foreach (var o in mutateOptions)
        {
            root.Options.Add(o);
            runCommand.Options.Add(o);
        }

        async Task<int> Mutate(ParseResult pr)
        {
            if (pr.GetValue(detach))
            {
                return RunCommands.StartDetached(
                    RunCommands.ForwardedArgs(pr, detach, all),
                    new RunCommands.ScopeFlags(pr.GetValue(since), pr.GetValue(files), pr.GetValue(filter),
                        pr.GetValue(all), pr.GetValue(config)));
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
                TestsProject: pr.GetValue(testsProject) is { Length: > 0 } suites ? suites : null,
                Tf: pr.GetValue(tf),
                Configuration: pr.GetValue(configuration),
                Target: pr.GetValue(target),
                Filter: pr.GetValue(filter),
                Files: pr.GetValue(files),
                Since: pr.GetValue(since),
                TestClass: Joined(pr.GetValue(testClass)),
                ExcludeTestClass: Joined(pr.GetValue(excludeTestClass)),
                Host: pr.GetValue(host),
                Workers: pr.GetValue(workers),
                Timeout: pr.GetValue(timeout),
                Audit: pr.GetValue(audit),
                Recheck: pr.GetValue(recheck),
                NoRecheck: pr.GetValue(noRecheck),
                NumericLiterals: pr.GetValue(numericLiterals),
                DataDetail: pr.GetValue(dataDetail),
                CollectionLiterals: pr.GetValue(collectionLiterals),
                PatternConstants: pr.GetValue(patternConstants),
                ForceConditionals: pr.GetValue(forceConditionals),
                OptionDefaults: pr.GetValue(optionDefaults),
                BlankPredicates: pr.GetValue(blankPredicates),
                GuardRemoval: pr.GetValue(guardRemoval),
                AssignmentRemoval: pr.GetValue(assignmentRemoval),
                CallRemoval: pr.GetValue(callRemoval),
                LinqUnwrap: pr.GetValue(linqUnwrap),
                MathMethods: pr.GetValue(mathMethods),
                DateTimeUnits: pr.GetValue(dateTimeUnits),
                NumericUnary: pr.GetValue(numericUnary),
                ForIncrements: pr.GetValue(forIncrements),
                IncludeGenerated: pr.GetValue(includeGenerated),
                Plain: pr.GetValue(plain),
                BaselineOnly: pr.GetValue(baselineOnly),
                Json: pr.GetValue(json),
                Html: pr.GetValue(html),
                NoHtml: pr.GetValue(noHtml),
                Wrapper: pr.GetValue(wrapper),
                SharedOutput: pr.GetValue(sharedOutput),
                ThresholdBreak: pr.GetValue(thresholdBreak),
                ThresholdBasis: pr.GetValue(thresholdBasis),
                History: pr.GetValue(history),
                NoHistory: pr.GetValue(noHistory),
                NoReuse: pr.GetValue(noReuse),
                NoAwaitGuard: pr.GetValue(noAwaitGuard),
                NoPrecompile: pr.GetValue(noPrecompile),
                NoOptimize: pr.GetValue(noOptimize));
            if (pr.GetValue(runDir) is { } reportTo)
            {
                using var reporter = RunReporter.Start(reportTo);
                return await Orchestrator.RunAsync(opts);
            }
            return await Orchestrator.RunAsync(opts);
        }

        root.SetAction(async (pr, _) =>
        {
            if (pr.GetValue(worker))
            {
                if (pr.GetValue(tests) is not { } workerTests)
                {
                    Console.Error.WriteLine("--worker requires --tests <dll>");
                    return 1;
                }
                return await WorkerEntry.RunAsync(
                    workerTests,
                    pr.GetValue(host),
                    TestSelection.From(pr.GetValue(testClass), pr.GetValue(excludeTestClass)),
                    pr.GetValue(coldRun));
            }
            return await Mutate(pr);
        });
        runCommand.SetAction((pr, _) => Mutate(pr));

        root.Subcommands.Add(runCommand);
        root.Subcommands.Add(RunCommands.BuildStatusCommand());
        root.Subcommands.Add(RunCommands.BuildCancelCommand());
        root.Subcommands.Add(RunCommands.BuildSurvivorsCommand());
        root.Subcommands.Add(RunCommands.BuildSetupCommand());
        root.Subcommands.Add(RunCommands.BuildMutantCommand());
        root.Subcommands.Add(RunCommands.BuildRecheckCommand());
        var mcp = new Command("mcp",
            "Serve mutato to a coding agent over MCP (stdio): describe the setup, start a detached run, follow it, list "
          + "its survivors, read one, recheck them after new tests, cancel it. Runs outlive the server. Set up with e.g. `claude mcp add mutato -- dnx --yes dotnet-mutato mcp`.");
        mcp.SetAction((_, _) => McpServer.RunOnStdioAsync());
        root.Subcommands.Add(mcp);
        root.Subcommands.Add(RunCommands.BuildSuperviseCommand());
        root.Subcommands.Add(BuildInitCommand());
        root.Subcommands.Add(BuildProbeCommand());

        // Ctrl-C is owned by the orchestrator's AbortSignal (graceful abort: stop scheduling,
        // report partial results, exit 130). System.CommandLine's own termination handling
        // would hard-kill the process 2s after the signal, cutting that wind-down off mid-report.
        return await root.Parse(args).InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null });
    }

    // `mutato init` — the one-command repo on-ramp (docs/ERGONOMICS.md).
    static Command BuildInitCommand()
    {
        var project = new Option<string[]>("--project")
        {
            Description = "project to mutate (picked from a list, or discovered, if omitted). Repeatable: one run mutates every target given"
        };
        var testsProject = new Option<string[]>("--tests-project")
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
          + "plus a .gitignore that keeps reports/ untracked; a legacy mutation-config.json is "
          + "migrated) and suggest "
          + "a pinned tool manifest for CI. With no --project/--tests-project it asks for the projects to mutate, "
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

    // `mutato probe` — the discovery-only server-mode probe (ServerModeProbe). Separate from a
    // mutation run on purpose: it answers "can this suite be driven at all, and how many tests
    // does it have" without building, instrumenting, or binding a single platform type, which is
    // exactly the question left open when a host gate refuses a suite or a baseline runs no tests.
    static Command BuildProbeCommand()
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
            return await ProbeCommand.RunAsync(dll, budget);
        });
        return probe;
    }

    /// <summary>A repeatable list flag as one comma-separated value, the config file's spelling; null when unset.</summary>
    static string? Joined(string[]? values) => values is { Length: > 0 } ? string.Join(',', values) : null;

    const string RootDescription = """
        mutato — mutation testing via type-aware source rewrite (csc-mutato).

        First time in a repo? `mutato init` sets up the .mutato/ home — a starter config.json
        (keys mirror the flag names) plus a .gitignore that keeps reports/ untracked (and, with
        --hooks, adds the optional Mutato.Testing hooks package to the test project). With no
        --project/--tests, mutato reads .mutato/config.json (or a legacy ./mutation-config.json)
        if present, else auto-discovers a target/test project pair under the current directory
        (preferring tests that reference Mutato.Testing).

        Cooperative hooks (optional): reference Mutato.Testing from the test project and wire
        MutationTesting.CancellationToken/DeclareOperationSize or MutationTimeGuard.Wrap(timeProvider) where your
        tests control time/waiting — slow/deadlocking mutants then die at the request site
        instead of hanging to the timeout. Inert under a normal test run.

        Exit codes:
          0    the run completed, whatever the score (survivors are not a failure)
          1    no trustworthy result: red or empty baseline, build/instrumentation failure, bad flag
          2    the score is below the break threshold (--threshold-break, or thresholds.break in config;
               --threshold-basis/thresholds.basis picks the covered or the all-mutants score)
          130  aborted with Ctrl-C; the partial results are still reported

        e.g.  mutato --project src/Polly.Core/Polly.Core.csproj \
                     --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
                     --filter Polly.Retry.RetryHelper -w 4
        """;
}
