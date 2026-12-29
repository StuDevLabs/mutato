using System.Runtime.CompilerServices;
using System.Runtime.Loader;

/// <summary>
/// The worker's way in: the orchestrator starts the suite's own test app (<c>dotnet exec tests.dll</c>)
/// with <c>DOTNET_STARTUP_HOOKS</c> naming this assembly, and the runtime calls <see cref="Initialize"/> before the
/// suite's <c>Main</c>. The process is the suite's: its runtimeconfig chose the runtime and startup switches, its
/// deps.json filled the trusted assemblies and the native search path, its folder is the base directory and its
/// assembly is the entry assembly. The agent never returns to <c>Main</c>: it serves the worker protocol over stdio and
/// exits, so a VSTest app's empty generated <c>Main</c> and an MTP app's own one never run.
/// <para>
/// The runtime requires this type to be named <c>StartupHook</c>, in no namespace.
/// </para>
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        // The worker's arguments, one per line. Only a process the orchestrator started has them; anything that
        // inherits the hook without them is left alone.
        var raw = Environment.GetEnvironmentVariable(Mutato.EnvKnobs.AgentArgs.Name);
        // A process the tests start inherits our environment, and neither may reach it: a `dotnet` the tests launch
        // would load this hook too and be taken over. A hook the user set stays.
        var self = typeof(StartupHook).Assembly.Location;
        var hooks = (Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(h => !string.Equals(Path.GetFullPath(h), self, StringComparison.Ordinal))
            .ToArray();
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS",
            hooks.Length == 0 ? null : string.Join(Path.PathSeparator, hooks));
        Environment.SetEnvironmentVariable(Mutato.EnvKnobs.AgentArgs.Name, null);
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        // mutato's own assemblies (its runtime, the host contract, the framework drivers) sit beside this one and
        // nowhere in the suite's graph, so the default context only finds them through this handler. It answers for
        // nothing else: a host that stands in for testhost adds testhost's own probe (TestFolderProbe) for the rest.
        var agentDir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(agentDir, name.Name + ".dll");
            return name.Name is { } n && n.StartsWith("Mutato.", StringComparison.Ordinal) && File.Exists(path)
                ? context.LoadFromAssemblyPath(path)
                : null;
        };

        Environment.Exit(Run(raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
    }

    // Kept out of Initialize so nothing that needs the handler above is JIT-compiled before it is installed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args)
    {
        try
        {
            return Mutato.Cli.AgentEntry.RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            ReportFatal($"[mutato-agent] {e}");
            return 1;
        }
    }

    /// <summary>Writes to the process's real stderr, which is where the orchestrator looks when a worker dies. Not
    /// through <see cref="Console.Error"/>: a test framework may have swapped it for its own capture by now (TUnit and
    /// MTP do), and the text would die with the process.</summary>
    private static void ReportFatal(string text)
    {
        try
        {
            using var stderr = new StreamWriter(Console.OpenStandardError(), Mutato.Cli.WorkerProtocol.Utf8);
            stderr.WriteLine(text);
        }
        catch (IOException)
        {
            // Nowhere left to say it.
        }
    }
}
