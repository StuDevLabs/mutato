namespace Mutato.Cli;

/// <summary>Builds the worker's host for the kind the parent's gate settled on (<see cref="TestHostRegistry"/>).</summary>
internal static class HostFactory
{
    /// <summary>Build the warm host for the child's protocol loop. The tunit → mtp fallback
    /// decision lives HERE: a suite whose TUnit the in-process driver cannot bind sends the WHOLE
    /// run to the MTP host so verdicts are never silently wrong.</summary>
    /// <returns>The host, the name it goes by, and why that differs from
    /// <paramref name="hostKind"/> when it does.</returns>
    public static async Task<(ITestHost Host, string Name, string? FallbackReason)> CreateWarmHostAsync(
        string hostKind, string testDll, TestSelection? selection, string[] mstestArgs)
    {
        switch (hostKind)
        {
            case "xunit":
                return (await XunitDriverHost.CreateAsync(testDll, selection), hostKind, null);
            case "xunit2":
                try
                {
                    return (Xunit2Host.Create(testDll, selection), hostKind, null);
                }
                catch (Exception e) when ((e is TypeLoadException or MissingMemberException or FileLoadException or FileNotFoundException
                        or System.Reflection.TargetInvocationException)
                    && TestHostRegistry.AdapterFiles(Path.GetDirectoryName(Path.GetFullPath(testDll))!).Length > 0)
                {
                    var reason = $"the in-process xUnit v2 driver could not bind this suite ({e.GetType().Name}: {e.Message})";
                    Console.Error.WriteLine($"[xunit2] {reason} — falling back to the VSTest host for this run.");
                    return (VsTestHost.Create(testDll, selection), "vstest", reason);
                }
            case "vstest":
                return (VsTestHost.Create(testDll, selection), hostKind, null);
            case "nunit":
                return (NUnitHost.Create(testDll, selection), hostKind, null);
            case "mstest":
                return (MtpHost.Create(testDll, selection: null, mstestArgs), hostKind, null);
            case "tunit":
                try
                {
                    return (await TUnitRunnerHost.CreateAsync(testDll, selection), hostKind, null);
                }
                catch (Exception e) when (e is TypeLoadException or MissingMemberException or FileLoadException or FileNotFoundException or System.Reflection.TargetInvocationException)
                {
                    // The suite's TUnit or MTP has moved an internal the driver binds. The MTP host
                    // runs every TUnit, so the run goes there.
                    var reason = $"the in-process TUnit driver could not bind this suite ({e.GetType().Name}: {e.Message})";
                    Console.Error.WriteLine($"[tunit] {reason} — falling back to the MTP host for this run.");
                    return (MtpHost.Create(testDll, selection), "mtp", reason);
                }
            case "mtp":
                // The driver binds the suite's own MTP (see IsolatedMtpHost).
                return (MtpHost.Create(testDll, selection), hostKind, null);
            default:
                // A wiring assertion, not a user error: GateHost validated --host in the
                // parent, so an unknown string here means the spawn recipe and this switch
                // have drifted.
                throw new InvalidOperationException(
                    $"no warm host for '{hostKind}' (expected one of: {string.Join(", ", TestHostRegistry.KnownHosts)})");
        }
    }

    /// <summary>The cold one-shot entry, for the hosts whose <see cref="TestHostInfo.ColdViaWorker"/>
    /// is set. Explicit, not a catch-all: routing an unimplemented host into the wrong runner
    /// would report a confident verdict from a suite that never ran. The orchestrator only
    /// sends hosts listed here, so the throw is a wiring assertion.</summary>
    public static async Task<int> RunColdAsync(
        string hostKind,
        string testDll,
        TestSelection? selection,
        string[] mstestArgs,
        TimeProvider time) => hostKind switch
        {
            "vstest" => await VsTestHost.RunCold(testDll, selection, time),
            "nunit" => await NUnitHost.RunCold(testDll, selection, time),
            "xunit" => await XunitDriverHost.RunCold(testDll, selection, time),
            "xunit2" => await Xunit2Host.RunCold(testDll, selection, time),
            "mstest" => await MtpHost.RunColdMSTest(testDll, mstestArgs, time),
            _ => throw new InvalidOperationException($"no cold runner for host '{hostKind}'"),
        };
}
