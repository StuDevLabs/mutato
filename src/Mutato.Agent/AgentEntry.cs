using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The test-owned worker: <see cref="WorkerEntry"/>'s job, run inside the suite's own process (see StartupHook).
/// What WorkerEntry has to fake because its process is mutato's — the base directory, the deps files, the native
/// search path, the trusted platform assemblies, the runtimeconfig, a last-chance resolver for names mutato's copies
/// shadow — is already the suite's here, so none of it happens.
/// </summary>
internal static class AgentEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? tests = null, host = null, include = null, exclude = null;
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
                case "--cold-run":
                    cold = true;
                    break;
                default:
                    throw new ArgumentException($"unknown agent argument '{args[i]}'");
            }
        }

        var testPath = Path.GetFullPath(tests ?? throw new ArgumentException("--test-assembly is required"));
        var testDir = Path.GetDirectoryName(testPath)!;
        var selection = TestSelection.From(include, exclude);
        var hostKind = TestHostRegistry.Resolve(testDir, host);
        if (cold)
        {
            return await TestHostRegistry.RunColdAsync(hostKind, testPath, selection);
        }

        SuiteQuirks.Install();
        var ipc = WarmHostLoop.Preamble();
        var (testHost, hostName, fallbackReason) = await TestHostRegistry.CreateWarmHostAsync(
            hostKind,
            testPath,
            selection);
        await WarmHostLoop.ServeAsync(testHost, Console.In, ipc, hostName, fallbackReason);
        return 0;
    }
}
