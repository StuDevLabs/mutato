using System.Reflection;
using System.Reflection.Emit;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The host gate's probe ladder against a temp dir of touched .dll names — seconds instead
/// of the 420s E2E budget. Covers auto-selection order (xUnit v3 native > MTP > VSTest),
/// the explicit---host gates, the MTP 1.x-vs-2.x version gate (against a real generated
/// assembly, since the gate reads AssemblyName metadata), and the runnerless diagnosis.
/// </summary>
public class HostGateTests : IDisposable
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

    private string TempDirWith(params string[] dlls)
    {
        var dir = Directory.CreateTempSubdirectory("hostgate-").FullName;
        _dirs.Add(dir);
        foreach (var d in dlls)
        {
            File.WriteAllBytes(Path.Combine(dir, d), []);
        }
        return dir;
    }

    /// <summary>An on-disk assembly whose AssemblyName carries a real version — touched
    /// empty files won't do for the MTP gate, which reads the metadata.</summary>
    private static void WriteAssembly(string dir, string name, Version version)
    {
        var ab = new PersistedAssemblyBuilder(
            new AssemblyName(name) { Version = version }, typeof(object).Assembly);
        ab.DefineDynamicModule(name);
        ab.Save(Path.Combine(dir, name + ".dll"));
    }

    [Test]
    public async Task Unknown_explicit_host_fails_before_anything_is_spawned()
    {
        var dir = TempDirWith("xunit.v3.core.dll");
        await Assert.That(HostGate.Evaluate(dir, "xunit-v2")).IsNull();
    }

    [Test]
    [Arguments("tunit-direct", "--host tunit")]
    [Arguments("mtp-inproc", "--host mtp")]
    public async Task A_removed_host_is_refused_naming_its_replacement(string removed, string replacement)
    {
        var dir = TempDirWith("TUnit.Engine.dll");
        await Assert.That(HostGate.Evaluate(dir, removed)).IsNull();
        await Assert.That(HostGate.UnknownHostMessage(removed)).Contains("removed; use " + replacement);
    }

    [Test]
    public async Task Runnerless_suite_is_refused_not_crashed_midflight()
    {
        await Assert.That(HostGate.Evaluate(TempDirWith(), null)).IsNull();
    }

    [Test]
    public async Task Xunit_v3_native_runner_wins_auto_selection()
    {
        // Even with an MTP platform deployed beside it — the native runner is first in
        // the ladder, and being non-MTP it must not trip the version gate either.
        var dir = TempDirWith("xunit.v3.core.dll");
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(1, 4, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task Tunit_suite_on_mtp_2x_resolves_to_its_in_process_host()
    {
        var dir = TempDirWith("TUnit.Engine.dll");
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(2, 0, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, null)).IsEqualTo("tunit");
    }

    [Test, NotInParallel("setup-log")]
    [Arguments("TUnit.Engine.dll", null, "tunit")]
    [Arguments("TUnit.Engine.dll", "tunit", "tunit")]
    [Arguments("TUnit.Engine.dll", "mtp", "mtp")]
    [Arguments("xunit.v3.mtp-v2.dll", null, "mtp")]
    [Arguments(null, null, "mtp")]
    public async Task A_suite_on_mtp_2x_prints_the_selected_host(string? marker, string? requested, string expected)
    {
        var dir = marker is null ? TempDirWith() : TempDirWith(marker);
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(2, 0, 0, 0));
        SetupLog.Configure(plain: true);

        HostGate.Evaluate(dir, requested);

        await Assert.That(TestContext.Current!.GetStandardOutput()).Contains($"host: {expected}");
    }

    [Test, NotInParallel("setup-log")]
    [Arguments(null)]
    [Arguments("xunit")]
    public async Task An_xunit_v3_suite_prints_the_selected_host(string? requested)
    {
        var dir = TempDirWith("xunit.v3.runner.common.dll");
        WriteAssembly(dir, "xunit.v3.core", new Version(3, 2, 2, 0));
        SetupLog.Configure(plain: true);

        HostGate.Evaluate(dir, requested);

        await Assert.That(TestContext.Current!.GetStandardOutput()).Contains("host: xunit");
    }

    [Test]
    public async Task Mtp_1x_suite_is_gated_with_a_message_not_a_midrun_crash()
    {
        // The 1.x→2.x ABI break (IDataConsumer relocation) — boundary pinned by the
        // EnumerableAsyncProcessor run. 1.x does not satisfy the isolated driver's floor.
        var dir = TempDirWith("TUnit.Engine.dll");
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(1, 4, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, null)).IsNull();
    }

    [Test]
    public async Task Mtp_1x_refusal_asks_for_a_server_mode_second_opinion()
    {
        // The refusal above is about what mutato can BIND, so it is the one gate where the
        // discovery-only server-mode probe can add a fact (is the suite itself healthy?).
        var dir = TempDirWith("TUnit.Engine.dll");
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(1, 4, 0, 0));
        await Assert.That(HostGate.EvaluateDetailed(dir, null).ServerProbeWorthwhile).IsTrue();
    }

    [Test]
    public async Task Other_refusals_do_not_pay_for_a_probe()
    {
        // A runnerless suite has no platform to answer the protocol, and an unknown --host is a
        // typo: probing either would buy a launch failure and a misleading line.
        await Assert.That(HostGate.EvaluateDetailed(TempDirWith(), null).ServerProbeWorthwhile).IsFalse();
        await Assert.That(
            HostGate.EvaluateDetailed(TempDirWith("xunit.v3.core.dll"), "xunit-v2").ServerProbeWorthwhile).IsFalse();
    }

    [Test]
    public async Task Vstest_adapter_is_the_last_rung_of_the_ladder()
    {
        var dir = TempDirWith("xunit.runner.visualstudio.testadapter.dll", "xunit.core.dll");
        await Assert.That(HostGate.Evaluate(dir, null)).IsEqualTo("vstest");
    }

    [Test]
    public async Task Explicit_vstest_against_an_adapterless_dir_is_refused()
    {
        // The deploy gate passes (an MTP platform exists) but --host vstest has no
        // *.TestAdapter.dll to bind.
        var dir = TempDirWith("TUnit.Engine.dll");
        WriteAssembly(dir, "Microsoft.Testing.Platform", new Version(2, 0, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, "vstest")).IsNull();
    }

    [Test]
    public async Task Adapterless_nunit_is_no_longer_runnerless()
    {
        var dir = TempDirWith();
        WriteAssembly(dir, "nunit.framework", new Version(4, 6, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, null)).IsEqualTo("nunit");
    }

    [Test]
    public async Task Explicit_xunit_without_its_marker_is_refused_on_an_adapterless_nunit_suite()
    {
        // The NUnit host alone gets this suite past the runner check: an explicit xUnit host with no xunit.v3.core
        // beside the tests still has nothing to bind, and is refused here rather than in the worker.
        var dir = TempDirWith();
        WriteAssembly(dir, "nunit.framework", new Version(4, 6, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, "xunit")).IsNull();
    }

    [Test]
    public async Task Explicit_nunit_below_the_floor_is_refused()
    {
        var dir = TempDirWith("NUnit3.TestAdapter.dll");
        WriteAssembly(dir, "nunit.framework", new Version(3, 13, 0, 0));
        await Assert.That(HostGate.Evaluate(dir, "nunit")).IsNull();
        await Assert.That(HostGate.Evaluate(dir, null)).IsEqualTo("vstest");
        // And the adapter host stays reachable on a suite the NUnit host takes.
        var current = TempDirWith("NUnit3.TestAdapter.dll");
        WriteAssembly(current, "nunit.framework", new Version(4, 6, 0, 0));
        await Assert.That(HostGate.Evaluate(current, "vstest")).IsEqualTo("vstest");
    }

    [Test]
    public async Task Explicit_xunit2_requires_xunit_execution_and_vstest_remains_selectable()
    {
        var missing = TempDirWith("xunit.runner.visualstudio.testadapter.dll", "xunit.core.dll");
        await Assert.That(HostGate.Evaluate(missing, "xunit2")).IsNull();
        await Assert.That(HostGate.Evaluate(missing, null)).IsEqualTo("vstest");

        var present = TempDirWith("xunit.runner.visualstudio.testadapter.dll", "xunit.abstractions.dll");
        WriteAssembly(present, "xunit.execution.dotnet", new Version(2, 9, 3, 0));
        await Assert.That(HostGate.Evaluate(present, null)).IsEqualTo("xunit2");
        await Assert.That(HostGate.Evaluate(present, "vstest")).IsEqualTo("vstest");
    }

    [Test]
    [Arguments("nunit.framework.dll", "NUnit")]
    [Arguments("xunit.core.dll", "xUnit v2")]
    [Arguments("Microsoft.VisualStudio.TestPlatform.TestFramework.dll", "MSTest")]
    public async Task Runnerless_diagnosis_names_the_framework(string marker, string expected)
    {
        var (framework, fix) = HostGate.DescribeRunnerless(TempDirWith(marker));
        await Assert.That(framework).IsEqualTo(expected);
        await Assert.That(fix).IsNotEmpty();
    }

    [Test]
    public async Task Runnerless_diagnosis_falls_back_to_a_generic_fix()
    {
        var (framework, _) = HostGate.DescribeRunnerless(TempDirWith());
        await Assert.That(framework).IsEqualTo("this test suite");
    }

    /// <summary>Fixie's VSTest adapter starts the test assembly as a child process of its own and reads the
    /// results back over a pipe, so mutato's in-process coverage never sees a test run: a green baseline, every mutant
    /// NoCoverage, 0.0%. Refused by name, whatever --host asks for, as no host mutato has runs those tests in process.
    /// </summary>
    [Test]
    [Arguments(null)]
    [Arguments("vstest")]
    [Arguments("mtp")]
    public async Task An_out_of_process_adapter_beside_the_tests_is_refused_by_name(string? host)
    {
        var dir = TempDirWith("Fixie.TestAdapter.dll", "Fixie.dll", "Microsoft.Testing.Platform.dll");
        var err = new StringWriter();

        var decision = HostGate.EvaluateDetailed(dir, host, err);

        await Assert.That(decision.Host).IsNull();
        await Assert.That(err.ToString()).Contains("Fixie.TestAdapter");
        await Assert.That(err.ToString()).Contains("child process");
    }

    [Test]
    public async Task An_in_process_adapter_is_not_taken_for_an_out_of_process_one()
    {
        var dir = TempDirWith("xunit.runner.visualstudio.testadapter.dll", "xunit.core.dll");
        var err = new StringWriter();

        await Assert.That(HostGate.EvaluateDetailed(dir, null, err).Host).IsEqualTo("vstest");
        await Assert.That(err.ToString()).IsEmpty();
    }
}
