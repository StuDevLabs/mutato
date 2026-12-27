namespace Mutato;

/// <summary>What a <see cref="Knob"/> is for, which decides how long it may live.</summary>
internal enum KnobKind
{
    /// <summary>Set by the CLI for a process it starts: a compiler wrapper or a test host.</summary>
    Protocol,

    /// <summary>Set only by tests: fault injection, or a threshold sized for a fixture.</summary>
    TestSeam,

    /// <summary>Switches a behaviour away from its default: an A/B, an escape hatch, or an opt-in not yet decided.</summary>
    KillSwitch,

    /// <summary>Logging, tracing, or a measurement override.</summary>
    Diagnostic,

    /// <summary>Documented for users under <c>web/src/content/docs</c>.</summary>
    UserOption,
}

/// <summary>One <c>MUTATO_*</c> environment variable. A kill switch or diagnostic carries the date by which it is
/// either made a documented <see cref="KnobKind.UserOption"/> or deleted.</summary>
internal sealed record Knob(string Name, KnobKind Kind, string Purpose, DateOnly? DecideBy = null)
{
    public string? Value => Environment.GetEnvironmentVariable(Name);
}

/// <summary>
/// Every <c>MUTATO_*</c> environment variable <c>src/</c> reads or sets, declared once. Cli.Tests' EnvKnobsTests
/// fails on a <c>"MUTATO_</c> literal anywhere else under <c>src/</c>, on a decide-by date in the past, on a user option
/// the web docs don't mention, and on a test seam no test sets. The injected runtimes (<c>MutantContext.cs</c>,
/// <c>InjectedMutantContext.fs</c>) compile into the code under test, so they keep their own literals, which the test
/// names one by one.
/// </summary>
internal static class EnvKnobs
{
    public const string Prefix = "MUTATO_";

    // Protocol: the CLI sets these for the compiler wrappers (the instrumentation request and the real compilers).
    public static readonly Knob AgentArgs = new(
        "MUTATO_AGENT_ARGS",
        KnobKind.Protocol,
        "the agent's worker arguments, one per line");
    public static readonly Knob Catalog = new(
        "MUTATO_CATALOG",
        KnobKind.Protocol,
        "Where the wrapper writes the mutant catalog");
    public static readonly Knob Targets = new(
        "MUTATO_TARGETS",
        KnobKind.Protocol,
        "The file listing every target a build instruments");
    public static readonly Knob Only = new(
        "MUTATO_ONLY",
        KnobKind.Protocol,
        "The one assembly the wrapper instruments");
    public static readonly Knob OnlyTf = new("MUTATO_ONLY_TF", KnobKind.Protocol, "That assembly's target framework");
    public static readonly Knob Filter = new("MUTATO_FILTER", KnobKind.Protocol, "--filter: the types to mutate");
    public static readonly Knob Files = new("MUTATO_FILES", KnobKind.Protocol, "--files: the source globs to mutate");
    public static readonly Knob ExcludeFiles = new(
        "MUTATO_EXCLUDE_FILES",
        KnobKind.Protocol,
        "--exclude-files: the source globs never to mutate");
    public static readonly Knob SinceFiles = new(
        "MUTATO_SINCE_FILES",
        KnobKind.Protocol,
        "The file listing --since's changed files");
    public static readonly Knob Numeric = new(
        "MUTATO_NUMERIC",
        KnobKind.Protocol,
        "--numeric-literals: mutate numeric literals");
    public static readonly Knob DataDetail = new(
        "MUTATO_DATA_DETAIL",
        KnobKind.Protocol,
        "--data-detail: mutate large static data tables element by element");
    public static readonly Knob Gated = new(
        "MUTATO_GATED",
        KnobKind.Protocol,
        "The gated operators turned on, as a CSV");
    public static readonly Knob IncludeGenerated = new(
        "MUTATO_INCLUDE_GENERATED",
        KnobKind.Protocol,
        "--include-generated: mutate generated code too");
    public static readonly Knob IgnoreMethods = new(
        "MUTATO_IGNORE_METHODS",
        KnobKind.Protocol,
        "--ignore-methods: methods whose calls get no mutants");
    public static readonly Knob ExcludeOperators = new(
        "MUTATO_EXCLUDE_OPERATORS",
        KnobKind.Protocol,
        "exclude-operators: the operators that make no mutants, as a CSV");
    public static readonly Knob NoAwaitGuard = new("MUTATO_NO_AWAIT_GUARD", KnobKind.Protocol, "--no-await-guard");
    public static readonly Knob NoOptimize = new("MUTATO_NO_OPTIMIZE", KnobKind.Protocol, "--no-optimize");
    public static readonly Knob RealCsc = new(
        "MUTATO_REAL_CSC",
        KnobKind.Protocol,
        "The csc the C# wrapper hands the compile to");
    public static readonly Knob RealFsc = new(
        "MUTATO_REAL_FSC",
        KnobKind.Protocol,
        "The fsc the F# wrapper hands the compile to");
    public static readonly Knob DotnetHost = new(
        "MUTATO_DOTNET_HOST",
        KnobKind.Protocol,
        "The dotnet host the wrappers run the real compiler under");
    public static readonly Knob TraceBuildDir = new(
        "MUTATO_TRACE_BUILD_DIR",
        KnobKind.Protocol,
        "Where the wrappers write each compile's timings for the run trace");

    // Protocol: the CLI sets this for the test host. The injected runtimes read it with their own literal.
    public static readonly Knob IdBases = new(
        "MUTATO_ID_BASES",
        KnobKind.Protocol,
        "Each woven assembly's mutant id base (ADR 0002)");
    public static readonly Knob RunTemp = new(
        "MUTATO_RUN_TEMP",
        KnobKind.Protocol,
        "The run's own temp directory, deleted when the run ends: where a test host puts per-run files (#806)");

    public static readonly Knob WorkerId = new(
        "MUTATO_WORKER_ID",
        KnobKind.Protocol,
        "A test process's number, from 1, which no other live one has: for a suite to keep its ports apart");

    // Test seams.
    public static readonly Knob InjectDriftMs = new(
        "MUTATO_INJECT_DRIFT_MS",
        KnobKind.TestSeam,
        "Makes each warm run in a worker slower than the last (#259)");
    public static readonly Knob InjectHang = new(
        "MUTATO_INJECT_HANG",
        KnobKind.TestSeam,
        "Makes every warm run wait out its budget");
    public static readonly Knob InjectSilenceMs = new(
        "MUTATO_INJECT_SILENCE_MS",
        KnobKind.TestSeam,
        "Holds a suite pass silent, for the hung-test tests");
    public static readonly Knob InjectSqueeze = new(
        "MUTATO_INJECT_SQUEEZE",
        KnobKind.TestSeam,
        "Times out the first run of every nth mutant (#320)");
    public static readonly Knob FaultBail = new(
        "MUTATO_FAULT_BAIL",
        KnobKind.TestSeam,
        "Fails the C# wrapper's compile, or either wrapper itself");
    public static readonly Knob KnownKillerPayoff = new(
        "MUTATO_KNOWN_KILLER_PAYOFF",
        KnobKind.TestSeam,
        "The known-killer payoff, for second-long fixture suites");
    public static readonly Knob ColdProbePayoff = new(
        "MUTATO_COLD_PROBE_PAYOFF",
        KnobKind.TestSeam,
        "The cold probe payoff, for second-long fixture suites");
    public static readonly Knob FirstTouchBudgetMs = new(
        "MUTATO_FIRST_TOUCH_BUDGET_MS",
        KnobKind.TestSeam,
        "The first-touch reroute budget; 0 leaves every first-touch mutant warm");
    public static readonly Knob KillRecheckControl = new(
        "MUTATO_KILL_RECHECK_CONTROL",
        KnobKind.TestSeam,
        "=fail takes every fresh read's kill as unvouched for");
    public static readonly Knob FSharpProbeBoundMs = new(
        "MUTATO_FSHARP_PROBE_BOUND_MS",
        KnobKind.TestSeam,
        "The F# probe compile's bound; 0 disables it");
    public static readonly Knob FSharpCheckBoundMs = new(
        "MUTATO_FSHARP_CHECK_BOUND_MS",
        KnobKind.TestSeam,
        "The F# front-run check's bound (#285); 0 unbounded");

    // Kill switches.
    public static readonly Knob CleanReplay = new(
        "MUTATO_CLEAN_REPLAY",
        KnobKind.KillSwitch,
        "=0 turns off the clean replay (#568)",
        new(2027, 1, 31));
    public static readonly Knob ColdProbe = new(
        "MUTATO_COLD_PROBE",
        KnobKind.KillSwitch,
        "=0 turns off the cold probe (#536)",
        new(2027, 1, 31));
    public static readonly Knob UnreachedRecheck = new(
        "MUTATO_UNREACHED_RECHECK",
        KnobKind.KillSwitch,
        "=0 turns off the unreached recheck (#569)",
        new(2027, 1, 31));
    public static readonly Knob FirstTouchRead = new(
        "MUTATO_FIRST_TOUCH_READ",
        KnobKind.KillSwitch,
        "=0 turns off the first-touch fresh read (#701)",
        new(2027, 1, 31));
    public static readonly Knob TypeInitFirst = new(
        "MUTATO_TYPE_INIT_FIRST",
        KnobKind.KillSwitch,
        "=0 routes a mutant hit under a type initializer as any warm mutant, not warm-first (#825)",
        new(2027, 2, 28));
    public static readonly Knob SharedFailures = new(
        "MUTATO_SHARED_FAILURES",
        KnobKind.KillSwitch,
        "=0 turns off the shared-failure recheck, =1 turns it on for any host (#647)",
        new(2027, 1, 31));
    public static readonly Knob NoQuirks = new(
        "MUTATO_NO_QUIRKS",
        KnobKind.KillSwitch,
        "=1 turns off the suite quirks, Verify's assert-only and fail-fast modes, and the collision retries and recheck (#442)",
        new(2027, 3, 31));
    public static readonly Knob NoBackstop = new(
        "MUTATO_NO_BACKSTOP",
        KnobKind.KillSwitch,
        "=1 turns off the wrappers' compile backstop",
        new(2027, 3, 31));
    public static readonly Knob NoGuards = new(
        "MUTATO_NO_GUARDS",
        KnobKind.KillSwitch,
        "=1 turns off the C# wrapper's guard weaving",
        new(2027, 3, 31));
    public static readonly Knob NoBuildProgress = new(
        "MUTATO_NO_BUILD_PROGRESS",
        KnobKind.KillSwitch,
        "Set, turns off the live build progress (#158)",
        new(2027, 3, 31));
    public static readonly Knob Runtime = new(
        "MUTATO_RUNTIME",
        KnobKind.KillSwitch,
        "A Mutato.Runtime.dll to reference instead of injecting the runtime source; nothing sets it",
        new(2027, 3, 31));
    public static readonly Knob FSharpNoFrontRun = new(
        "MUTATO_FSHARP_NO_FRONTRUN",
        KnobKind.KillSwitch,
        "=1 turns off the F# FCS front-run (#240)",
        new(2027, 3, 31));
    public static readonly Knob FSharpNoBisect = new(
        "MUTATO_FSHARP_NO_BISECT",
        KnobKind.KillSwitch,
        "=1 turns off the F# recovery bisect (#237)",
        new(2027, 3, 31));
    public static readonly Knob FSharpNoNarrow = new(
        "MUTATO_FSHARP_NO_NARROW",
        KnobKind.KillSwitch,
        "=1 turns off the F# splice narrowing (#287)",
        new(2027, 3, 31));
    public static readonly Knob FSharpMutateGenerated = new(
        "MUTATO_FSHARP_MUTATE_GENERATED",
        KnobKind.KillSwitch,
        "=1 turns off the F# line-directive screen (#244)",
        new(2027, 3, 31));
    public static readonly Knob FSharpTypes = new(
        "MUTATO_FSHARP_TYPES",
        KnobKind.KillSwitch,
        "=1 turns on the F# typed-AST tier (M6), off by default since Aug",
        new(2027, 3, 31));

    // Diagnostics.
    public static readonly Knob Trace = new(
        "MUTATO_TRACE",
        KnobKind.Diagnostic,
        "A file for the run trace",
        new(2027, 3, 31));
    public static readonly Knob VerdictLog = new(
        "MUTATO_VERDICT_LOG",
        KnobKind.Diagnostic,
        "A file for the older verdict log",
        new(2027, 3, 31));
    public static readonly Knob Log = new(
        "MUTATO_LOG",
        KnobKind.Diagnostic,
        "A file for the wrappers' log",
        new(2027, 3, 31));
    public static readonly Knob BindTrace = new(
        "MUTATO_BIND_TRACE",
        KnobKind.Diagnostic,
        "A file for the worker's unbound assembly names (#298)",
        new(2027, 3, 31));
    public static readonly Knob BuildProgressLog = new(
        "MUTATO_BUILD_PROGRESS_LOG",
        KnobKind.Diagnostic,
        "Set, logs the build progress logger's own events",
        new(2027, 3, 31));
    public static readonly Knob FSharpNarrowBoundMs = new(
        "MUTATO_FSHARP_NARROW_BOUND_MS",
        KnobKind.Diagnostic,
        "Tightens the F# splice narrowing's per-pass bound (#287)",
        new(2027, 3, 31));

    // User options.
    public static readonly Knob CacheDir = new(
        "MUTATO_CACHE_DIR",
        KnobKind.UserOption,
        "Moves mutato's cache, the run history's default home");
    public static readonly Knob SharedTemp = new(
        "MUTATO_SHARED_TEMP",
        KnobKind.UserOption,
        "=1 leaves every test process the system's temp directory, in place of one of its own");
    public static readonly Knob Gui = new(
        "MUTATO_GUI",
        KnobKind.UserOption,
        "The mutato-gui binary --gui runs, in place of the one beside mutato");
    public static readonly Knob Mascot = new(
        "MUTATO_MASCOT",
        KnobKind.UserOption,
        "--mascot's default: auto, always or never");
    public static readonly Knob NoGitHubSummary = new(
        "MUTATO_NO_GITHUB_SUMMARY",
        KnobKind.UserOption,
        "Set, a run in GitHub Actions writes no section to the job summary");
    public static readonly Knob NoArtifactUpload = new(
        "MUTATO_NO_ARTIFACT_UPLOAD",
        KnobKind.UserOption,
        "Set, a run in GitHub Actions doesn't upload the HTML report as an artifact");
    public static readonly Knob NoPullRequestArtifacts = new(
        "MUTATO_NO_PR_ARTIFACTS",
        KnobKind.UserOption,
        "Set, a run on a pull request in GitHub Actions doesn't publish its reports to the pull request's Artifacts tab");
    public static readonly Knob NoGitHubAnnotations = new(
        "MUTATO_NO_GITHUB_ANNOTATIONS",
        KnobKind.UserOption,
        "Set, a run in GitHub Actions doesn't annotate the lines that have surviving mutants");

    /// <summary>The knobs a compiler wrapper reads from the environment it inherits, outside the instrumentation
    /// request, that change which mutants it keeps or how it weaves them. MSBuild's up-to-date check can't see them, so
    /// the instrument cache's stamp carries the ones set (<c>BuildTooling.Stamp</c>): a run that sets one must not reuse
    /// a build made without it. The probe and check bounds stay out: they move only how long a recovery may take.</summary>
    public static readonly IReadOnlyList<Knob> WrapperBuildInputs =
    [
        FSharpTypes,
        FSharpMutateGenerated,
        FSharpNoFrontRun,
        FSharpNoBisect,
        FSharpNoNarrow,
        NoBackstop,
        NoGuards,
        Runtime,
    ];
}
