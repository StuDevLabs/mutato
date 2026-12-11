using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// A source generator that reads a <c>build_property.*</c> option emits nothing when it gets no
/// analyzer config options, so a compilation that runs it without them lacks every type it
/// generates. A backstop that judges mutants against such a compilation passes pattern mutants over
/// the missing types, and the real csc rejects them (CS8120, CS8518). Those mutants must cost only
/// themselves, not every mutant in the target.
///
/// <para><see cref="RootNamespaceGenerator"/> stands in for such a generator: it emits <c>Message</c>,
/// <c>Payload</c> and <c>Store</c> into the namespace <c>build_property.RootNamespace</c> names, and
/// nothing when that option is absent.</para>
/// </summary>
public class GeneratorOptionsTests
{
    private const string Classifier = """
        namespace Probe;

        public enum Status { Pending, Done }

        public static class Classifier
        {
            public static string Describe(Message message)
            {
                switch (message)
                {
                    case { Data.Items: null or [] }:
                        return "empty";
                    default:
                        return "items";
                }
            }

            public static async Task<string> DescribeStatus(int id) => Label(await Store.GetStatusAsync(id) is Status.Done);

            private static string Label(bool done) => done ? "done" : "pending";
        }
        """;

    private static readonly Dictionary<string, string> Sources = new() { ["Classifier.cs"] = Classifier };

    // As MSBuild writes it for a project with <CompilerVisibleProperty Include="RootNamespace" />.
    private static AnalyzerConfigOptionsProvider Options()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-analyzerconfig-");
        var global = Path.Combine(dir.FullName, "Lib.GeneratedMSBuildEditorConfig.editorconfig");
        File.WriteAllText(global, "is_global = true\nbuild_property.RootNamespace = Probe\n");
        return AnalyzerConfigs.Load([global], _ =>
        {
        })!;
    }

    [Test]
    public async Task The_rsp_configs_reach_the_generators_as_csc_hands_them()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-analyzerconfig-");
        var global = Path.Combine(dir.FullName, "Lib.GeneratedMSBuildEditorConfig.editorconfig");
        var source = Path.Combine(dir.FullName, "src", "Lib.cs");
        File.WriteAllText(
            global,
            $"is_global = true\nbuild_property.RootNamespace = Probe\n\n[{source}]\nbuild_metadata.Compile.Flag = on\n");
        var editorconfig = Path.Combine(dir.FullName, "src", ".editorconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(editorconfig)!);
        File.WriteAllText(editorconfig, "root = true\n\n[*.cs]\nstyle_key = from_editorconfig\n");

        var options = AnalyzerConfigs.Load([global, editorconfig, Path.Combine(dir.FullName, "missing.editorconfig")],
            _ =>
            {
            })!;
        var inSrc = options.GetOptions(CSharpSyntaxTree.ParseText("", path: source));
        var elsewhere = options.GetOptions(
            CSharpSyntaxTree.ParseText("", path: Path.Combine(dir.FullName, "Other.cs")));

        await Assert.That(options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) ? ns : null)
            .IsEqualTo("Probe");
        await Assert.That(inSrc.TryGetValue("build_metadata.Compile.Flag", out var flag) ? flag : null).IsEqualTo("on");
        await Assert.That(inSrc.TryGetValue("style_key", out var style) ? style : null).IsEqualTo("from_editorconfig");
        await Assert.That(elsewhere.TryGetValue("style_key", out _)).IsFalse();
    }

    [Test]
    public async Task Without_the_options_the_backstop_passes_mutants_csc_rejects()
    {
        var r = Snippets.Rewrite(Sources, backstop: true, generators: [new RootNamespaceGenerator()],
            generatorOptions: Options(), blindBackstop: true);

        var errors = r.Mutated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Select(e => e.Id)).Contains("CS8120").Because(string.Join("\n", errors));
        await Assert.That(errors.Select(e => e.Id)).Contains("CS8518").Because(string.Join("\n", errors));
    }

    [Test]
    public async Task With_the_options_the_backstop_refuses_them()
    {
        var r = Snippets.Rewrite(Sources, backstop: true, generators: [new RootNamespaceGenerator()],
            generatorOptions: Options());

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count).IsGreaterThan(0).Because(r.Dump());
    }

    [Test]
    public async Task Mutants_csc_rejects_are_dropped_alone_and_the_rest_kept()
    {
        var blind = Snippets.Rewrite(Sources, backstop: true, generators: [new RootNamespaceGenerator()],
            generatorOptions: Options(), blindBackstop: true);
        var r = Snippets.Rewrite(Sources, backstop: true, generators: [new RootNamespaceGenerator()],
            generatorOptions: Options(), blindBackstop: true, cscRecovery: true);

        await Snippets.AssertMutatedCompiles(r);
        var losses = r.Recovery.Files.SelectMany(f => f.Losses).ToList();
        await Assert.That(losses.All(l => l is { Reason: "csc", Reverted: false })).IsTrue();
        var dropped = losses.Sum(l => l.Dropped);
        await Assert.That(dropped).IsEqualTo(2).Because(string.Join("\n", r.Log) + "\n" + blind.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(blind.Catalog.Count - dropped).Because(r.Dump());
        // Named at the user's own line, not the rewritten file's.
        await Assert.That(losses[0].Diagnostic).StartsWith("/snippets/Classifier.cs(11,").Because(losses[0].Diagnostic);
    }

    [Test]
    public async Task An_error_outside_every_mutant_drops_nothing()
    {
        var r = Snippets.Rewrite(Sources, generators: [new RootNamespaceGenerator()], generatorOptions: Options());
        var mutated = r.Mutated.SyntaxTrees.Where(t => t.FilePath == "/snippets/Classifier.cs")
            .ToDictionary(t => t.FilePath, t => t);
        var pristine = r.Pristine.SyntaxTrees.Where(t => t.FilePath == "/snippets/Classifier.cs")
            .ToDictionary(t => t.FilePath, t => t);
        var written = new Dictionary<string, string>
        {
            ["/snippets/Classifier.cs"] = "/snippets/mutants/Classifier.cs"
        };
        var catalog = r.Catalog.ToList();
        var before = catalog.Count;

        foreach (var output in new[]
        {
            // On the namespace line, outside every member.
            "/snippets/mutants/Classifier.cs(1,1): error CS0116: A namespace cannot directly contain members",
            // In a file the rewrite never wrote.
            "/snippets/Other.cs(3,5): error CS0103: The name 'x' does not exist in the current context",
            // With no location at all.
            "error CS0006: Metadata file 'x.dll' could not be found",
        })
        {
            var dropped = CscRecovery.DropRejected(output, written, mutated, pristine, catalog, null, "/", _ =>
            {
            });
            await Assert.That(dropped).IsEqualTo(0).Because(output);
        }

        await Assert.That(catalog.Count).IsEqualTo(before);
    }

    private sealed class RootNamespaceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterSourceOutput(context.AnalyzerConfigOptionsProvider, static (spc, options) =>
            {
                if (!options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) || ns.Length == 0)
                {
                    return;
                }

                spc.AddSource("Generated.g.cs", $$"""
                    namespace {{ns}};

                    public sealed class Payload
                    {
                        public System.Collections.Generic.IReadOnlyList<int>? Items { get; init; }
                    }

                    public sealed class Message
                    {
                        public Payload Data { get; init; } = new();
                    }

                    public static class Store
                    {
                        public static System.Threading.Tasks.Task<Status> GetStatusAsync(int id) =>
                            System.Threading.Tasks.Task.FromResult(id > 0 ? Status.Done : Status.Pending);
                    }
                    """);
            });
    }
}
