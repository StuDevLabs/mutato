using System.Reflection;

namespace Mutato.Cli;

// The internal warm/coverage worker, spawned as `dotnet exec Mutato.Cli.dll --worker`.
// It loads the test assembly and the instrumented target IN-PROCESS and drives the
// chosen framework host, streaming line-oriented commands/results over stdio.
public static class WorkerEntry
{
    public static async Task<int> RunAsync(string testsArg, string? host, string? testClass)
    {
        var wTests = Path.GetFullPath(testsArg);
        var wDir = Path.GetDirectoryName(wTests)!;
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
        // Host selection: explicit --host wins; otherwise auto — xUnit v3 targets use the
        // battle-tested in-process host (it also cancels cooperatively, which MTP can't),
        // anything else goes through the framework-agnostic MTP host (TUnit, ...). The direct
        // TUnit host (tunit-direct) is opt-in only: it's the fastest per-RUN but falls back to
        // MTP for anything it can't host faithfully (data sources, hooks, injection).
        var hostKind = host ?? (File.Exists(Path.Combine(wDir, "xunit.v3.core.dll")) ? "xunit" : "mtp");
        if (hostKind == "tunit-direct")
        {
            await TUnitDirectWorker.Run(wTests, testClass);
        }
        else if (hostKind == "mtp")
        {
            await MtpWorker.Run(wTests, testClass);
        }
        else
        {
            await XunitV3Worker.Run(wTests, testClass);
        }

        return 0;
    }
}
