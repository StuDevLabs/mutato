using System.Globalization;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Commands;

/// <summary>
/// `mutato probe &lt;tests.dll&gt;` — the printing half of <see cref="ServerModeProbe"/>. Kept
/// apart from the probe itself so the probe stays a pure question ("what does the suite's own
/// runner say?") that the orchestrator's error paths can ask without printing anything.
/// </summary>
internal static class ProbeCommand
{
    public static async Task<int> RunAsync(string testDll, TimeSpan budget, TimeProvider time)
    {
        if (Directory.Exists(testDll))
        {
            Console.Error.WriteLine(
                $"probe: {testDll} is a directory — pass the built test assembly itself (e.g. bin/Debug/net10.0/My.Tests.dll)");
            return 1;
        }
        if (!File.Exists(testDll))
        {
            Console.Error.WriteLine($"probe: no such file: {testDll}");
            return 1;
        }
        if (budget <= TimeSpan.Zero)
        {
            // Caught here as well as in the probe so a mistyped flag is answered before anything
            // is launched, and in the language the user typed it in.
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"probe: --timeout must be a positive number of seconds (got {budget.TotalSeconds:N0})"));
            return 1;
        }

        var full = Path.GetFullPath(testDll);
        var dir = Path.GetDirectoryName(full)!;
        Console.WriteLine(
            $"probing {Path.GetFileName(full)} over Microsoft.Testing.Platform server mode (discovery only — no tests are run)");
        if (!ServerModeProbe.Applies(dir))
        {
            // Said up front rather than left to be inferred from the failure below: a suite
            // with no platform beside it has no server to answer, and the launch will fail on
            // the unrecognised --server argument rather than on anything about the tests.
            Console.WriteLine("  note: no Microsoft.Testing.Platform.dll beside this assembly — server mode is the platform's protocol, "
                + "so a VSTest-only suite (xUnit v2, NUnit, classic MSTest) cannot answer it");
        }

        var result = await ServerModeProbe.RunAsync(full, time, budget);
        if (!result.Connected)
        {
            Console.Error.WriteLine($"  probe failed after {result.Elapsed.TotalSeconds:N1}s: {result.Error}");
            return 1;
        }

        // "server" on the wire is the PLATFORM (test-anywhere <mtp version>), not the test
        // framework — and that is the identity worth showing, since the platform version is what
        // mutato's in-process hosts have to bind and what the MTP 1.x gate refuses.
        Console.WriteLine($"  platform:      {Describe(result)}");
        Console.WriteLine($"  protocol:      {result.ProtocolVersion ?? "1.0"}");
        // The capability a warm server-mode host would want: one connection serving many runs. It
        // is reported exactly as advertised and not interpreted — MTP 2.4 disclaims it and then
        // serves repeat requests anyway (docs/MTP-HOST-DESIGN.md addendum), so claiming either
        // behaviour from this flag would be a guess.
        Console.WriteLine($"  multi-request: {(result.MultiRequestSupport ? "advertised" : "not advertised")}");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  tests:         {result.TestCount:N0} discovered in {result.Elapsed.TotalSeconds:N1}s"));

        if (result.TestCount == 0)
        {
            Console.Error.WriteLine(
                "  the suite's own runner discovered no tests — a mutation run against it could only produce an unmeasured score");
            return 1;
        }
        return 0;
    }

    private static string Describe(ServerModeProbe.Result r) =>
        (r.ServerName, r.ServerVersion) switch
        {
            (null, _) => "(unnamed)",
            ({ } name, null) => name,
            ({ } name, { } version) => $"{name} {version}",
        };
}
