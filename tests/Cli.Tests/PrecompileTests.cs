using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Precompiling the suite: which files crossgen2 takes and at which optimization level, where crossgen2 and the
/// frameworks come from, and, end to end, that a precompiled output folder still reads as the same build and keeps
/// its package images for the next run.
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
    public async Task A_debug_build_is_compiled_without_optimizations_and_a_release_build_with_them()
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
    public async Task Each_assembly_keeps_its_own_optimization_level_and_a_failing_method_is_skipped()
    {
        var settings = new Precompile.CompileSettings("crossgen2", "linux", "x64", ["/t/*.dll", "/fw/*.dll"]);
        var debug = Precompile.Crossgen2Args(settings, "/t/A.dll", "/t/.A.dll.precompiled", optimize: false).ToList();
        var release = Precompile.Crossgen2Args(settings, "/t/A.dll", "/t/.A.dll.precompiled", optimize: true).ToList();
        await Assert.That(debug).Contains("--Od");
        await Assert.That(debug).DoesNotContain("-O");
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
    public async Task Only_package_assemblies_are_cached()
    {
        var dir = TempDir();
        var deps = Path.Combine(dir, "Suite.deps.json");
        await File.WriteAllTextAsync(deps,
            """
            {
              "targets": { ".NETCoreApp,Version=v10.0": {
                "Suite/1.0.0": { "runtime": { "Suite.dll": {} } },
                "Lib/1.0.0": { "runtime": { "Lib.dll": {} } },
                "xunit.v3.core/3.0.0": { "runtime": { "lib/net8.0/xunit.v3.core.dll": {} } },
                "NoRuntime/1.0.0": { }
              } },
              "libraries": {
                "Suite/1.0.0": { "type": "project" },
                "Lib/1.0.0": { "type": "project" },
                "xunit.v3.core/3.0.0": { "type": "package" },
                "NoRuntime/1.0.0": { "type": "package" }
              }
            }
            """);
        await Assert.That(Precompile.PackageFiles(deps)).IsEquivalentTo(["xunit.v3.core.dll"]);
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
    /// would): a Debug suite and a Release "package" beside it. The first run compiles both and caches the package;
    /// the next takes the package from the cache. The suite's test code reads the same to the run history afterwards,
    /// and every replaced file keeps its timestamp.
    /// </summary>
    [Test]
    public async Task A_suite_is_precompiled_in_place_and_its_packages_come_from_the_cache_next_time()
    {
        var dir = TempDir();
        var cacheRoot = Path.Combine(dir, "cache");
        var output = Path.Combine(dir, "bin");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        var package = Emit(output, "Pkg", Lib, OptimizationLevel.Release);
        var suite = Emit(output, "Suite.Tests",
            "namespace Suite; public class OpsTests { public void Adds() { if (Lib.Ops.Add(2, 3) != 5) throw new System.Exception(); } }",
            OptimizationLevel.Debug, references: [MetadataReference.CreateFromFile(package)]);
        var major = Environment.Version.Major;
        await File.WriteAllTextAsync(Path.Combine(output, "Suite.Tests.runtimeconfig.json"),
            $$"""{ "runtimeOptions": { "tfm": "net{{major}}.0", "framework": { "name": "Microsoft.NETCore.App", "version": "{{major}}.0.0" } } }""");
        await File.WriteAllTextAsync(Path.Combine(output, "Suite.Tests.deps.json"),
            """
            { "targets": { "x": { "Suite.Tests/1.0.0": { "runtime": { "Suite.Tests.dll": {} } },
                                  "Pkg/1.0.0": { "runtime": { "lib/net10.0/Pkg.dll": {} } } } },
              "libraries": { "Suite.Tests/1.0.0": { "type": "project" }, "Pkg/1.0.0": { "type": "package" } } }
            """);
        var testCodeBefore = TestCodeFingerprint.TryOpen(suite, null, TextWriter.Null)!.Of("OpsTests.Adds");
        var stampBefore = File.GetLastWriteTimeUtc(suite);

        var first = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot);
        if (first.Off is { } why && why.StartsWith("crossgen2 couldn't be downloaded", StringComparison.Ordinal))
        {
            // No crossgen2 here and no way to download one (offline): nothing more this test can show.
            return;
        }
        await Assert.That(first.Off).IsNull();
        await Assert.That(first.Compiled).IsEqualTo(2);
        await Assert.That(first.Failed).IsEqualTo(0);
        await Assert.That(Precompile.Inspect(suite)).IsEqualTo(Precompile.AssemblyCode.Native);
        await Assert.That(Precompile.Inspect(package)).IsEqualTo(Precompile.AssemblyCode.Native);
        await Assert.That(File.GetLastWriteTimeUtc(suite)).IsEqualTo(stampBefore);
        await Assert.That(TestCodeFingerprint.TryOpen(suite, null, TextWriter.Null)!.Of("OpsTests.Adds"))
            .IsEqualTo(testCodeBefore);

        // The next build copies the IL back; the package then comes from the cache, the suite is compiled again.
        Emit(output, "Pkg", Lib, OptimizationLevel.Release);
        Emit(output, "Suite.Tests",
            "namespace Suite; public class OpsTests { public void Adds() { if (Lib.Ops.Add(2, 3) != 5) throw new System.Exception(); } }",
            OptimizationLevel.Debug, references: [MetadataReference.CreateFromFile(package)]);
        var second = Precompile.Run(suite, Path.Combine(dir, "fetch"), cacheRoot);
        await Assert.That(second.FromCache).IsEqualTo(1);
        await Assert.That(second.Compiled).IsEqualTo(1);
        await Assert.That(second.Assemblies).IsEqualTo(2);
    }
}
