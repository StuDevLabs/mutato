using System.Reflection;

namespace Mutato.Cli;

/// <summary>
/// The up-front host gate. mutato drives a suite in strict preference order
/// (<see cref="TestHostRegistry.Resolve"/>): TUnit's own engine in-process (marker: TUnit.Engine.dll, falling back
/// to MTP), xUnit v3's native console runner (marker: xunit.v3.core.dll, on a major mutato has a host for — #363),
/// an in-process Microsoft.Testing.Platform host (markers: xunit.v3.mtp-v*.dll, or a bare
/// Microsoft.Testing.Platform.dll), the in-process NUnit host (marker: nunit.framework.dll 3.14+, #663), and
/// — LAST — the in-process VSTest adapter host (marker: *TestAdapter.dll) for VSTest-only suites (xUnit v2,
/// older NUnit, classic MSTest).
/// A project deploying none of these has nothing we can bind; fail fast with a
/// comprehensible message instead of dying mid-flight in a worker.
/// </summary>
internal static class HostGate
{
    /// <summary>The gate's verdict. <see cref="Host"/> null means the run stops (the reason is
    /// already on stderr). <see cref="ServerProbeWorthwhile"/> marks the one refusal that is
    /// about MUTATO's binding rather than the suite — the MTP 1.x gate — where a discovery-only
    /// <see cref="ServerModeProbe"/> can add the fact the message otherwise lacks: whether the
    /// suite runs fine under its own runner.</summary>
    internal readonly record struct HostDecision(string? Host, bool ServerProbeWorthwhile = false);

    /// <summary>Returns the effective host — explicit --host wins, else the same
    /// auto-detection the worker applies; needed up front for the host-specific gates here
    /// and the cold-phase recipe (the VSTest host can't cold-run via `dotnet exec
    /// tests.dll`) — or null after printing the error when no host can bind (or a gate
    /// below fails).</summary>
    public static string? Evaluate(string testDir, string? host) => EvaluateDetailed(testDir, host).Host;

    /// <summary>The refusal for a --host the registry does not know, naming the replacement of a removed one.</summary>
    internal static string UnknownHostMessage(string host) => host switch
    {
        "tunit-direct" => "--host tunit-direct: removed; use --host tunit (the TUnit default)",
        "mtp-inproc" => "--host mtp-inproc: removed; use --host mtp",
        _ => $"--host {host}: unknown host (expected one of: {string.Join(", ", TestHostRegistry.KnownHosts)})",
    };

    /// <inheritdoc cref="Evaluate"/>
    /// <param name="err">Where the refusals and warnings go: stderr unless the caller words them itself (#765).</param>
    internal static HostDecision EvaluateDetailed(string testDir, string? host, TextWriter? err = null)
    {
        err ??= Console.Error;
        // An unrecognised --host used to fall through to the child's silent xUnit catch-all —
        // a stale string then ran the WRONG host without a word. Fail here, where the message
        // is readable, before anything is built or spawned.
        if (host is not null && !TestHostRegistry.IsKnown(host))
        {
            err.WriteLine(UnknownHostMessage(host));
            return default;
        }

        var hasXunitV3 = File.Exists(Path.Combine(testDir, "xunit.v3.core.dll"));
        var hasMtp = File.Exists(Path.Combine(testDir, "Microsoft.Testing.Platform.dll"));
        var hasVsTestAdapter = TestHostRegistry.AdapterFiles(testDir).Length > 0;
        var nunitServes = TestHostRegistry.NUnitCanServe(testDir);
        if (!hasXunitV3 && !hasMtp && !hasVsTestAdapter && !nunitServes)
        {
            var (fw, fix) = DescribeRunnerless(testDir);
            err.WriteLine(
                $"unsupported: {fw} deploys no test runner mutato can bind — mutato runs tests through "
              + "Microsoft.Testing.Platform (MTP), xUnit v3's native runner, NUnit 3.14 or later, or a VSTest "
              + "adapter, and this suite deploys none (no Microsoft.Testing.Platform.dll, no xunit.v3.core.dll, no "
              + "nunit.framework.dll it can drive, no *.TestAdapter.dll beside the tests).");
            err.WriteLine($"  Fix: {fix}");
            return default;
        }

        var effHost = TestHostRegistry.Resolve(testDir, host);
        var info = TestHostRegistry.Info(effHost);

        // An adapterless NUnit suite passes the runner check above on the NUnit host alone, and the xUnit checks
        // below only read a marker that is there: an explicit --host xunit with none would reach the worker's
        // xUnit factory and fail there instead.
        if (effHost == "xunit" && !hasXunitV3)
        {
            err.WriteLine("--host xunit: no xunit.v3.core.dll found beside the tests");
            err.WriteLine("  Fix: drop --host to let auto-selection pick the host that runs this suite.");
            return default;
        }

        // xunit.v3 major skew (#363): an in-process xUnit host over a major it wasn't built for
        // loads a second xunit.v3.core beside its own and discovers NOTHING from that copy — not an
        // error, an empty run, which used to score 100% (#362). Auto-selection has already stepped
        // around it (Resolve routes the suite to the MTP host); say so, because "host: mtp" on an
        // xUnit suite is a surprise worth one line — but only when it WAS auto-selection: an explicit
        // --host mtp/vstest asked for that host and gets no reroute story. An EXPLICIT --host xunit
        // across the skew is refused outright: we know it discovers nothing, so running it can only
        // end in the zero-test abort.
        // Not for a TUnit suite: an xunit.v3.core beside TUnit tests is some library's dependency, not the runner.
        if (hasXunitV3 && effHost != "tunit"
            && TestHostRegistry.DeployedXunitV3Core(testDir) is { } deployed
            && TestHostRegistry.HostXunitV3Core is { } hostCore)
        {
            if (!TestHostRegistry.XunitV3HostCanServe(testDir))
            {
                if (effHost == "xunit")
                {
                    err.WriteLine(
                        $"--host xunit: the in-process xUnit v3 hosts cover xunit.v3 {hostCore.Major}.x and {TestHostRegistry.XunitDriverMajor}.x and this suite "
                      + $"deploys xunit.v3 {deployed.ToString(3)} — across a major a host loads a second xunit.v3.core beside its own and "
                      + "discovers none of the suite's tests.");
                    err.WriteLine(
                        "  Fix: drop --host (auto-selection routes this suite to the MTP host), or --host mtp explicitly; "
                      + "the suite needs xunit.v3.core.mtp-v2 (xunit.v3.mtp-v2.dll beside the tests) for that.");
                    return default;
                }
                if (host is null)
                {
                    SetupLog.Host(
                        $"  host: {effHost} — xunit.v3 {deployed.ToString(3)} beside the tests, and the in-process xUnit hosts cover "
                      + $"{hostCore.Major}.x and {TestHostRegistry.XunitDriverMajor}.x (across a major they discover nothing), so this suite runs on the {effHost} host");
                }
            }
            else if (host is null && effHost == "xunit" && TestHostRegistry.UsesXunitDriver(deployed))
            {
                SetupLog.Host(
                    $"  host: xunit — xunit.v3 {deployed.ToString(3)} beside the tests, in process on the suite's own xUnit (--host mtp runs it through MTP instead)");
            }
        }

        // #565: a suite assembly built into the internals of another version of one mutato deploys. Under the
        // 3.x xUnit host mutato's copy wins the bind, so auto-selection moved the suite to the isolated MTP host
        // when it could; say so, or say what will break when it could not.
        if (hasXunitV3 && (effHost == "mtp" || effHost == "xunit")
            && !TestHostRegistry.UsesXunitDriver(TestHostRegistry.DeployedXunitV3Core(testDir))
            && TestHostRegistry.XunitV3HostCanServe(testDir)
            && TestHostRegistry.ShadowedInternals(testDir) is { } split)
        {
            var clash = $"{split.Consumer} reaches into the internals of {split.Shadowed} {split.Wants}, and the in-process "
                + $"xUnit host binds mutato's own {split.Shadowed} {split.Gets} in its place";
            if (effHost == "mtp" && host is null)
            {
                SetupLog.Host(
                    $"  host: mtp — {clash}, so this suite runs on the isolated MTP host, which binds the suite's own copy");
            }
            else if (effHost == "xunit")
            {
                err.WriteLine($"  ! {clash}: tests that touch it may fail with MissingMethodException.");
                // With no MTP 2 adapter, neither dropping --host nor --host mtp gets the suite there.
                err.WriteLine(!TestHostRegistry.MtpCanServeXunit(testDir)
                    ? "    Fix: reference xunit.v3.mtp-v2 (MTP 2.x) in the test project, so mutato can run it on its isolated MTP host."
                    : "    Fix: drop --host xunit (or pass --host mtp) to run the suite on the isolated MTP host, which binds its own copy.");
            }
        }
        if (effHost == "nunit")
        {
            var nunit = TestHostRegistry.DeployedNUnit(testDir);
            if (!nunitServes) // explicit --host nunit against a suite it can't take
            {
                err.WriteLine(nunit is null
                    ? "--host nunit: no nunit.framework.dll found beside the tests"
                    : nunit < NUnitHost.Floor
                        ? $"--host nunit: the in-process NUnit host drives NUnit {NUnitHost.Floor.ToString(2)} and later, and this suite deploys {nunit.ToString(3)}"
                        : "--host nunit: a VSTest adapter for another framework is beside the tests, and the NUnit host runs only NUnit's tests");
                // Auto-selection may well pick xUnit or MTP ahead of VSTest, so it isn't named; --host vstest is,
                // only when an adapter is there for it to run.
                err.WriteLine(hasVsTestAdapter
                    ? "  Fix: drop --host to let auto-selection pick the host that runs this suite, or --host vstest for the VSTest adapter."
                    : "  Fix: drop --host to let auto-selection pick the host that runs this suite.");
                return default;
            }
            SetupLog.Host(
                $"  host: nunit — in-process NUnit {nunit!.ToString(3)}, the suite's own runner without the VSTest adapter, serial execution"
              + (host is null && hasVsTestAdapter ? " (--host vstest runs it through the adapter instead)" : ""));
        }
        if (info.RequiresVsTestAdapters)
        {
            var adapters = TestHostRegistry.AdapterFiles(testDir);
            if (adapters.Length == 0) // explicit --host vstest against a non-VSTest test dir
            {
                err.WriteLine("--host vstest: no VSTest adapter (*.TestAdapter.dll) found beside the tests");
                return default;
            }
            SetupLog.Host(
                $"  host: vstest — in-process VSTest adapter ({string.Join(", ", adapters.Select(Path.GetFileName))}), serial execution");
        }

        // The MTP-based warm hosts (mtp, and the TUnit hosts' mtp fallback) run in-process. The
        // isolated driver binds the SUITE's own MTP (its compiled version is only a floor
        // that rolls forward), but that floor is 2.x — and MTP 1.x→2.x was a breaking ABI
        // change (e.g. IDataConsumer moved out of Extensions.TestHost), so a suite on MTP
        // 1.x cannot satisfy the driver's floor. Catch it here with a clear message instead
        // of a mid-run crash.
        var mtpDll = Path.Combine(testDir, "Microsoft.Testing.Platform.dll");
        if (info.UsesMtpPlatform && File.Exists(mtpDll))
        {
            Version? mtpVer = null;
            try
            {
                mtpVer = AssemblyName.GetAssemblyName(mtpDll).Version;
            }
            catch { }
            if (mtpVer is not null && mtpVer.Major < 2)
            {
                err.WriteLine(
                    $"unsupported: the test suite is built against Microsoft.Testing.Platform {mtpVer} but mutato's "
                  + "warm host requires MTP 2.x — the 1.x→2.x major break relocated platform types (IDataConsumer), "
                  + "so the framework adapter throws TypeLoadException at registration under 2.x.");
                err.WriteLine(
                    "  Fix: upgrade the test framework to a version built on MTP 2.x (e.g. a newer TUnit), or pin the "
                  + "adapter to MTP 2.x. (xUnit v3 suites use the separate --host xunit path and are unaffected.)");
                // The one refusal worth a probe: this is a statement about what MUTATO can bind,
                // not about the suite, and server mode binds nothing — so the caller can go and
                // find out whether the suite itself is healthy (and say so) before it exits.
                return new HostDecision(null, ServerProbeWorthwhile: true);
            }
        }
        return new HostDecision(effHost);
    }

    /// <summary>Name the runnerless framework deployed beside the tests and the concrete step
    /// to get a bindable runner in place, so the fail-fast is actionable rather than a bare
    /// "unsupported". Detection is by the framework's own assembly beside the tests (xUnit v2
    /// ships xunit.core.dll / xunit.execution.*.dll — note v3 is xunit.v3.*; NUnit ships
    /// nunit.framework.dll; MSTest ships Microsoft.VisualStudio.TestPlatform.TestFramework.dll).
    /// Since the VSTest host shipped this only fires for projects with no adapter package at
    /// all (framework referenced, runner never installed).</summary>
    internal static (string Framework, string Fix) DescribeRunnerless(string testDir)
    {
        bool Has(string dll) => File.Exists(Path.Combine(testDir, dll));

        if (Has("nunit.framework.dll"))
        {
            return ("NUnit",
                $"upgrade NUnit to {NUnitHost.Floor.ToString(2)} or later (mutato drives it in-process), "
              + "add the NUnit3TestAdapter package (mutato binds its VSTest adapter in-process), "
              + "or enable the MTP runner — NUnit3TestAdapter 6.x plus <EnableNUnitRunner>true</EnableNUnitRunner>.");
        }

        if (Has("xunit.core.dll") || Has("xunit.execution.dotnet.dll"))
        {
            return ("xUnit v2",
                "add the xunit.runner.visualstudio package (mutato binds its VSTest adapter in-process), "
              + "or migrate the tests to xUnit v3 (mutato runs it natively via --host xunit).");
        }

        if (Has("Microsoft.VisualStudio.TestPlatform.TestFramework.dll"))
        {
            return ("MSTest",
                "add the MSTest.TestAdapter package (mutato binds its VSTest adapter in-process), "
              + "or enable the MTP runner — MSTest 3.2+ plus <EnableMSTestRunner>true</EnableMSTestRunner>.");
        }

        return ("this test suite",
            "run the suite on Microsoft.Testing.Platform (MTP) — e.g. TUnit, xUnit v3 with "
          + "xunit.v3.core.mtp-v2, MSTest 3.2+ with EnableMSTestRunner, or NUnit with EnableNUnitRunner "
          + "— use xUnit v3's native runner, or deploy a VSTest adapter (*.TestAdapter.dll) beside the tests.");
    }
}
