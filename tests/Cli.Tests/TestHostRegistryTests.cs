using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The host registry is the ONE module that knows the host strings — the auto-selection
/// precedence ladder (xUnit v3 native first, then MTP-shim frameworks, VSTest adapters
/// last), the capability table both sides of the process seam consult, and the cold-exec
/// filter spellings. Each branch is pinned here against a temp dir of touched .dll names —
/// no process, no discovery.
/// </summary>
public class TestHostRegistryTests
{
    private readonly List<string> _dirs = [];

    [After(Test)]
    public void DeleteTempDirs()
    {
        foreach (var dir in _dirs)
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private string TempDir(params string[] touchedDlls)
    {
        var dir = Directory.CreateTempSubdirectory("mutato-registry-test").FullName;
        _dirs.Add(dir);
        foreach (var name in touchedDlls)
        {
            File.WriteAllBytes(Path.Combine(dir, name), Array.Empty<byte>());
        }
        return dir;
    }

    [Test]
    public async Task Xunit_v3_native_runner_wins_the_ladder()
    {
        // Even with an MTP shim AND a VSTest adapter deployed, the native runner is first.
        var dir = TempDir("xunit.v3.core.dll", "xunit.v3.mtp-v2.dll", "xunit.runner.visualstudio.testadapter.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    [Arguments("xunit.v3.mtp-v2.dll")]
    [Arguments("xunit.v3.mtp-v1.dll")]
    public async Task Bindable_mtp_shims_route_to_the_mtp_host(string marker)
    {
        var dir = TempDir(marker);
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
    }

    [Test]
    public async Task Tunit_routes_to_its_in_process_host()
    {
        await Assert.That(TestHostRegistry.Resolve(TempDir("TUnit.Engine.dll"), null)).IsEqualTo("tunit");
    }

    [Test]
    public async Task Tunit_wins_over_an_xunit_core_some_reference_deployed()
    {
        // mutato's own Cli.Tests: TUnit tests, with xunit.v3.core.dll beside them through the Mutato.Cli reference.
        var dir = TempDir("TUnit.Engine.dll", "xunit.v3.core.dll", "Microsoft.Testing.Platform.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("tunit");
    }

    [Test]
    [Arguments("tunit-runner", "tunit")]
    [Arguments("tunit", "tunit")]
    [Arguments("mtp", "mtp")]
    [Arguments("xunit-v2", "xunit-v2")]
    public async Task Old_host_spellings_read_as_their_canonical_name(string given, string canonical)
    {
        await Assert.That(TestHostRegistry.Canonical(given)).IsEqualTo(canonical);
        foreach (var (alias, host) in TestHostRegistry.HostAliases)
        {
            await Assert.That(TestHostRegistry.IsKnown(alias)).IsFalse();
            await Assert.That(TestHostRegistry.IsKnown(host)).IsTrue();
        }
    }

    [Test]
    public async Task An_explicit_mtp_host_still_wins_on_tunit()
    {
        await Assert.That(TestHostRegistry.Resolve(TempDir("TUnit.Engine.dll"), "mtp")).IsEqualTo("mtp");
    }

    [Test]
    public async Task Vstest_adapters_are_the_last_resort()
    {
        var dir = TempDir("NUnit3.TestAdapter.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("vstest");
    }

    /// <summary>An on-disk assembly whose name carries a real version: the NUnit rung reads it.</summary>
    private static void WriteAssembly(string dir, string name, Version version)
    {
        var ab = new System.Reflection.Emit.PersistedAssemblyBuilder(
            new System.Reflection.AssemblyName(name) { Version = version }, typeof(object).Assembly);
        ab.DefineDynamicModule(name);
        ab.Save(Path.Combine(dir, name + ".dll"));
    }

    [Test]
    [Arguments(3, 14, "nunit")]
    [Arguments(4, 6, "nunit")]
    [Arguments(5, 0, "nunit")]
    [Arguments(3, 13, "vstest")] // before NUnit's hashed id filter: the adapter keeps it
    public async Task Nunit_routes_to_its_in_process_host_from_the_floor_up(int major, int minor, string expected)
    {
        var dir = TempDir("NUnit3.TestAdapter.dll");
        WriteAssembly(dir, "nunit.framework", new Version(major, minor, 0, 0));
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo(expected);
    }

    [Test]
    public async Task Nunit_needs_no_adapter_but_shares_none_with_another_framework()
    {
        // The native host reads nunit.framework itself, so an adapterless NUnit suite now has a runner.
        var bare = TempDir();
        WriteAssembly(bare, "nunit.framework", new Version(4, 6, 0, 0));
        await Assert.That(TestHostRegistry.Resolve(bare, null)).IsEqualTo("nunit");

        // Another framework's adapter beside it: the VSTest host runs both, the NUnit host only NUnit's.
        var mixed = TempDir("NUnit3.TestAdapter.dll", "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll");
        WriteAssembly(mixed, "nunit.framework", new Version(4, 6, 0, 0));
        await Assert.That(TestHostRegistry.Resolve(mixed, null)).IsEqualTo("vstest");

        // An unreadable marker is no evidence of a version: the adapter host.
        await Assert.That(TestHostRegistry.Resolve(TempDir("nunit.framework.dll", "NUnit3.TestAdapter.dll"), null))
            .IsEqualTo("vstest");
    }

    [Test]
    public async Task Xunit_v2_routes_to_its_in_process_host_unless_mixed_or_custom_framework()
    {
        var standard = TempDir("xunit.execution.dotnet.dll", "xunit.abstractions.dll",
            "xunit.runner.visualstudio.testadapter.dll");
        await Assert.That(TestHostRegistry.Resolve(standard, null)).IsEqualTo("xunit2");

        // Adapterless xUnit v2 runs directly on xunit.execution.dotnet.dll too.
        var bare = TempDir("xunit.execution.dotnet.dll", "xunit.abstractions.dll");
        await Assert.That(TestHostRegistry.Resolve(bare, null)).IsEqualTo("xunit2");

        // Another framework's adapter beside it: the VSTest host runs both.
        var mixed = TempDir("xunit.execution.dotnet.dll", "xunit.abstractions.dll",
            "xunit.runner.visualstudio.testadapter.dll", "NUnit3.TestAdapter.dll");
        await Assert.That(TestHostRegistry.Resolve(mixed, null)).IsEqualTo("vstest");

        // Custom [assembly: Xunit.TestFramework(...)] referencing an external xunit.core assembly
        // (MemberReference -> TypeReference) falls back to the VSTest adapter.
        var customDir = TempDir("xunit.execution.dotnet.dll", "xunit.abstractions.dll",
            "xunit.runner.visualstudio.testadapter.dll");
        var customDll = Path.Combine(customDir, "Custom.Tests.dll");
        WriteAssemblyWithCustomXunit2Framework(customDir, customDll);
        await Assert.That(AssemblyAttributes.HasXunitV2CustomFramework(customDll)).IsTrue();
        await Assert.That(TestHostRegistry.Resolve(customDir, null, customDll)).IsEqualTo("vstest");
    }

    private static void WriteAssemblyWithCustomXunit2Framework(string dir, string path)
    {
        var corlib = Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var attrDll = Path.Combine(dir, "xunit.core.dll");
        var attrTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("""
            namespace Xunit
            {
                [System.AttributeUsage(System.AttributeTargets.Assembly)]
                public sealed class TestFrameworkAttribute(string typeName, string assemblyName) : System.Attribute;
            }
            """);
        var attrCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "xunit.core",
            [attrTree],
            [corlib],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using (var attrFs = File.Create(attrDll))
        {
            var attrEmit = attrCompilation.Emit(attrFs);
            if (!attrEmit.Success)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, attrEmit.Diagnostics));
            }
        }

        var testTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            """[assembly: Xunit.TestFramework("CustomFw", "CustomAsm")]""");
        var testCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Custom.Tests",
            [testTree],
            [corlib, Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(attrDll)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using var fs = File.Create(path);
        var emit = testCompilation.Emit(fs);
        if (!emit.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
        }
    }

    [Test]
    public async Task A_bare_mtp_deployment_still_routes_to_mtp_so_the_shim_gap_gets_named()
    {
        // No bindable shim, no adapter: mtp anyway, so FrameworkShim.Detect can say what's missing.
        var dir = TempDir("Microsoft.Testing.Platform.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
    }

    [Test]
    public async Task An_explicit_host_wins_over_the_ladder()
    {
        var dir = TempDir("xunit.v3.core.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, "vstest")).IsEqualTo("vstest");
    }

    [Test]
    public async Task Every_documented_host_string_is_known_and_nothing_else()
    {
        foreach (var h in new[]
        {
            "xunit",
            "xunit2",
            "mtp",
            "tunit",
            "nunit",
            "vstest"
        })
        {
            await Assert.That(TestHostRegistry.IsKnown(h)).IsTrue();
        }
        // No silent catch-all to xUnit: a stale --host string must not run the wrong host.
        await Assert.That(TestHostRegistry.IsKnown("nunit2")).IsFalse();
        await Assert.That(TestHostRegistry.IsKnown("xunit-v2")).IsFalse();
        // An unreleased name for the isolated MTP host.
        await Assert.That(TestHostRegistry.IsKnown("mtp-isolated")).IsFalse();
    }

    [Test]
    public async Task Capability_table_matches_what_each_cold_path_implements()
    {
        // xunit: cold worker that bails first-failure + honours MUTANT_STALL_MS.
        var xunit = TestHostRegistry.Info("xunit");
        await Assert.That(xunit.ColdViaWorker).IsTrue();

        // vstest: cold worker too (an empty auto-generated Main makes a bare exec run nothing).
        var vstest = TestHostRegistry.Info("vstest");
        await Assert.That(vstest.ColdViaWorker).IsTrue();
        await Assert.That(vstest.RequiresVsTestAdapters).IsTrue();

        // xunit2: its own cold worker, no VSTest adapter required.
        var xunit2 = TestHostRegistry.Info("xunit2");
        await Assert.That(xunit2.ColdViaWorker).IsTrue();
        await Assert.That(xunit2.RequiresVsTestAdapters).IsFalse();
        await Assert.That(xunit2.UsesMtpPlatform).IsFalse();

        // nunit: its own cold worker.
        var nunit = TestHostRegistry.Info("nunit");
        await Assert.That(nunit.ColdViaWorker).IsTrue();
        await Assert.That(nunit.RequiresVsTestAdapters).IsFalse();
        await Assert.That(nunit.UsesMtpPlatform).IsFalse();

        // The MTP family (including the tunit fallback) is gated on the MTP 2.x floor.
        foreach (var h in new[] { "mtp", "tunit" })
        {
            var info = TestHostRegistry.Info(h);
            await Assert.That(info.UsesMtpPlatform).IsTrue();
            await Assert.That(info.ColdViaWorker).IsFalse();
        }

        await Assert.That(() => TestHostRegistry.Info("garbage")).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Cold_exec_filter_speaks_the_runner_the_exec_actually_enters()
    {
        // xUnit v3 native runner takes -class and REJECTS --filter-class — and it wins even
        // when an mtp shim is also deployed, because a bare exec enters the native runner.
        var xunitDir = TempDir("xunit.v3.core.dll", "xunit.v3.mtp-v2.dll");
        var selection = TestSelection.From("My.Ns.Class", null)!;
        var tests = new TestCandidates(["My.Ns.Class", "My.Ns.Other"], () => []);
        await Assert.That(TestHostRegistry.ColdExecFilterArgs(xunitDir, selection, tests))
            .IsEquivalentTo(new[] { "-class", "My.Ns.Class" });

        var tunitDir = TempDir("TUnit.Engine.dll");
        await Assert.That(TestHostRegistry.ColdExecFilterArgs(tunitDir, selection, tests))
            .IsEquivalentTo(new[] { "--treenode-filter", "/*/*/(Class)/*" });

        // TUnit tests with xUnit beside them through a reference (mutato's own Cli.Tests): the exec enters TUnit,
        // which rejects -class, so TUnit's filter wins as TUnit's host does in Resolve.
        var mixedDir = TempDir("TUnit.Engine.dll", "xunit.v3.core.dll", "xunit.v3.mtp-v1.dll");
        await Assert.That(TestHostRegistry.ColdExecFilterArgs(mixedDir, selection, tests))
            .IsEquivalentTo(new[] { "--treenode-filter", "/*/*/(Class)/*" });

        // Unknown runner: an unrecognized option would exit non-zero and score the mutant
        // Killed spuriously, so nothing is passed — and the run refuses a selection up front.
        var bareDir = TempDir();
        await Assert.That(TestHostRegistry.ColdExecFilterArgs(bareDir, selection, tests)).IsEmpty();
        await Assert.That(TestHostRegistry.ColdExecCanFilter(bareDir)).IsFalse();
        await Assert.That(TestHostRegistry.ColdExecCanFilter(tunitDir)).IsTrue();
    }

    [Test]
    public async Task Cold_exec_filter_too_long_for_a_command_line_is_refused_before_the_run()
    {
        // Half of a large suite selected: listing either half is over the 128 KiB Linux allows one argument, so the
        // exec would fail to start (E2BIG) on every cold mutant. Refused up front instead, where the run checks the
        // selection before its baseline.
        var many = new TestCandidates(
            [.. Enumerable.Range(0, 10_000).Select(i => $"App.Tests.Area{i % 2}.SomeQuiteLongTestClassName{i:D5}")],
            () => []);
        var half = TestSelection.From("App.Tests.Area0.*", null)!;
        var tunitDir = TempDir("TUnit.Engine.dll");
        await Assert.That(() => TestHostRegistry.ColdExecFilterArgs(tunitDir, half, many))
            .Throws<InvalidOperationException>().WithMessageContaining("--test-class App.Tests.Area0.*");

        // xUnit takes a name per argument, but the whole command line has a limit too (ARG_MAX, 1 MiB on macOS with
        // the environment in it).
        var wide = new TestCandidates(
            [.. Enumerable.Range(0, 12_000).Select(i => $"App.Tests.Area{i % 2}.{new string('X', 60)}{i:D5}")],
            () => []);
        var xunitDir = TempDir("xunit.v3.core.dll");
        await Assert.That(() => TestHostRegistry.ColdExecFilterArgs(xunitDir, half, wide))
            .Throws<InvalidOperationException>().WithMessageContaining("--test-class App.Tests.Area0.*");

        // Leaving out one class of the large suite is a short filter, and fine.
        var one = TestSelection.From(null, "App.Tests.Area0.SomeQuiteLongTestClassName00000")!;
        await Assert.That(TestHostRegistry.ColdExecFilterArgs(tunitDir, one, many))
            .IsEquivalentTo(new[] { "--treenode-filter", "/*/*/(*)&(!SomeQuiteLongTestClassName00000)/*" });
    }

    [Test]
    public async Task Mtp_filter_speaks_tunit_when_an_xunit_adapter_came_along()
    {
        var selection = TestSelection.From("My.Ns.Class", null)!;
        var tests = new TestCandidates(["My.Ns.Class", "My.Ns.Other"], () => []);
        var mixedDir = TempDir("TUnit.Engine.dll", "xunit.v3.core.dll", "xunit.v3.mtp-v1.dll");
        await Assert.That(TestHostRegistry.MtpFilterArgs(mixedDir, selection, tests))
            .IsEquivalentTo(new[] { "--treenode-filter", "/*/*/(Class)/*" });

        var xunitDir = TempDir("xunit.v3.core.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.MtpFilterArgs(xunitDir, selection, tests))
            .IsEquivalentTo(selection.XunitMtpClassArgs(tests.Classes));
    }

    [Test]
    public async Task Cold_exec_bails_only_where_the_runner_is_known_to_accept_it()
    {
        // TUnit's own fail-fast, the same option the warm TUnit shim passes. A cold one-shot is
        // scored on its exit code, so stopping at the first failure cannot turn a kill into a
        // survivor — it only stops paying for the rest of the suite.
        var tunitDir = TempDir("TUnit.Engine.dll");
        await Assert.That(TestHostRegistry.ColdExecBailArgs(tunitDir))
            .IsEquivalentTo(new[] { "--fail-fast" });

        // TUnit tests with xUnit beside them through a reference: the exec enters TUnit, as for the filter.
        var mixedDir = TempDir("xunit.v3.core.dll", "TUnit.Engine.dll");
        await Assert.That(TestHostRegistry.ColdExecBailArgs(mixedDir))
            .IsEquivalentTo(new[] { "--fail-fast" });

        // xUnit v3's native console runner's spelling is not verified here — so no option rather than a guess
        // that would exit non-zero and score every cold mutant Killed.
        var xunitDir = TempDir("xunit.v3.core.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.ColdExecBailArgs(xunitDir)).IsEmpty();

        var bareDir = TempDir();
        await Assert.That(TestHostRegistry.ColdExecBailArgs(bareDir)).IsEmpty();
    }

    [Test]
    public async Task A_cold_worker_host_answers_the_bail_question_by_directory_not_by_what_it_launches()
    {
        // The hazard the orchestrator's gate exists for: `--host vstest` is legal whenever an adapter
        // is deployed, and the same directory can also carry TUnit.Engine.dll. This helper answers by
        // directory, so it says "--fail-fast" here — but that run launches our cold WORKER, which
        // never sees exec args. The caller must gate on ColdViaWorker, or the run note advertises a
        // first-failure stop the process cannot perform.
        var dir = TempDir("NUnit3.TestAdapter.dll", "TUnit.Engine.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, "vstest")).IsEqualTo("vstest");
        await Assert.That(TestHostRegistry.Info("vstest").ColdViaWorker).IsTrue();
        await Assert.That(TestHostRegistry.ColdExecBailArgs(dir)).IsNotEmpty();
    }

    [Test]
    public async Task Adapter_files_match_case_insensitively_and_tolerate_a_missing_dir()
    {
        var dir = TempDir("Foo.TestAdapter.dll", "xunit.runner.visualstudio.testadapter.dll", "NotAnAdapter.dll");
        var found = TestHostRegistry.AdapterFiles(dir).Select(Path.GetFileName).ToArray();
        await Assert.That(found.Length).IsEqualTo(2);
        await Assert.That(TestHostRegistry.AdapterFiles(Path.Combine(dir, "does-not-exist"))).IsEmpty();
    }

    [Test]
    [Arguments( // MSTest 2.x: the layout that crashed a worker before READY
        "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll",
        new[]
        {
            "Microsoft.VisualStudio.TestPlatform.MSTestAdapter.PlatformServices.dll",
            "Microsoft.VisualStudio.TestPlatform.MSTestAdapter.PlatformServices.Interface.dll",
            "Microsoft.VisualStudio.TestPlatform.TestFramework.dll",
            "Microsoft.TestPlatform.AdapterUtilities.dll",
        })]
    [Arguments( // MSTest 4.x renamed its assemblies, PlatformServices included
        "MSTest.TestAdapter.dll",
        new[]
        {
            "MSTestAdapter.PlatformServices.dll",
            "MSTest.TestFramework.dll",
            "Microsoft.TestPlatform.AdapterUtilities.dll"
        })]
    public async Task Mstest_platform_services_are_adapter_dependencies_not_adapters(
        string adapter,
        string[] dependencies)
    {
        // A name that merely contains "testadapter" matched PlatformServices too. Loading it ahead of the adapter
        // bound MSTest 2.x's ITestSource to the wrong copy, and the worker died before READY. Only the
        // adapter itself goes on the load list; its dependencies resolve through the adapter's own references.
        var dir = TempDir([.. dependencies, adapter]);
        var found = TestHostRegistry.AdapterFiles(dir).Select(Path.GetFileName).ToArray();
        await Assert.That(string.Join(", ", found)).IsEqualTo(adapter);
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("vstest");
    }

    [Test]
    public async Task Adapter_files_come_back_in_name_order_whatever_the_directory_order()
    {
        // The load order followed directory enumeration, which changes as the build rewrites the output dir, so the
        // same suite loaded its adapters in a different order from run to run.
        string[] sorted =
        [
            "Alpha.TestAdapter.dll",
            "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.dll",
            "MSTest.TestAdapter.dll",
            "NUnit3.TestAdapter.dll",
            "xunit.runner.visualstudio.testadapter.dll",
            "Zeta.TestAdapter.dll",
        ];
        var dir = TempDir([.. sorted.Reverse()]);
        var found = TestHostRegistry.AdapterFiles(dir).Select(Path.GetFileName).ToArray();
        await Assert.That(string.Join(", ", found)).IsEqualTo(string.Join(", ", sorted));
    }
}
