using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Precompiling the suite: which files crossgen2 takes, where crossgen2 and the frameworks come from, and, end to end,
/// that a precompiled output folder still reads as the same build and keeps its images for the next run.
/// </summary>
public class PrecompileTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "precompile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly List<MetadataReference> Framework =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();

    private static string Emit(string dir, string name, string source, OptimizationLevel level,
        EmitOptions? emit = null, IEnumerable<MetadataReference>? references = null)
    {
        var path = Path.Combine(dir, name + ".dll");
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            Framework.Concat(references ?? []),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level,
                deterministic: true));
        EmitResult result;
        using (var stream = File.Create(path))
        {
            result = compilation.Emit(stream, options: emit);
        }
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        }
        return path;
    }

    private const string Lib = "namespace Lib; public static class Ops { public static int Add(int a, int b) => a + b; }";

    [Test]
    public async Task A_debug_build_is_told_apart_from_a_release_build()
    {
        var dir = TempDir();
        await Assert.That(Precompile.Inspect(Emit(dir, "Dbg", Lib, OptimizationLevel.Debug)))
            .IsEqualTo(Precompile.AssemblyCode.Debug);
        await Assert.That(Precompile.Inspect(Emit(dir, "Rel", Lib, OptimizationLevel.Release)))
            .IsEqualTo(Precompile.AssemblyCode.Optimized);
    }

    [Test]
    public async Task Reference_assemblies_satellites_and_non_assemblies_are_left_alone()
    {
        var dir = TempDir();
        // As ProduceReferenceAssembly emits one: metadata only, marked with the attribute.
        var reference = Emit(dir, "Ref", "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] " + Lib,
            OptimizationLevel.Release, new EmitOptions(metadataOnly: true));
        var satellite = Emit(dir, "Sat",
            "[assembly: System.Reflection.AssemblyCulture(\"fr\")] namespace Lib; public class R { }",
            OptimizationLevel.Release);
        var text = Path.Combine(dir, "native.dll");
        await File.WriteAllTextAsync(text, "not a PE file");
        await Assert.That(Precompile.Inspect(reference)).IsEqualTo(Precompile.AssemblyCode.None);
        await Assert.That(Precompile.Inspect(satellite)).IsEqualTo(Precompile.AssemblyCode.None);
        await Assert.That(Precompile.Inspect(text)).IsEqualTo(Precompile.AssemblyCode.None);
    }

    [Test]
    [Arguments(new byte[] { 1, 0, 0x07, 0x01, 0, 0, 0, 0 }, true)] // Default | DisableOptimizations | EnC: Debug
    [Arguments(new byte[] { 1, 0, 0x02, 0, 0, 0, 0, 0 }, false)] // IgnoreSymbolStoreSequencePoints: Release
    [Arguments(new byte[] { 1, 0, 1, 1, 0, 0 }, true)] // (isJITTrackingEnabled, isJITOptimizerDisabled: true)
    [Arguments(new byte[] { 1, 0, 1, 0, 0, 0 }, false)]
    public async Task The_debuggable_attribute_says_whether_optimizations_are_off(byte[] value, bool off) =>
        await Assert.That(Precompile.DisablesOptimizations(value)).IsEqualTo(off);

    [Test]
    public async Task An_assembly_is_compiled_optimized_against_the_folder_and_frameworks_and_a_failing_method_is_skipped()
    {
        var settings = new Precompile.CompileSettings("crossgen2", "linux", "x64", ["/t/*.dll", "/fw/*.dll"]);
        var release = Precompile.Crossgen2Args(settings, "/t/A.dll", "/t/.A.dll.precompiled").ToList();
        await Assert.That(release).Contains("-O");
        await Assert.That(release).Contains("--resilient");
        await Assert.That(release).Contains("-r:/fw/*.dll");
        await Assert.That(release).Contains("--targetos:linux");
    }

    [Test]
    public async Task Crossgen2_targets_follow_the_runtime_identifier()
    {
        await Assert.That(Precompile.TargetOf("win-arm64")).IsEqualTo(("windows", "arm64"));
        await Assert.That(Precompile.TargetOf("osx-x64")).IsEqualTo(("osx", "x64"));
        await Assert.That(Precompile.TargetOf("linux-musl-x64")).IsEqualTo(("linux", "x64"));
        if (OperatingSystem.IsLinux())
        {
            await Assert.That(Precompile.Crossgen2Rid(Architecture.X64, "linux-x64")).IsEqualTo("linux-x64");
            await Assert.That(Precompile.Crossgen2Rid(Architecture.Arm64, "alpine.3.20-arm64"))
                .IsEqualTo("linux-arm64");
            await Assert.That(Precompile.Crossgen2Rid(Architecture.X64, "linux-musl-x64")).IsEqualTo("linux-musl-x64");
            await Assert.That(Precompile.Crossgen2Rid(Architecture.X86, "linux-x86")).IsNull();
        }
    }

    [Test]
    public async Task The_frameworks_come_from_the_runtimeconfig()
    {
        var dir = TempDir();
        var one = Path.Combine(dir, "one.runtimeconfig.json");
        await File.WriteAllTextAsync(one,
            """{ "runtimeOptions": { "tfm": "net10.0", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""");
        var many = Path.Combine(dir, "many.runtimeconfig.json");
        await File.WriteAllTextAsync(many,
            """
            { "runtimeOptions": { "frameworks": [
                { "name": "Microsoft.NETCore.App", "version": "11.0.0-rc.1.26451.104" },
                { "name": "Microsoft.AspNetCore.App", "version": "11.0.0-rc.1.26451.104" } ] } }
            """);
        await Assert.That(Precompile.Frameworks(one)).IsEquivalentTo([("Microsoft.NETCore.App", 10)]);
        await Assert.That(Precompile.Frameworks(many))
            .IsEquivalentTo([("Microsoft.NETCore.App", 11), ("Microsoft.AspNetCore.App", 11)]);
        await Assert.That(Precompile.Frameworks(Path.Combine(dir, "none.runtimeconfig.json"))).IsEmpty();
    }

    [Test]
    [Arguments("""{ "runtimeOptions": null }""")]
    [Arguments("""[ "runtimeOptions" ]""")]
    [Arguments("""{ "runtimeOptions": { "framework": "Microsoft.NETCore.App" } }""")]
    [Arguments("""{ "runtimeOptions": { "frameworks": [ 1, { "name": 2, "version": "10.0.0" } ] } }""")]
    [Arguments("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": 10 } } }""")]
    public async Task A_runtimeconfig_of_another_shape_names_no_framework(string json)
    {
        var file = Path.Combine(TempDir(), "odd.runtimeconfig.json");
        await File.WriteAllTextAsync(file, json);
        await Assert.That(Precompile.Frameworks(file)).IsEmpty();
    }

    [Test]
    [Arguments((ushort)0x8664, Architecture.X64)]
    [Arguments((ushort)(0xAA64 ^ 0x7B79), Architecture.Arm64)]
    [Arguments((ushort)(0x8664 ^ 0x4644), Architecture.X64)]
    [Arguments((ushort)(0xAA64 ^ 0x4644), Architecture.Arm64)]
    [Arguments((ushort)(0x014C ^ 0x7B79), Architecture.X86)]
    public async Task A_readytorun_machine_field_names_its_architecture_on_any_os(ushort machine, Architecture arch) =>
        await Assert.That(Precompile.MachineArchitecture(machine)).IsEqualTo(arch);

    /// <summary>The images are for the runtime the suite loads, read from its CoreLib: here, the one running this
    /// test. A file that isn't a ReadyToRun image names none.</summary>
    [Test]
    public async Task The_target_architecture_is_the_suite_runtimes_own()
    {
        var coreLib = typeof(object).Assembly.Location;
        await Assert.That(Precompile.RuntimeArchitecture(coreLib)).IsEqualTo(RuntimeInformation.ProcessArchitecture);
        var notOne = Path.Combine(TempDir(), "IlOnly.dll");
        File.Copy(typeof(PrecompileTests).Assembly.Location, notOne);
        await Assert.That(Precompile.RuntimeArchitecture(notOne)).IsNull();
    }

    [Test]
    public async Task The_newest_installed_patch_of_the_major_is_used()
    {
        var root = TempDir();
        foreach (var v in new[] { "10.0.9", "10.0.14", "11.0.0", "10.0.15-preview.1", "9.0.19" })
        {
            Directory.CreateDirectory(Path.Combine(root, v));
        }
        await Assert.That(Path.GetFileName(Precompile.NewestInstalled(root, 10))).IsEqualTo("10.0.14");
        await Assert.That(Precompile.NewestInstalled(root, 8)).IsNull();
    }

    [Test]
    public async Task Crossgen2_is_found_by_major_version_in_the_packages_folder()
    {
        var packages = TempDir();
        var exe = OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2";
        foreach (var v in new[] { "10.0.14", "10.0.15", "11.0.0" })
        {
            var tools = Path.Combine(packages, "microsoft.netcore.app.crossgen2.linux-x64", v, "tools");
            Directory.CreateDirectory(tools);
            await File.WriteAllTextAsync(Path.Combine(tools, exe), "");
        }
        var found = Precompile.Crossgen2Pack.InPackagesFolder(packages, "linux-x64", 10);
        await Assert.That(
            found).IsEqualTo(Path.Combine(packages, "microsoft.netcore.app.crossgen2.linux-x64", "10.0.15",
            "tools", exe));
        await Assert.That(Precompile.Crossgen2Pack.InPackagesFolder(packages, "linux-x64", 9)).IsNull();
        await Assert.That(Precompile.Crossgen2Pack.InPackagesFolder(packages, "osx-arm64", 10)).IsNull();
    }

    [Test]
    public async Task The_download_is_a_package_download_of_the_runtimes_own_version_outside_the_repos_build_files()
    {
        var project = Precompile.Crossgen2Pack.FetchProject("linux-x64", "10.0.14", 10);
        await Assert.That(project).Contains("<TargetFramework>net10.0</TargetFramework>");
        await Assert.That(project)
            .Contains("""<PackageDownload Include="Microsoft.NETCore.App.Crossgen2.linux-x64" Version="[10.0.14]" />""");
        var args = Precompile.Crossgen2Pack.RestoreArgs("/x/crossgen2-fetch.csproj");
        await Assert.That(args).Contains("-p:ImportDirectoryBuildProps=false");
        await Assert.That(args).Contains("-p:ImportDirectoryPackagesProps=false");
        await Assert.That(args).Contains("-p:ManagePackageVersionsCentrally=false");
    }

    /// <summary>
    /// End to end, with the real crossgen2 (found in the NuGet packages folder, or downloaded the way a first run
    /// would): a Release suite, a Release package and a Debug library. The first run compiles the two Release
    /// assemblies and leaves the Debug one to the JIT; a rebuild that changes nothing takes both from the cache; one
    /// that changes the suite compiles only the suite. The suite's test code reads the same to the run history
    /// afterwards, and every replaced file is dated older than its build, so the next build copies the IL back.
    /// </summary>
    [Test]
    public async Task Release_assemblies_are_precompiled_in_place_and_come_from_the_cache_until_they_change()
    {
        var dir = TempDir();
        var cacheRoot = Path.Combine(dir, "cache");
        var output = Path.Combine(dir, "bin");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        const string tests =
            "namespace Suite; public class OpsTests { public void Adds() { if (Lib.Ops.Add(2, 3) != 5) throw new System.Exception(); } }";

        string Build(string suiteSource)
        {
            var pkg = Emit(output, "Pkg", Lib, OptimizationLevel.Release);
            Emit(output, "DebugLib", "namespace D; public static class Help { public static int One() => 1; }",
                OptimizationLevel.Debug);
            return Emit(output, "Suite.Tests", suiteSource, OptimizationLevel.Release,
                references: [MetadataReference.CreateFromFile(pkg)]);
        }

        var suite = Build(tests);
        var package = Path.Combine(output, "Pkg.dll");
        var debugLib = Path.Combine(output, "DebugLib.dll");
        var major = Environment.Version.Major;
        await File.WriteAllTextAsync(Path.Combine(output, "Suite.Tests.runtimeconfig.json"),
            $$"""{ "runtimeOptions": { "tfm": "net{{major}}.0", "framework": { "name": "Microsoft.NETCore.App", "version": "{{major}}.0.0" } } }""");
        var testCodeBefore = TestCodeFingerprint.TryOpen(suite, null, TextWriter.Null)!.Of("OpsTests.Adds");

        var first = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System);
        if (first.Off is { } why && why.Contains("NU1301", StringComparison.Ordinal))
        {
            // No crossgen2 here and no package source reachable (offline). Any other download failure fails the
            // test below: a broken restore project must not pass as an offline machine.
            Skip.Test($"crossgen2 can't be had here: {why}");
        }
        await Assert.That(first.Off).IsNull();
        await Assert.That(first.Compiled).IsEqualTo(2);
        await Assert.That(first.Debug).IsEqualTo(1);
        await Assert.That(first.Failed).IsEqualTo(0);
        await Assert.That(Precompile.Inspect(suite)).IsEqualTo(Precompile.AssemblyCode.Native);
        await Assert.That(Precompile.Inspect(package)).IsEqualTo(Precompile.AssemblyCode.Native);
        await Assert.That(Precompile.Inspect(debugLib)).IsEqualTo(Precompile.AssemblyCode.Debug);
        await Assert.That(File.GetLastWriteTimeUtc(suite)).IsEqualTo(Precompile.ReplacedStamp);
        await Assert.That(File.GetLastWriteTimeUtc(package)).IsEqualTo(Precompile.ReplacedStamp);
        await Assert.That(File.GetLastWriteTimeUtc(debugLib)).IsNotEqualTo(Precompile.ReplacedStamp);
        await Assert.That(TestCodeFingerprint.TryOpen(suite, null, TextWriter.Null)!.Of("OpsTests.Adds"))
            .IsEqualTo(testCodeBefore);

        // The next build copies the same IL back: both images come from the cache.
        Build(tests);
        var second = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System);
        await Assert.That(second.FromCache).IsEqualTo(2);
        await Assert.That(second.Compiled).IsEqualTo(0);
        await Assert.That(second.Assemblies).IsEqualTo(2);

        // A build that changes the suite: only the suite is compiled again.
        Build(tests + " public class More { }");
        var third = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System);
        await Assert.That(third.FromCache).IsEqualTo(1);
        await Assert.That(third.Compiled).IsEqualTo(1);
    }

    [Test]
    public async Task Cold_cache_payoff_gate_skips_small_and_baseline_only_runs_and_keeps_warm_incremental_compiles()
    {
        // Cold cache on a small suite doesn't pay back compiling many assemblies or downloading crossgen2.
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(7, 0, false), fromCache: 0, toCompile: 15,
            needsFetch: true)).IsFalse();
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(50, 0, false), fromCache: 0, toCompile: 18,
            needsFetch: false)).IsFalse();

        // A larger suite, or one with enough cold mutants that each spawn a full-suite process, pays back.
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(300, 0, false), fromCache: 0, toCompile: 20,
            needsFetch: true)).IsTrue();
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(20, 5, false), fromCache: 0, toCompile: 15,
            needsFetch: true)).IsTrue();

        // A huge uncached closure scales the required mutant count so a small scoped run isn't slowed down.
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(120, 0, false), fromCache: 0, toCompile: 80,
            needsFetch: false)).IsFalse();
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(400, 0, false), fromCache: 0, toCompile: 80,
            needsFetch: false)).IsTrue();

        // --baseline-only never cold-compiles (it runs one process, though cached images are still installed).
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(1000, 10, true), fromCache: 0, toCompile: 10,
            needsFetch: false)).IsFalse();
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(1000, 10, true), fromCache: 15, toCompile: 1,
            needsFetch: false)).IsFalse();

        // Warm cache: when most assemblies came from the cache, compiling the few that changed stays on.
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(10, 0, false), fromCache: 14, toCompile: 1,
            needsFetch: false)).IsTrue();
        await Assert.That(Precompile.ShouldCompile(new PrecompileWork(10, 0, false), fromCache: 14, toCompile: 0,
            needsFetch: false)).IsFalse();
    }

    [Test]
    public async Task Tooling_filter_excludes_unused_runner_coverage_and_logger_subgraphs_for_the_active_host()
    {
        static Precompile.ScannedAssembly Asm(string name, params string[] refs) =>
            new($"/bin/{name}.dll", name, Precompile.AssemblyCode.Optimized, refs);

        var scanned = new[]
        {
            // MTP-generated entry point references MTP, CodeCoverage and TestLogger alongside real test deps.
            Asm("Suite.Tests", "Target", "xunit.v3.core", "Shouldly", "Microsoft.Testing.Platform",
                "Microsoft.Testing.Extensions.CodeCoverage", "Microsoft.Testing.Extensions.Telemetry",
                "GitHubActionsTestLogger"),
            Asm("Target"),
            Asm("Shouldly"),
            Asm("xunit.v3.core", "xunit.v3.common"),
            Asm("xunit.v3.common"),
            Asm("xunit.v3.runner.common", "xunit.v3.common"),
            Asm("xunit.v3.mtp-v2", "Microsoft.Testing.Platform", "xunit.v3.runner.common"),
            Asm("Microsoft.Testing.Platform", "Microsoft.Extensions.DependencyModel"),
            Asm("Microsoft.Extensions.DependencyModel"),
            Asm(
                "Microsoft.Testing.Extensions.CodeCoverage",
                "Microsoft.Testing.Platform",
                "Microsoft.CodeCoverage.Core"),
            Asm("Microsoft.CodeCoverage.Core", "Mono.Cecil", "Microsoft.DiaSymReader"),
            Asm("Mono.Cecil"),
            Asm("Mono.Cecil.Mdb", "Mono.Cecil"),
            Asm("Microsoft.DiaSymReader"),
            Asm("Microsoft.Testing.Extensions.Telemetry", "Microsoft.ApplicationInsights"),
            Asm("Microsoft.ApplicationInsights"),
            Asm("GitHubActionsTestLogger"),
            // Dynamically-loaded plugins stay kept even when they reference an assembly pulled in by tooling.
            Asm("UserPlugin"),
            Asm("CecilUserPlugin", "Mono.Cecil"),
        };

        var excludedXunit = Precompile.ToolingOnlyAssemblies("/bin/Suite.Tests.dll", "xunit", scanned);
        await Assert.That(excludedXunit).Contains("Microsoft.Testing.Platform");
        await Assert.That(excludedXunit).Contains("xunit.v3.mtp-v2");
        await Assert.That(excludedXunit).Contains("Microsoft.Extensions.DependencyModel");
        await Assert.That(excludedXunit).Contains("Microsoft.CodeCoverage.Core");
        await Assert.That(excludedXunit).Contains("Mono.Cecil");
        await Assert.That(excludedXunit).Contains("Mono.Cecil.Mdb");
        await Assert.That(excludedXunit).Contains("Microsoft.DiaSymReader");
        await Assert.That(excludedXunit).Contains("Microsoft.ApplicationInsights");
        await Assert.That(excludedXunit).Contains("GitHubActionsTestLogger");
        await Assert.That(excludedXunit).DoesNotContain("Suite.Tests");
        await Assert.That(excludedXunit).DoesNotContain("Target");
        await Assert.That(excludedXunit).DoesNotContain("Shouldly");
        await Assert.That(excludedXunit).DoesNotContain("xunit.v3.core");
        await Assert.That(excludedXunit).DoesNotContain("xunit.v3.runner.common");
        await Assert.That(excludedXunit).DoesNotContain("UserPlugin");
        await Assert.That(excludedXunit).DoesNotContain("CecilUserPlugin");

        // Under MTP host, MTP and its adapter stay in, while code coverage and loggers still drop out.
        var excludedMtp = Precompile.ToolingOnlyAssemblies("/bin/Suite.Tests.dll", "mtp", scanned);
        await Assert.That(excludedMtp).DoesNotContain("Microsoft.Testing.Platform");
        await Assert.That(excludedMtp).DoesNotContain("xunit.v3.mtp-v2");
        await Assert.That(excludedMtp).DoesNotContain("Microsoft.Extensions.DependencyModel");
        await Assert.That(excludedMtp).Contains("Microsoft.CodeCoverage.Core");
        await Assert.That(excludedMtp).Contains("Mono.Cecil");
        await Assert.That(excludedMtp).Contains("GitHubActionsTestLogger");
    }

    [Test]
    public async Task Tooling_filter_keeps_a_library_the_tests_or_target_directly_reference()
    {
        static Precompile.ScannedAssembly Asm(string name, params string[] refs) =>
            new($"/bin/{name}.dll", name, Precompile.AssemblyCode.Optimized, refs);

        var scanned = new[]
        {
            Asm("Suite.Tests", "Target", "Microsoft.Testing.Extensions.CodeCoverage"),
            Asm("Target", "Mono.Cecil"),
            Asm("Microsoft.Testing.Extensions.CodeCoverage", "Microsoft.CodeCoverage.Core"),
            Asm("Microsoft.CodeCoverage.Core", "Mono.Cecil"),
            Asm("Mono.Cecil"),
        };

        var excluded = Precompile.ToolingOnlyAssemblies("/bin/Suite.Tests.dll", "xunit", scanned);
        await Assert.That(excluded).Contains("Microsoft.Testing.Extensions.CodeCoverage");
        await Assert.That(excluded).Contains("Microsoft.CodeCoverage.Core");
        await Assert.That(excluded).DoesNotContain("Mono.Cecil");
    }

    [Test]
    public async Task Tooling_filter_keeps_mstest_and_vstest_adapters_for_those_hosts()
    {
        static Precompile.ScannedAssembly Asm(string name, params string[] refs) =>
            new($"/bin/{name}.dll", name, Precompile.AssemblyCode.Optimized, refs);

        var scanned = new[]
        {
            Asm("Suite.Tests", "Target", "Microsoft.Testing.Platform", "MSTest.TestAdapter",
                "Microsoft.Testing.Extensions.CodeCoverage"),
            Asm("Target"),
            Asm("Microsoft.Testing.Platform"),
            Asm("MSTest.TestAdapter", "MSTestAdapter.PlatformServices"),
            Asm("MSTestAdapter.PlatformServices"),
            Asm("Microsoft.Testing.Extensions.CodeCoverage", "Microsoft.CodeCoverage.Core"),
            Asm("Microsoft.CodeCoverage.Core"),
        };

        var excludedMstest = Precompile.ToolingOnlyAssemblies("/bin/Suite.Tests.dll", "mstest", scanned);
        await Assert.That(excludedMstest).DoesNotContain("Microsoft.Testing.Platform");
        await Assert.That(excludedMstest).DoesNotContain("MSTest.TestAdapter");
        await Assert.That(excludedMstest).DoesNotContain("MSTestAdapter.PlatformServices");
        await Assert.That(excludedMstest).Contains("Microsoft.CodeCoverage.Core");

        var excludedVstest = Precompile.ToolingOnlyAssemblies("/bin/Suite.Tests.dll", "vstest", scanned);
        await Assert.That(excludedVstest).DoesNotContain("MSTest.TestAdapter");
        await Assert.That(excludedVstest).DoesNotContain("MSTestAdapter.PlatformServices");
        await Assert.That(excludedVstest).Contains("Microsoft.Testing.Platform");
        await Assert.That(excludedVstest).Contains("Microsoft.CodeCoverage.Core");
    }

    [Test]
    public async Task Scan_folder_keeps_a_dynamically_loaded_plugin_referencing_a_tooling_dependency_and_excludes_tooling_companions()
    {
        var dir = TempDir();
        try
        {
            var cecil = Emit(dir, "Mono.Cecil",
                "namespace Mono.Cecil; public static class Reader { public static int Read() => 1; }",
                OptimizationLevel.Release);
            var cecilRef = MetadataReference.CreateFromFile(cecil);
            Emit(dir, "Mono.Cecil.Mdb",
                "namespace Mono.Cecil.Mdb; public static class Mdb { public static int Load() => Mono.Cecil.Reader.Read(); }",
                OptimizationLevel.Release, references: [cecilRef]);
            var covCore = Emit(dir, "Microsoft.CodeCoverage.Core",
                "namespace Microsoft.CodeCoverage.Core; public static class Cov { public static int Run() => Mono.Cecil.Reader.Read(); }",
                OptimizationLevel.Release, references: [cecilRef]);
            var plugin = Emit(dir, "UserPlugin",
                "namespace UserPlugin; public static class Plugin { public static int Go() => Mono.Cecil.Reader.Read(); }",
                OptimizationLevel.Release, references: [cecilRef]);
            var suite = Emit(dir, "Suite.Tests",
                "namespace Suite; public class Tests { public int Call() => Microsoft.CodeCoverage.Core.Cov.Run(); }",
                OptimizationLevel.Release, references: [MetadataReference.CreateFromFile(covCore)]);

            var scan = Precompile.ScanFolder(suite, host: "xunit");
            var kept = scan.Optimized.Select(Path.GetFileNameWithoutExtension).ToList();
            await Assert.That(kept).Contains("Suite.Tests");
            await Assert.That(kept).Contains("UserPlugin");
            await Assert.That(kept).DoesNotContain("Microsoft.CodeCoverage.Core");
            await Assert.That(kept).DoesNotContain("Mono.Cecil");
            await Assert.That(kept).DoesNotContain("Mono.Cecil.Mdb");
            await Assert.That(scan.SkippedTooling).IsEqualTo(3);
            await Assert.That(File.Exists(plugin)).IsTrue();
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Test]
    public async Task Cold_cache_gate_skips_compiling_small_runs_and_still_installs_cached_images_before_baseline()
    {
        var dir = TempDir();
        try
        {
            var cacheRoot = Path.Combine(dir, "cache");
            var output = Path.Combine(dir, "bin");
            Directory.CreateDirectory(output);
            var major = Environment.Version.Major;
            await File.WriteAllTextAsync(Path.Combine(output, "Suite.Tests.runtimeconfig.json"),
                $$"""{ "runtimeOptions": { "tfm": "net{{major}}.0", "framework": { "name": "Microsoft.NETCore.App", "version": "{{major}}.0.0" } } }""");

            string Build()
            {
                var pkg = Emit(output, "Pkg", Lib, OptimizationLevel.Release);
                return Emit(output, "Suite.Tests",
                    "namespace Suite; public class OpsTests { public int Go() => Lib.Ops.Add(1, 2); }",
                    OptimizationLevel.Release,
                    references: [MetadataReference.CreateFromFile(pkg)]);
            }

            var suite = Build();
            var pkg = Path.Combine(output, "Pkg.dll");
            var smallWork = new PrecompileWork(Mutants: 7, ColdMutants: 0, BaselineOnly: false);
            var largeWork = new PrecompileWork(Mutants: 300, ColdMutants: 0, BaselineOnly: false);

            // Cold cache + small suite: gated off, leaving IL untouched.
            var skipped = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System,
                host: "xunit", work: smallWork);
            await Assert.That(skipped.Off).IsNotNull();
            await Assert.That(skipped.Compiled).IsEqualTo(0);
            await Assert.That(Precompile.Inspect(suite)).IsEqualTo(Precompile.AssemblyCode.Optimized);
            await Assert.That(Precompile.Inspect(pkg)).IsEqualTo(Precompile.AssemblyCode.Optimized);

            // Large suite populates the cache and installs images in place before returning (so the baseline runs on
            // the exact images used to score mutants).
            var compiled = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System,
                host: "xunit", work: largeWork);
            if (compiled.Off is { } why && why.Contains("NU1301", StringComparison.Ordinal))
            {
                Skip.Test($"crossgen2 can't be had here: {why}");
            }
            await Assert.That(compiled.Off).IsNull();
            await Assert.That(compiled.Compiled).IsEqualTo(2);
            await Assert.That(Precompile.Inspect(suite)).IsEqualTo(Precompile.AssemblyCode.Native);
            await Assert.That(Precompile.Inspect(pkg)).IsEqualTo(Precompile.AssemblyCode.Native);
            await Assert.That(File.GetLastWriteTimeUtc(suite)).IsEqualTo(Precompile.ReplacedStamp);

            // Rebuild IL, then run the small suite again: cached images are installed even though cold compile was gated.
            Build();
            var warmSmall = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot, TimeProvider.System,
                host: "xunit", work: smallWork);
            await Assert.That(warmSmall.Off).IsNull();
            await Assert.That(warmSmall.FromCache).IsEqualTo(2);
            await Assert.That(warmSmall.Compiled).IsEqualTo(0);
            await Assert.That(Precompile.Inspect(suite)).IsEqualTo(Precompile.AssemblyCode.Native);
            await Assert.That(Precompile.Inspect(pkg)).IsEqualTo(Precompile.AssemblyCode.Native);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
