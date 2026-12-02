namespace Mutato.Cli;

// The internal warm/coverage worker, spawned as `dotnet exec Mutato.Cli.dll --worker`.
// It loads the test assembly and the instrumented target IN-PROCESS and drives the
// chosen framework host, streaming line-oriented commands/results over stdio.
public static class WorkerEntry
{
    public static async Task<int> RunAsync(
        string testsArg,
        string? host,
        TestSelection? selection,
        bool coldRun = false)
    {
        var wTests = Path.GetFullPath(testsArg);
        var wDir = Path.GetDirectoryName(wTests)!;
        // The worker is `dotnet exec Mutato.Cli.dll`, so AppContext.BaseDirectory and the cwd
        // both point at MUTATO's bin dir, not the test output dir. Most suites don't care, but
        // any test that resolves files relative to its base directory does — notably ASP.NET
        // MvcTesting (WebApplicationFactory), which loads a referenced app's <App>.deps.json
        // from AppContext.BaseDirectory and hard-fails ("Can't find X.deps.json ...") when it's
        // the wrong folder. Point both at the test dir so the in-process host behaves like a
        // normal `dotnet test` launched from the test output folder.
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", wDir + Path.DirectorySeparatorChar);
        try
        {
            Directory.SetCurrentDirectory(wDir);
        }
        catch { }
        // Same fidelity gap, one knob over: the dotnet host recorded MUTATO's own deps.json
        // in APP_CONTEXT_DEPS_FILES, and Microsoft.Extensions.DependencyModel resolves
        // DependencyContext.Load(GetEntryAssembly()) / .Default from that list. A suite that
        // scans the application's dependency graph for its own assemblies (Carter's
        // DependencyContextAssemblyCatalog module/validator discovery) then sees mutato's
        // graph and finds nothing. A real testhost launch gets the TEST project's deps.json
        // as the application deps (`dotnet exec --depsfile tests.deps.json ...`); present
        // the same view by putting the test's deps.json first (the "application" slot —
        // any host-provided extras stay behind it as non-application deps).
        var wDeps = Path.Combine(wDir, Path.GetFileNameWithoutExtension(wTests) + ".deps.json");
        if (File.Exists(wDeps))
        {
            AppContext.SetData("APP_CONTEXT_DEPS_FILES",
                AppContext.GetData("APP_CONTEXT_DEPS_FILES") is string prior && prior.Length > 0
                    ? wDeps + ";" + prior
                    : wDeps);
        }
        // And the native search path: the dotnet host built it from mutato's deps.json, so a
        // library the suite ships under runtimes/<rid>/native (SQLitePCLRaw's e_sqlite3) would
        // never load. Resolve it from the test's deps.json, as the test project's launch does.
        SuiteNativeLibraries.Install(wTests);
        // The runtime the mutated code calls into is INJECTED into the target assembly — a
        // separate COPY of MutantContext from the host's own. That's fine: all copies alias
        // the same corlib state cells (see MutantContext's class doc), so the host mutates
        // state through its own typed copy and the target (and any opt-in test hooks) see it.
        // No redirects, no reflection bridge — the worker just uses MutantContext directly.
        // Resolver must be installed before the worker types JIT (they reference the
        // framework/platform assemblies that live beside the test assembly).
        LastChanceResolver.Install(wDir);
        // And TRUSTED_PLATFORM_ASSEMBLIES: the host filled it from mutato's deps.json, so a suite that compiles against
        // it (generator and analyzer tests) could not see its own target (#766). After the resolver, whose bind trace
        // records the list the runtime binds from; before any host, so the cold one-shot gets it too.
        SuiteTrustedAssemblies.Install(wTests);
        // The parent passes the host its gate settled on (WorkerPool), so this is normally explicit;
        // auto-selection here is the registry's precedence ladder, the SAME rule the gate applies.
        var hostKind = TestHostRegistry.Resolve(wDir, host);

        // Cold one-shot: run the suite once and exit with the verdict (see ColdVerdict).
        // Originally VSTest-only, because a VSTest test app's auto-generated Main is EMPTY and the
        // cold phase could not `dotnet exec tests.dll` for it. It is now the preferred cold path for
        // any host with a cold runner: a bare exec leaves mutato outside the loop, unable to bail on
        // the first failure or to notice that a hung mutant has gone silent. Hosts without one still
        // take the bare-exec path in the orchestrator's cold phase.
        if (coldRun)
        {
            return await TestHostRegistry.RunColdAsync(hostKind, wTests, selection);
        }

        // Before the host adapter loads the suite: a warm lane reruns tests in one process, so
        // libraries that refuse a second run in-process (Verify's unique-prefix check) must be
        // relaxed before their first use. See SuiteQuirks.
        SuiteQuirks.Install();

        // The warm loop: preamble first (stdout claimed for IPC before any host code runs),
        // then the host adapter (discovery, and for tunit the fallback decision),
        // then the one protocol loop.
        var ipc = WarmHostLoop.Preamble();
        var (testHost, hostName, fallbackReason) = await TestHostRegistry.CreateWarmHostAsync(
            hostKind,
            wTests,
            selection);
        await WarmHostLoop.ServeAsync(testHost, Console.In, ipc, hostName, fallbackReason);
        return 0;
    }
}
