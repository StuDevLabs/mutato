using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The discovery-only server-mode probe, against a real MTP application: THIS one. Cli.Tests is
/// a TUnit suite, so it is itself a Microsoft.Testing.Platform server — probing it exercises the
/// whole path (apphost launch, loopback dial-back, initialize handshake, discovery, exit) end to
/// end without a fixture, and it is discovery only, so the child runs no test and re-entry is
/// impossible.
/// </summary>
public class ServerModeProbeTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    private string TempDir()
    {
        var dir = Directory.CreateTempSubdirectory("probe-").FullName;
        _dirs.Add(dir);
        return dir;
    }

    [Test]
    public async Task Drives_a_real_mtp_suite_and_counts_its_tests()
    {
        // Fully qualified: TUnit's global usings bring a HookType.Assembly into scope.
        var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
        var result = await ServerModeProbe.RunAsync(self, TimeProvider.System);

        await Assert.That(result.Error).IsNull();
        await Assert.That(result.Connected).IsTrue();
        // This assembly's own tests: the exact count moves with every test added, so the claim is
        // only that discovery found the suite rather than an empty one.
        await Assert.That(result.TestCount).IsGreaterThan(0);
        // serverInfo names the PLATFORM (test-anywhere <mtp version>), not the framework — which
        // is the identity worth reporting, since the platform version is what the in-process
        // hosts have to bind.
        await Assert.That(result.ServerName).IsNotNull();
        await Assert.That(ServerModeProbe.Summarize(result)).Contains("discovered");
    }

    [Test]
    public async Task Reports_an_undrivable_app_instead_of_throwing()
    {
        // A file that is not a .NET application at all: `dotnet <junk.dll>` exits before dialling
        // back, and the client surfaces that exit rather than waiting out the connection budget.
        var junk = Path.Combine(TempDir(), "NotAnApp.dll");
        await File.WriteAllTextAsync(junk, "this is not an assembly");

        var result = await ServerModeProbe.RunAsync(junk, TimeProvider.System, TimeSpan.FromSeconds(30));

        await Assert.That(result.Connected).IsFalse();
        await Assert.That(result.Error).IsNotNull().And.IsNotEmpty();
        await Assert.That(result.TestCount).IsEqualTo(0);
        await Assert.That(ServerModeProbe.Summarize(result)).Contains("could not be driven");
    }

    /// <summary>`--timeout` is an arbitrary int, and CancelAfter rejects a negative delay — so
    /// `mutato probe app.dll --timeout -1` must not escape the probe as an ArgumentOutOfRangeException
    /// from the setup: the method promises it never throws.</summary>
    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(int.MaxValue)] // seconds — past CancelAfter's millisecond ceiling
    public async Task A_nonsense_budget_is_answered_not_thrown(int seconds)
    {
        var self = System.Reflection.Assembly.GetExecutingAssembly().Location;

        var result = await ServerModeProbe.RunAsync(self, TimeProvider.System, TimeSpan.FromSeconds(seconds));

        await Assert.That(result.Connected).IsFalse();
        await Assert.That(result.Error).IsNotNull().And.Contains("budget");
    }

    /// <summary>The orchestrator runs this under a live AbortSignal, so a Ctrl-C must stop the
    /// diagnostic rather than hold an aborting run for the whole budget.</summary>
    [Test]
    public async Task A_cancelled_caller_stops_the_probe()
    {
        var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await ServerModeProbe.RunAsync(self, TimeProvider.System, ct: cts.Token);

        await Assert.That(result.Connected).IsFalse();
        await Assert.That(result.Error).IsEqualTo("cancelled");
        // Well inside the 60s default budget: the point is that the caller's token wins, not the deadline.
        await Assert.That(result.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Applies_only_where_a_platform_can_answer()
    {
        var dir = TempDir();
        await Assert.That(ServerModeProbe.Applies(dir)).IsFalse();

        // The protocol is the platform's: a VSTest-only suite (xUnit v2, NUnit, classic MSTest)
        // deploys no server to talk to, and probing it would buy a launch failure.
        await File.WriteAllBytesAsync(Path.Combine(dir, "nunit.framework.dll"), []);
        await Assert.That(ServerModeProbe.Applies(dir)).IsFalse();

        await File.WriteAllBytesAsync(Path.Combine(dir, "Microsoft.Testing.Platform.dll"), []);
        await Assert.That(ServerModeProbe.Applies(dir)).IsTrue();
    }
}
