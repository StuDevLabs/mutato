using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Fast-path passthrough in csc-mutato reads /out: from argv and the top-level response file
/// before loading Roslyn, and generator metadata screening skips diagnostic-only analyzer DLLs
/// without loading them into the process.
/// </summary>
public class ResponseFileTests
{
    private static string NewTempDir()
    {
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "mutato-rewriter-tests");
        var dir = Path.Combine(baseDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public async Task Extracts_output_file_name_from_response_file_and_argv()
    {
        var dir = NewTempDir();
        try
        {
            var rsp = Path.Combine(dir, "build.rsp");
            File.WriteAllText(rsp, """
                /noconfig
                "/out:obj/mutato/Debug/net10.0/My Lib.dll"
                Program.cs
                """);

            var ok = ResponseFile.TryExtractOutputFileName(["/noconfig", "@" + rsp], out var name);
            await Assert.That(ok).IsTrue();
            await Assert.That(name).IsEqualTo("My Lib.dll");

            // Last /out: wins, including an inline -out: after @rsp and Windows separators.
            var okLast = ResponseFile.TryExtractOutputFileName(
                ["@" + rsp, @"-out:obj\Debug\Override.dll"],
                out var lastName);
            await Assert.That(okLast).IsTrue();
            await Assert.That(lastName).IsEqualTo("Override.dll");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Returns_false_when_out_is_missing_or_nested_rsp_is_present()
    {
        var dir = NewTempDir();
        try
        {
            var noOut = Path.Combine(dir, "no-out.rsp");
            File.WriteAllText(noOut, "/noconfig\nProgram.cs\n");
            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + noOut], out _)).IsFalse();

            var nested = Path.Combine(dir, "nested.rsp");
            File.WriteAllText(nested, "/out:Foo.dll\n@other.rsp\n");
            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + nested], out _)).IsFalse();

            var commented = Path.Combine(dir, "commented.rsp");
            File.WriteAllText(commented, "/out:Target.dll\n# /out:Other.dll\nProgram.cs\n");
            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + commented], out _)).IsFalse();

            var indentedComment = Path.Combine(dir, "indented-comment.rsp");
            File.WriteAllText(indentedComment, "  #/out:Other.dll\n/out:Target.dll\n");
            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + indentedComment], out _)).IsFalse();

            // A '#' inside a path or switch (not a comment line) keeps the fast path active.
            var hashPath = Path.Combine(dir, "hash-path.rsp");
            File.WriteAllText(hashPath, "/out:obj/C#/Target.dll\nsrc/C#/Program.cs\n");
            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + hashPath], out var hashName)).IsTrue();
            await Assert.That(hashName).IsEqualTo("Target.dll");

            await Assert.That(ResponseFile.TryExtractOutputFileName(["@" + Path.Combine(dir, "missing.rsp")], out _))
                .IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Excludes_non_target_assemblies_by_only_and_targets_env()
    {
        var dir = NewTempDir();
        try
        {
            var targetsFile = Path.Combine(dir, "mutants.targets");
            File.WriteAllText(targetsFile, """
                {
                  "targets": [
                    { "project": "A.csproj", "assembly": "A.dll", "framework": "", "catalog": "a.json" },
                    { "project": "B.csproj", "assembly": "B.dll", "framework": "", "catalog": "b.json" }
                  ]
                }
                """);

            string? OnlyEnv(string k) => k == EnvKnobs.Only.Name ? "Target.dll" : null;

            string? TargetsEnv(string k) => k == EnvKnobs.Targets.Name ? targetsFile : null;

            string? EmptyEnv(string _) => null;

            await Assert.That(ResponseFile.IsExcludedByEnv("Target.dll", OnlyEnv)).IsFalse();
            await Assert.That(ResponseFile.IsExcludedByEnv("TARGET.DLL", OnlyEnv)).IsFalse();
            await Assert.That(ResponseFile.IsExcludedByEnv("Other.dll", OnlyEnv)).IsTrue();

            await Assert.That(ResponseFile.IsExcludedByEnv("a.dll", TargetsEnv)).IsFalse();
            await Assert.That(ResponseFile.IsExcludedByEnv("B.dll", TargetsEnv)).IsFalse();
            await Assert.That(ResponseFile.IsExcludedByEnv("Tests.dll", TargetsEnv)).IsTrue();

            await Assert.That(ResponseFile.IsExcludedByEnv("Anything.dll", EmptyEnv)).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Generator_metadata_screen_skips_non_generator_assemblies_and_keeps_generators()
    {
        // Mutato.Runtime.dll has no Roslyn generator references -> skipped without loading.
        var runtimeDll = typeof(Mutato.MutantContext).Assembly.Location;
        await Assert.That(Generators.MayContainGenerators(runtimeDll)).IsFalse();

        // Missing/unreadable path fails open so AnalyzerFileReference still decides.
        await Assert.That(Generators.MayContainGenerators(Path.Combine(Path.GetTempPath(), "nonexistent-mutato.dll")))
            .IsTrue();

        // If the host SDK ships System.Text.RegularExpressions.Generator.dll, it must pass the screen.
        var runtimeDir = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var packs = Path.Combine(runtimeDir.Parent!.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref");
        var regexGen = Directory.Exists(packs)
            ? Directory.EnumerateFiles(
                    packs,
                    "System.Text.RegularExpressions.Generator.dll",
                    SearchOption.AllDirectories)
                .FirstOrDefault()
            : null;
        if (regexGen is not null)
        {
            await Assert.That(Generators.MayContainGenerators(regexGen)).IsTrue();
        }
    }

    [Test]
    public async Task Generators_run_retains_driver_when_initial_pass_emits_no_trees()
    {
        var dir = NewTempDir();
        try
        {
            // Compile a real incremental generator that emits a tree ONLY when a conditional
            // expression appears in source — 0 trees for unmutated code, 1 tree after mutation.
            var genSource = """
                using System.Linq;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.CSharp.Syntax;

                [Generator]
                public sealed class ConditionalTriggeredGenerator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                    {
                        var hasConditional = context.SyntaxProvider
                            .CreateSyntaxProvider(
                                static (n, _) => n is ConditionalExpressionSyntax,
                                static (ctx, _) => true)
                            .Collect()
                            .Select(static (items, _) => items.Length > 0);
                        context.RegisterSourceOutput(hasConditional, static (spc, found) =>
                        {
                            if (found)
                            {
                                spc.AddSource("Triggered.g.cs", "internal static class TriggeredMarker { }");
                            }
                        });
                    }
                }
                """;
            var genDll = Path.Combine(dir, "ConditionalTriggeredGenerator.dll");
            var genRefs = new List<MetadataReference>(Snippets.Refs)
            {
                MetadataReference.CreateFromFile(typeof(CSharpSyntaxTree).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IIncrementalGenerator).Assembly.Location),
            };
            var genComp = CSharpCompilation.Create(
                "ConditionalTriggeredGenerator",
                [CSharpSyntaxTree.ParseText(genSource, Snippets.ParseOpts)],
                genRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emit = genComp.Emit(genDll);
            await Assert.That(emit.Success).IsTrue()
                .Because(string.Join("\n", emit.Diagnostics));

            var pristineTree = CSharpSyntaxTree.ParseText("public static class C { public static int F(int x) => x + 1; }",
                Snippets.ParseOpts, Path.Combine(dir, "C.cs"));
            var comp = CSharpCompilation.Create(
                "Sample",
                [pristineTree],
                Snippets.Refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var parsed = CSharpCommandLineParser.Default.Parse(
                [$"/analyzer:{genDll}", "/out:Sample.dll", pristineTree.FilePath],
                dir,
                sdkDirectory: null);

            var (_, run) = Generators.Run(comp, parsed, dir, Snippets.ParseOpts, null, _ =>
            {
            });
            await Assert.That(run).IsNotNull();
            await Assert.That(run!.Trees.Count).IsEqualTo(0);

            // Rerunning the retained driver over a mutated compilation with a conditional expression
            // must produce the generated tree.
            var mutatedTree = CSharpSyntaxTree.ParseText(
                "public static class C { public static int F(int x) => x > 0 ? x + 1 : x - 1; }",
                Snippets.ParseOpts, Path.Combine(dir, "C.cs"));
            var mutatedComp = comp.ReplaceSyntaxTree(pristineTree, mutatedTree);
            run.Driver.RunGeneratorsAndUpdateCompilation(mutatedComp, out var updated, out _);
            await Assert.That(
                    updated.SyntaxTrees.Any(t => t.FilePath.EndsWith("Triggered.g.cs", StringComparison.Ordinal)))
                .IsTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
