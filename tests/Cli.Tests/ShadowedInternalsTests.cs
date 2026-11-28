using System.Reflection;
using System.Reflection.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>#565 — the in-process xUnit v3 host runs the suite in the worker's default load context, where
/// mutato's own copy of an assembly wins the bind whatever version the suite ships. A suite assembly built
/// against ANOTHER version of it that reaches into its internals then calls methods that are not there (Pidgin's
/// DocTest: Roslyn 4.12's Scripting calling <c>MetadataReference.CreateFromAssemblyInternal</c> on mutato's
/// Roslyn 5). These suites run on the isolated MTP host, where the suite's own copy wins.</summary>
public class ShadowedInternalsTests : IDisposable
{
    private const string Core = "Microsoft.CodeAnalysis";
    private const string Consumer = "Microsoft.CodeAnalysis.Scripting";
    private static readonly Version Suites = new(4, 12, 0, 0);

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

    /// <summary>The Roslyn mutato itself deploys: the assembly whose copy wins in the worker's default context.</summary>
    private static Version Ours =>
        AssemblyName.GetAssemblyName(
            Path.Combine(Path.GetDirectoryName(typeof(TestHostRegistry).Assembly.Location)!, Core + ".dll")).Version!;

    [Test]
    public async Task A_suite_reaching_into_another_versions_internals_runs_on_the_isolated_mtp_host()
    {
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(2, 0, 2));

        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
        var split = TestHostRegistry.ShadowedInternals(dir);
        await Assert.That(split).IsNotNull();
        await Assert.That(split!.Consumer).IsEqualTo(Consumer);
        await Assert.That(split.Shadowed).IsEqualTo(Core);
        await Assert.That(split.Wants).IsEqualTo(Suites);
        await Assert.That(split.Gets).IsEqualTo(Ours);
    }

    [Test]
    public async Task The_gate_says_why_the_suite_left_the_xunit_host()
    {
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(2, 0, 2));

        var (host, said) = Gate(dir, null);

        await Assert.That(host).IsEqualTo("mtp");
        await Assert.That(said).Contains("host: mtp");
        await Assert.That(said).Contains(Consumer);
        await Assert.That(said).Contains($"{Core} {Suites}");
        await Assert.That(said).Contains("binds mutato's own");
        // No internal issue number in what the user reads.
        await Assert.That(said).DoesNotContain("#");
    }

    [Test]
    public async Task The_same_version_as_mutatos_stays_on_the_xunit_host()
    {
        var dir = Suite(Ours, grantsInternals: true, mtp: new Version(2, 0, 2));

        await Assert.That(TestHostRegistry.ShadowedInternals(dir)).IsNull();
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task Public_use_of_another_version_stays_on_the_xunit_host()
    {
        // Only internals are version-locked; a public API rolls forward onto mutato's newer copy.
        var dir = Suite(Suites, grantsInternals: false, mtp: new Version(2, 0, 2));

        await Assert.That(TestHostRegistry.ShadowedInternals(dir)).IsNull();
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task Without_an_mtp_2_adapter_the_suite_stays_on_the_xunit_host_and_the_gate_warns()
    {
        // The MTP host refuses MTP 1.x (HostGate's floor), so moving there would trade a red baseline for a
        // refusal; stay put and say what will break, and what would fix it.
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(1, 9, 1));

        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
        var (host, said) = Gate(dir, null);
        await Assert.That(host).IsEqualTo("xunit");
        await Assert.That(said).Contains(Consumer);
        await Assert.That(said).Contains("xunit.v3.mtp-v2");
    }

    [Test]
    public async Task An_explicit_host_xunit_is_kept_with_a_warning()
    {
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(2, 0, 2));

        var (host, said) = Gate(dir, "xunit");

        await Assert.That(host).IsEqualTo("xunit");
        await Assert.That(said).Contains(Consumer);
        await Assert.That(said).Contains("--host mtp");
    }

    [Test]
    public async Task An_mtp_v1_adapter_stays_on_the_xunit_host_even_beside_mtp_2()
    {
        // The v1 adapter is built against MTP 1.x, and registering it under 2.x fails at worker start.
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(2, 0, 2), adapter: "xunit.v3.mtp-v1.dll");

        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
        var (_, said) = Gate(dir, null);
        await Assert.That(said).Contains("xunit.v3.mtp-v2");
    }

    [Test]
    public async Task An_explicit_host_xunit_the_mtp_host_cannot_take_gets_the_adapter_fix()
    {
        // Dropping --host would land on xunit again, and --host mtp on the MTP 1.x refusal.
        var dir = Suite(Suites, grantsInternals: true, mtp: new Version(1, 9, 1));

        var (host, said) = Gate(dir, "xunit");

        await Assert.That(host).IsEqualTo("xunit");
        await Assert.That(said).Contains("xunit.v3.mtp-v2");
        await Assert.That(said).DoesNotContain("--host mtp");
    }

    /// <summary>A 3.x xUnit v3 suite (the host's own pin) with an mtp-v2 adapter on MTP <paramref name="mtp"/>, and
    /// a fake Roslyn pair: <see cref="Core"/> at <paramref name="core"/>, and <see cref="Consumer"/> compiled against
    /// it, calling an internal member when <paramref name="grantsInternals"/> and a public one otherwise.</summary>
    private string Suite(Version core, bool grantsInternals, Version mtp, string adapter = "xunit.v3.mtp-v2.dll")
    {
        var dir = Directory.CreateTempSubdirectory("shadowed-internals-").FullName;
        _dirs.Add(dir);
        Stub(dir, "xunit.v3.core", TestHostRegistry.HostXunitV3Core!);
        Stub(dir, "Microsoft.Testing.Platform", mtp);
        File.WriteAllBytes(Path.Combine(dir, adapter), []);
        File.WriteAllBytes(Path.Combine(dir, "Suite.Tests.dll"), []);

        var ivt = grantsInternals
            ? $"[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"{Consumer}\")]"
            : "";
        var corePath = Compile(dir, Core, $$"""
            [assembly: System.Reflection.AssemblyVersion("{{core}}")]
            {{ivt}}
            namespace Microsoft.CodeAnalysis
            {
                public static class MetadataReference
                {
                    public static int Create() => 1;
                    internal static int CreateFromAssemblyInternal() => 2;
                }
            }
            """);
        Compile(dir, Consumer, $$"""
            [assembly: System.Reflection.AssemblyVersion("{{core}}")]
            namespace Microsoft.CodeAnalysis.Scripting
            {
                public static class Script
                {
                    public static int Run() => Microsoft.CodeAnalysis.MetadataReference.{{(grantsInternals ? "CreateFromAssemblyInternal" : "Create")}}();
                }
            }
            """, MetadataReference.CreateFromFile(corePath));
        return dir;
    }

    private static string Compile(string dir, string name, string source, params MetadataReference[] extra)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal)
                || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Concat(extra);
        var path = Path.Combine(dir, name + ".dll");
        var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        }
        return path;
    }

    private static void Stub(string dir, string name, Version version)
    {
        var assembly = new PersistedAssemblyBuilder(
            new AssemblyName(name) { Version = version },
            typeof(object).Assembly);
        assembly.DefineDynamicModule(name);
        assembly.Save(Path.Combine(dir, name + ".dll"));
    }

    /// <summary>The gate's verdict with everything it printed on either stream (TUnit captures both per test).</summary>
    private static (string? Host, string Said) Gate(string dir, string? host)
    {
        var verdict = HostGate.Evaluate(dir, host);
        return (verdict, TestContext.Current!.GetStandardOutput() + TestContext.Current!.GetErrorOutput());
    }
}
