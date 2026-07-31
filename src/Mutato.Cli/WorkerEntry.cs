using System.Reflection;

namespace Mutato.Cli;

// The internal warm/coverage worker, spawned as `dotnet exec Mutato.Cli.dll --worker`.
// It loads the test assembly and the instrumented target IN-PROCESS and drives the
// chosen framework host, streaming line-oriented commands/results over stdio.
public static class WorkerEntry
{
    public static async Task<int> RunAsync(string testsArg, string? host, string? testClass, bool coldRun = false)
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
        try { Directory.SetCurrentDirectory(wDir); } catch { }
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
        // The runtime the mutated code calls into is INJECTED into the target assembly — a
        // separate COPY of MutantContext from the host's own. That's fine: all copies alias
        // the same corlib state cells (see MutantContext's class doc), so the host mutates
        // state through its own typed copy and the target (and any opt-in test hooks) see it.
        // No redirects, no reflection bridge — the worker just uses MutantContext directly.
        // Resolver must be installed before the worker types JIT (they reference the
        // framework/platform assemblies that live beside the test assembly).
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var name = new AssemblyName(e.Name).Name!;
            var p = Path.Combine(wDir, name + ".dll");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };
        // Cold one-shot: run the suite once and exit with the verdict (see ColdVerdict).
        // Originally VSTest-only, because a VSTest test app's auto-generated Main is EMPTY and the
        // cold phase could not `dotnet exec tests.dll` for it. It is now the preferred cold path for
        // any host with a cold runner: a bare exec leaves mutato outside the loop, unable to bail on
        // the first failure or to notice that a hung mutant has gone silent. Hosts without one still
        // take the bare-exec path in the orchestrator's cold phase.
        if (coldRun)
        {
            // Explicit, not a catch-all: routing an unimplemented host into the wrong runner would
            // report a confident verdict from a suite that never ran. The orchestrator only sends
            // hosts listed here (ColdViaWorker), so the throw is a wiring assertion.
            var coldKind = host ?? HostSelect.Auto(wDir);
            return coldKind switch
            {
                "vstest" => VsTestWorker.RunCold(wTests, testClass),
                "xunit" => await XunitV3Worker.RunCold(wTests, testClass),
                _ => throw new InvalidOperationException($"no cold runner for host '{coldKind}'"),
            };
        }

        // Host selection: explicit --host wins; otherwise HostSelect.Auto (the same rule the
        // orchestrator's gates apply). The direct TUnit host (tunit-direct) is opt-in only:
        // it's the fastest per-RUN but falls back to MTP for anything it can't host
        // faithfully (data sources, hooks, injection).
        var hostKind = host ?? HostSelect.Auto(wDir);
        if (hostKind == "tunit-direct")
        {
            await TUnitDirectWorker.Run(wTests, testClass);
        }
        else if (hostKind == "vstest")
        {
            VsTestWorker.Run(wTests, testClass);
        }
        else if (hostKind is "mtp" or "mtp-isolated")
        {
            // The MTP host runs ISOLATED by default (promoted 2026-07-21 after the
            // Polly.Core A/B: 381/381 verdict-identical): the driver loads in a
            // test-rooted ALC where the suite's own MTP wins the bind, retiring the
            // "mutato's MTP must be newest, forever" treadmill (see IsolatedMtpHost).
            // mtp-isolated is the spike-era alias.
            await MtpWorker.Run(wTests, testClass, isolated: true);
        }
        else if (hostKind == "mtp-inproc")
        {
            // Legacy escape hatch: the MTP driver in the DEFAULT load context, where
            // mutato's own MTP wins the bind (the pre-promotion --host mtp). Only for
            // A/B triage of suspected isolation regressions; slated for removal.
            await MtpWorker.Run(wTests, testClass, isolated: false);
        }
        else
        {
            await XunitV3Worker.Run(wTests, testClass);
        }

        return 0;
    }
}

/// <summary>Warm-host auto-selection, shared by the orchestrator's gates and the worker's
/// default: xUnit v3's native runner first (battle-tested, cancels cooperatively), then the
/// MTP host for the frameworks its shims can bind (xunit.v3.mtp-v*, TUnit), and LAST the
/// in-process VSTest adapter host for everything the first two can't touch (xUnit v2, NUnit,
/// classic MSTest). A bare Microsoft.Testing.Platform.dll with no bindable shim and no VSTest
/// adapter still routes to mtp, so FrameworkShim.Detect can name what's missing.</summary>
internal static class HostSelect
{
    public static string Auto(string testDir)
    {
        if (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")))
        {
            return "xunit";
        }

        if (File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v2.dll"))
            || File.Exists(Path.Combine(testDir, "xunit.v3.mtp-v1.dll"))
            || File.Exists(Path.Combine(testDir, "TUnit.Engine.dll")))
        {
            return "mtp";
        }

        return AdapterFiles(testDir).Length > 0 ? "vstest" : "mtp";
    }

    /// <summary>The *testadapter*.dll files beside the tests — the VSTest host's marker and
    /// its load list (xunit.runner.visualstudio.testadapter.dll, NUnit3.TestAdapter.dll,
    /// Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll, ...).</summary>
    public static string[] AdapterFiles(string testDir) =>
        Directory.Exists(testDir)
            ? Directory.GetFiles(testDir, "*.dll")
                .Where(f => Path.GetFileName(f).Contains("testadapter", StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : Array.Empty<string>();
}
