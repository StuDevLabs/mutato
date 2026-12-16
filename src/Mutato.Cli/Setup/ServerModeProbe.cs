using System.Diagnostics;
using System.Globalization;
using Microsoft.Testing.Platform.ServerMode.Client;
using Mutato.Cli.Presentation;
using Mutato.Cli.Sweep;

namespace Mutato.Cli.Setup;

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
/// abort. The probe gives both messages a fact instead of a guess: if server mode discovers N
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

    /// <summary>How the probe launches the test app: its name, a dial-back deadline inside the probe's own budget, and
    /// the environment a test process gets, without the credentials CI hands the job or the job's summary and upload
    /// token.</summary>
    internal static MtpServerClientOptions Options(TimeSpan budget)
    {
        var options = new MtpServerClientOptions
        {
            ClientName = "mutato",
            ClientVersion = typeof(ServerModeProbe).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            // The app must dial back inside the same budget the whole probe gets; otherwise
            // the client's own 90s default would outlive our deadline and report the wrong cause.
            ConnectionTimeout = budget,
        };
        // The client adds these to the inherited environment; a null value leaves the variable out.
        foreach (var name in TestHostEnv.CiCredentialVariables.Concat(TestHostEnv.JobOutputVariables))
        {
            options.EnvironmentVariables[name] = null;
        }
        return options;
    }

    /// <summary>Launch, initialize, discover, exit. Never throws: every failure — bad path, an
    /// app that exits before dialling back, a protocol mismatch, the deadline — comes back as a
    /// <see cref="Result"/> with <see cref="Result.Connected"/> false, because every caller is
    /// already on an error path and a probe must not become the thing that fails.</summary>
    public static async Task<Result> RunAsync(string testDll, TimeProvider time, TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var budget = timeout ?? DefaultTimeout;
        var began = time.GetTimestamp();

        // The budget comes from `--timeout`, an arbitrary int, and a timed token rejects a
        // negative delay as well as anything past int.MaxValue milliseconds. That setup sits
        // outside the try below, so an unchecked budget escapes as an ArgumentOutOfRangeException
        // — which breaks the promise made above (this method answers, it does not throw).
        if (budget <= TimeSpan.Zero || budget.TotalMilliseconds > int.MaxValue)
        {
            return Failed(time.GetElapsedTime(began), string.Create(CultureInfo.InvariantCulture,
                $"the probe budget must be between 1s and {TimeSpan.FromMilliseconds(int.MaxValue).TotalDays:N0} days (got {budget.TotalSeconds:N0}s)"));
        }

        using var expiry = new CancellationTokenSource(budget, time);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);

        // Nodes arrive on the client's read loop, so the set is guarded. Counting distinct
        // uids (not update messages) is what makes this a test count: discovery reports each
        // node once, but re-reporting would double-count, and `group` nodes are containers
        // (class / namespace), not tests.
        var uids = new HashSet<string>(StringComparer.Ordinal);
        var gate = new object();

        IMtpServerClient? client = null;
        try
        {
            var options = Options(budget);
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
                return Failed(time.GetElapsedTime(began), $"{Describe(caps)} does not advertise discovery support");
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
                caps.MultiRequestSupport, time.GetElapsedTime(began), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(time.GetElapsedTime(began), $"no answer within {budget.TotalSeconds:N0}s");
        }
        catch (OperationCanceledException)
        {
            return Failed(time.GetElapsedTime(began), "cancelled");
        }
        catch (Exception ex)
        {
            return Failed(time.GetElapsedTime(began), ex.Message.Trim());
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

    private static Result Failed(TimeSpan elapsed, string error) =>
        new(false, 0, null, null, null, false, elapsed, error);

    /// <summary>Which refusal is asking for a second opinion — it decides how the probe's
    /// answer should be read, not how it is taken.</summary>
    public enum Refusal
    {
        /// <summary>A host gate refused to bind the suite (MTP 1.x). The question is whether the
        /// suite itself is healthy, i.e. whether the limitation is ours.</summary>
        UnbindableHost,

        /// <summary>The baseline ran zero tests. The question is whether ANY runner can see
        /// tests here, i.e. host binding versus an empty suite.</summary>
        EmptyBaseline,
    }

    /// <summary>Ask the suite's own runner — over MTP server mode, discovery only, binding no
    /// platform type — what it can see, and print the answer under a refusal that could not
    /// otherwise tell "mutato cannot host this" from "there is nothing here to host". Strictly a
    /// diagnostic on an already-failing path: it runs no test, changes no verdict, and its own
    /// failure is just another line.</summary>
    public static async Task ReportAsync(string tests, string testDir, Refusal refusal, TimeProvider time,
        CancellationToken ct, TestSelection? selection = null)
    {
        if (!Applies(testDir))
        {
            return;
        }

        // The run's AbortSignal already owns Ctrl-C here, and it deliberately swallows the first
        // press — so without this token a probe would hold an aborting run for its whole budget.
        var result = await RunAsync(tests, time, DiagnosticTimeout, ct);
        if (ct.IsCancellationRequested)
        {
            // Cancelled by the user, not by the suite. Saying nothing is the only honest option:
            // the lines below would read a Ctrl-C as evidence about the test app. The exit code is
            // unchanged — the refusal that asked for this diagnostic is still what ended the run,
            // and relabelling it as an abort would mislead anything reading it in CI.
            return;
        }
        SetupLog.Refuse($"  server-mode probe: {Summarize(result)}");
        SetupLog.Refuse("  " + (result, refusal) switch
            {
                ({ Connected: false }, _) =>
                    "so the probe adds nothing here — the suite could not be driven by its own runner either, "
                    + "which usually means the failure is in the test app itself rather than in how mutato hosts it.",
                ({ TestCount: 0 }, _) =>
                    "so the suite really does run no tests under its own runner — fix that first; no host can score an empty suite.",
                (_, Refusal.UnbindableHost) =>
                    "so the suite is healthy and the refusal above is mutato's in-process binding, not your tests.",
                // With a test selection in play the probe cannot narrow it further: it discovers the WHOLE
                // suite, so a non-empty count rules out "there are no tests" and leaves exactly two
                // candidates. Naming both beats picking one.
                _ when selection is not null =>
                    $"so the suite IS discoverable: either {selection.Describe()} leaves no class with tests here, "
                    + "or the host did not bind the suite (try another --host: mtp, vstest).",
                _ =>
                    "so the suite IS discoverable and the empty baseline is a host-binding problem, not an empty suite — "
                    + "try another --host (mtp, vstest).",
            });
    }
}
