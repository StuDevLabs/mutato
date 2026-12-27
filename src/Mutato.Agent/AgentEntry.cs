using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The worker: run inside the suite's own process (see StartupHook), it loads the test assembly and the instrumented
/// target and drives the chosen framework host, streaming line-oriented commands and results over stdio. The process
/// is the suite's, so its runtime, deps files, trusted assemblies, native search path, base directory and entry
/// assembly are the ones <c>dotnet test</c> would give it, with nothing to fake.
/// <para>
/// The runtime the mutated code calls into is injected into the target assembly, a separate copy of MutantContext
/// from the agent's own. All copies alias the same corlib state cells (see MutantContext), so the agent sets state
/// through its own typed copy and the target (and any opt-in test hooks) see it.
/// </para>
/// </summary>
internal static class AgentEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? tests = null, host = null, include = null, exclude = null, excludeTests = null, excludeCategories = null;
        var mstestArgs = new List<string>();
        var cold = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--test-assembly":
                    tests = args[++i];
                    break;
                case "--host":
                    host = args[++i];
                    break;
                case "--test-class":
                    include = args[++i];
                    break;
                case "--exclude-test-class":
                    exclude = args[++i];
                    break;
                case "--exclude-test":
                    excludeTests = args[++i];
                    break;
                case "--exclude-test-category":
                    excludeCategories = args[++i];
                    break;
                case "--mstest-config":
                    mstestArgs.AddRange(["--config-file", args[++i]]);
                    break;
                case "--mstest-settings":
                    mstestArgs.AddRange(["--settings", args[++i]]);
                    break;
                case "--mstest-filter":
                    mstestArgs.AddRange(["--filter", args[++i]]);
                    break;
                case "--mstest-minimum":
                    mstestArgs.AddRange([MtpHost.MinimumExpectedTests, args[++i]]);
                    break;
                case "--cold-run":
                    cold = true;
                    break;
                default:
                    throw new ArgumentException($"unknown agent argument '{args[i]}'");
            }
        }

        var testPath = Path.GetFullPath(tests ?? throw new ArgumentException("--test-assembly is required"));
        var testDir = Path.GetDirectoryName(testPath)!;
        var selection = TestSelection.From(include, exclude, excludeTests, excludeCategories);
        // Before any host code runs, so a name the suite's process keeps failing to bind is counted from the start.
        BindMissOdometer.Install();
        // The parent passes the host its gate settled on (WorkerPool), so this is normally explicit; auto-selection
        // here is the registry's precedence ladder, the same rule the gate applies.
        var hostKind = TestHostRegistry.Resolve(testDir, host, testPath);

        // Cold one-shot: run the suite once and exit with the verdict (see ColdVerdict). It beats a bare exec of the
        // suite: it bails at the first failure, notices a hung mutant going silent, and runs a VSTest app, whose own
        // Main is empty. Hosts without one take the bare-exec path in the orchestrator's cold phase.
        if (cold)
        {
            return await HostFactory.RunColdAsync(
                hostKind,
                testPath,
                selection,
                mstestArgs.ToArray(),
                TimeProvider.System);
        }

        // Before the host loads the suite: a warm lane reruns tests in one process, so libraries that refuse a second
        // run in-process (Verify's unique-prefix check) must be relaxed before their first use. See SuiteQuirks.
        SuiteQuirks.Install();

        // The warm loop: preamble first (stdout claimed for IPC before any host code runs), then the host (discovery,
        // and for tunit the fallback decision), then the one protocol loop.
        var ipc = WarmHostLoop.Preamble();
        var (testHost, hostName, fallbackReason) = await HostFactory.CreateWarmHostAsync(
            hostKind,
            testPath,
            selection,
            mstestArgs.ToArray());
        await WarmHostLoop.ServeAsync(testHost, Console.In, ipc, TimeProvider.System, hostName, fallbackReason);
        return 0;
    }
}
