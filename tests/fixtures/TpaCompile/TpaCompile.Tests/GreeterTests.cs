using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace TpaCompile.Tests;

public class GreeterTests
{
    private static string[] Tpa() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries);

    // The regression guard (#766). Source-generator and analyzer suites build a Roslyn compilation from TPA. Under
    // `dotnet test` that list is the framework plus this project's deps closure, so it names TpaCompile.dll and the
    // snippet compiles. The mutato worker is `dotnet exec Mutato.Cli.dll`, whose TPA is mutato's own list: without
    // the WorkerEntry fix the snippet fails with CS0103/CS0246 and the baseline goes red with no mutant active.
    [Fact]
    public void Snippet_referencing_the_target_compiles_against_TPA()
    {
        var tree = CSharpSyntaxTree.ParseText("class Probe { int M() => TpaCompile.Greeter.Add(1, 2); }");
        var compilation = CSharpCompilation.Create("Probe", [tree],
            Tpa().Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    // And nothing but that: every entry lives in the test's own folder or the shared framework, as under
    // `dotnet test`. Mutato's own assemblies (its Roslyn among them) must not leak into the suite's view.
    [Fact]
    public void TPA_holds_only_the_framework_and_this_suite()
    {
        var shared = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)))!;
        var foreign = Tpa().Where(p => !p.StartsWith(AppContext.BaseDirectory, StringComparison.Ordinal)
            && !p.StartsWith(shared + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToList();
        Assert.True(foreign.Count == 0, "TPA entries outside the test folder and the shared framework:\n"
            + string.Join("\n", foreign.Take(10)));
    }

    [Fact]
    public void Add_is_pinned() => Assert.Equal(5, Greeter.Add(2, 3));

    // Executes the initializer but doesn't pin it: `2 - 3` is non-zero too, so that mutant survives.
    [Fact]
    public void Seed_is_only_loosely_covered() => Assert.True(Greeter.Seed != 0);
}
