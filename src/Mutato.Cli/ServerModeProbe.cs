using System.Diagnostics;
using System.Globalization;
using Microsoft.Testing.Platform.ServerMode.Client;

namespace Mutato.Cli;

/// <summary>
/// A discovery-only probe of the test application over Microsoft.Testing.Platform's
/// server-mode JSON-RPC protocol: launch it the way the SDK would (sibling apphost, else
/// `dotnet &lt;dll&gt;`), initialize, discover, exit. No test is ever executed, nothing is
/// mutated, and no platform type is bound — the client is source-only and speaks JSON over a
/// loopback socket, so the suite runs on its OWN Microsoft.Testing.Platform version.
///
/// That last point is the reason this exists. Every warm host mutato runs a suite with has
/// to bind platform types in-process, which is what makes <see cref="HostGate"/> refuse an
/// MTP 1.x suite outright and what turns a binding failure into the "baseline ran NO tests"
/// abort (#362). Both of those messages used to end with a guess ("check that the host can
/// discover this suite"); the probe answers it with a fact — if server mode discovers N
/// tests, the suite is fine and the limitation is mutato's.
///
/// It is a diagnostic, so it is bounded on both ends: the client's connection wait AND a
/// hard deadline over the whole exchange. A probe that cannot answer in time reports that
/// rather than holding the run.
/// </summary>
internal static class ServerModeProbe
{
    /// <summary>The default budget for a probe: enough for a cold `dotnet &lt;dll&gt;` start plus
    /// discovery on a large suite, short enough that a hung app costs one diagnostic, not the run.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The budget when the probe was nobody's idea — the orchestrator asking for a second
    /// opinion under a refusal. Shorter than <see cref="DefaultTimeout"/> on purpose: the run is
    /// already over, so an unresponsive app must cost a few seconds of extra diagnosis, not a minute.</summary>
    public static readonly TimeSpan DiagnosticTimeout = TimeSpan.FromSeconds(30);

    /// <summary>What the probe learned. <see cref="Connected"/> false means the app could not be
    /// driven at all (<see cref="Error"/> says why); true with <see cref="TestCount"/> 0 is a
    /// real answer — the suite's own runner discovers nothing either.</summary>
    internal sealed record Result(
        bool Connected,
        int TestCount,
        string? ServerName,
        string? ServerVersion,
        string? ProtocolVersion,
        bool MultiRequestSupport,
        TimeSpan Elapsed,
        string? Error);

    /// <summary>Whether a server-mode probe can say anything about this test directory: the
    /// protocol is the platform's, so it takes a suite that deploys the platform. An xUnit v2
    /// / NUnit / MSTest suite (VSTest adapters only) has no server to talk to, and probing it
    /// would buy a connection timeout and a misleading failure line.</summary>
    public static bool Applies(string testDir) =>
        File.Exists(Path.Combine(testDir, "Microsoft.Testing.Platform.dll"));

    /// <summary>Launch, initialize, discover, exit. Never throws: every failure — bad path, an
    /// app that exits before dialling back, a protocol mismatch, the deadline — comes back as a
    /// <see cref="Result"/> with <see cref="Result.Connected"/> false, because every caller is
    /// already on an error path and a probe must not become the thing that fails.</summary>
    public static async Task<Result> RunAsync(string testDll, TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var budget = timeout ?? DefaultTimeout;
        var sw = Stopwatch.StartNew();

        // The budget comes from `--timeout`, an arbitrary int, and CancelAfter rejects a
        // negative delay as well as anything past int.MaxValue milliseconds. That setup sits
        // outside the try below, so an unchecked budget escapes as an ArgumentOutOfRangeException
        // — which breaks the promise made above (this method answers, it does not throw).
        if (budget <= TimeSpan.Zero || budget.TotalMilliseconds > int.MaxValue)
        {
            return Failed(sw, string.Create(CultureInfo.InvariantCulture,
                $"the probe budget must be between 1s and {TimeSpan.FromMilliseconds(int.MaxValue).TotalDays:N0} days (got {budget.TotalSeconds:N0}s)"));
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);

        // Nodes arrive on the client's read loop, so the set is guarded. Counting distinct
        // uids (not update messages) is what makes this a test count: discovery reports each
        // node once, but re-reporting would double-count, and `group` nodes are containers
        // (class / namespace), not tests.
        var uids = new HashSet<string>(StringComparer.Ordinal);
        var gate = new object();

        IMtpServerClient? client = null;
        try
        {
            var options = new MtpServerClientOptions
            {
                ClientName = "mutato",
                ClientVersion = typeof(ServerModeProbe).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                // The app must dial back inside the same budget the whole probe gets; otherwise
                // the client's own 90s default would outlive our deadline and report the wrong cause.
                ConnectionTimeout = budget,
            };

            client = await MtpServerClient.LaunchAsync(testDll, options, cts.Token).ConfigureAwait(false);
            client.TestNodesUpdated += (_, e) =>
            {
                foreach (var change in e.Changes)
                {
                    if (change.NodeType == "action" && change.Uid is { Length: > 0 } uid)
                    {
                        lock (gate)
                        {
                            uids.Add(uid);
                        }
                    }
                }
            };

            var caps = await client.InitializeAsync(cts.Token).ConfigureAwait(false);
            if (!caps.SupportsDiscovery)
            {
                return Failed(sw, $"{Describe(caps)} does not advertise discovery support");
            }

            // The client's ordering guarantee: when this returns, every TestNodesUpdated
            // handler for this discovery has already run — no settle delay, no sentinel.
            await client.DiscoverTestsAsync(cts.Token).ConfigureAwait(false);

            int count;
            lock (gate)
            {
                count = uids.Count;
            }

            // Ask for a protocol-level shutdown before teardown kills the process, so a suite
            // with global cleanup gets to run it. Best effort: the probe's answer is already in.
            try
            {
                await client.ExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // An app that has already gone away needs no exit notification.
            }

            return new Result(true, count, caps.ServerName, caps.ServerVersion, caps.ProtocolVersion,
                caps.MultiRequestSupport, sw.Elapsed, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(sw, $"no answer within {budget.TotalSeconds:N0}s");
        }
        catch (OperationCanceledException)
        {
            return Failed(sw, "cancelled");
        }
        catch (Exception ex)
        {
            return Failed(sw, ex.Message.Trim());
        }
        finally
        {
            if (client is not null)
            {
                try
                {
                    await client.ShutdownAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Teardown of a probe is not news; the Result above is what the caller wanted.
                }

                client.Dispose();
            }
        }
    }

    /// <summary>One line for a log or an error block: what answered and what it found. Note the
    /// server names the PLATFORM (`test-anywhere &lt;mtp version&gt;`), not the test framework — which
    /// is the useful identity here, since the platform version is exactly what the in-process
    /// hosts have to bind and what <see cref="HostGate"/> gates on.</summary>
    public static string Summarize(Result r) => r switch
    {
        { Connected: false } => $"could not be driven over server mode ({r.Error})",
        _ => string.Create(CultureInfo.InvariantCulture,
            $"the suite's own runner discovered {r.TestCount:N0} test{(r.TestCount == 1 ? "" : "s")} in {r.Elapsed.TotalSeconds:N1}s{ServerSuffix(r)}"),
    };

    private static string ServerSuffix(Result r) =>
        r.ServerName is null ? "" : $" (server {r.ServerName}{(r.ServerVersion is null ? "" : " " + r.ServerVersion)})";

    private static string Describe(MtpServerCapabilities caps) =>
        (caps.ServerName, caps.ServerVersion) switch
        {
            (null, _) => "the suite's own runner",
            ({ } name, null) => name,
            ({ } name, { } version) => $"{name} {version}",
        };

    private static Result Failed(Stopwatch sw, string error) =>
        new(false, 0, null, null, null, false, sw.Elapsed, error);
}
