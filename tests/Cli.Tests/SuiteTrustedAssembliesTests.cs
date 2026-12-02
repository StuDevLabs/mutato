using System.Runtime.InteropServices;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The TRUSTED_PLATFORM_ASSEMBLIES list the worker hands the suite (#766): the framework entries of the worker's own
/// list plus the suite's deps closure, never mutato's own assemblies. End to end in
/// <c>Engine.Tests/WorkerTpaTests</c>; here, the list built for this very test assembly.
/// </summary>
public class SuiteTrustedAssembliesTests
{
    private static readonly string Self = typeof(SuiteTrustedAssembliesTests).Assembly.Location;
    private static readonly string Ours = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;

    private static string[] Build(string workerTpa) =>
        SuiteTrustedAssemblies.Build(Self, workerTpa, RuntimeEnvironment.GetRuntimeDirectory())!
            .Split(Path.PathSeparator);

    [Test]
    public async Task Keeps_the_framework_drops_the_workers_own_and_adds_the_suite()
    {
        var mutatoOwn = Path.Combine(Path.GetTempPath(), "elsewhere", "Mutato.Elsewhere.dll");
        var list = Build(Ours + Path.PathSeparator + mutatoOwn);

        await Assert.That(list).Contains(typeof(object).Assembly.Location);
        await Assert.That(list).Contains(Self);
        // A package from the suite's closure, resolved beside the tests.
        await Assert.That(list).Contains(Path.Combine(AppContext.BaseDirectory, "Microsoft.CodeAnalysis.CSharp.dll"));
        await Assert.That(list).DoesNotContain(mutatoOwn);
    }

    [Test]
    public async Task Names_each_assembly_once()
    {
        var names = Build(Ours).Select(Path.GetFileNameWithoutExtension).ToList();

        await Assert.That(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()).IsEqualTo(names.Count);
    }

    [Test]
    public async Task Without_a_deps_json_takes_every_dll_beside_the_tests()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "suite-tpa", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tests = Path.Combine(dir, "Suite.Tests.dll");
            File.Copy(Self, tests);
            var other = Path.GetFileName(typeof(Assert).Assembly.Location);
            File.Copy(typeof(Assert).Assembly.Location, Path.Combine(dir, other));

            var list = SuiteTrustedAssemblies.SuiteClosure(tests);

            await Assert.That(list!.Select(p => Path.GetFileName(p)).Order())
                .IsEquivalentTo(new[] { "Suite.Tests.dll", other }.Order());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
