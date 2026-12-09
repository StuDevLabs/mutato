using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cli.Tests;

/// <summary>
/// The CLI's modules reference each other in one direction (ARCHITECTURE.md § Dependency direction): a file in one
/// module may name another module's namespace, types or members only where <see cref="MayReference"/> says so. The
/// worker contract and <c>src/Shared</c> are open to every module.
/// <para>
/// The CLI's source is compiled here, with the generators its build runs, so a reference is whatever the compiler
/// binds a name to: a fully qualified name or an extension method counts as much as a <c>using</c>, and a comment or a
/// string that mentions a type doesn't.
/// </para>
/// </summary>
public class ModuleDependencyTests
{
    private const string Cli = "src/Mutato.Cli";

    /// <summary>The row under <c>Run</c>: the modules a run's phases are made of, which may reference each other.
    /// </summary>
    private static readonly string[] Phases =
        ["Setup", "Scope", "Build", "Coverage", "History", "Sweep", "Records", "Presentation"];

    /// <summary>The row every module may reference.</summary>
    private static readonly string[] Floor = ["Verdicts", "Tracing", "Infra", "Model"];

    /// <summary>What each module may reference besides itself.</summary>
    private static readonly Dictionary<string, string[]> MayReference = new()
    {
        ["Commands"] = ["Run", .. Phases, .. Floor],
        ["Run"] = [.. Phases, .. Floor],
        ["Setup"] = [.. Phases, .. Floor],
        ["Scope"] = [.. Phases, .. Floor],
        ["Build"] = [.. Phases, .. Floor],
        ["Coverage"] = [.. Phases, .. Floor],
        ["History"] = [.. Phases, .. Floor],
        ["Sweep"] = [.. Phases, .. Floor],
        ["Records"] = [.. Phases, .. Floor],
        ["Presentation"] = [.. Phases, .. Floor],
        // Verdict policy stays testable without a worker, a build or a file: only the in-memory mutant.
        ["Verdicts"] = ["Model"],
        // The trace warns through Out when it can't write its files, as any module says things before the run's UI.
        ["Tracing"] = ["Presentation", "Infra", "Model"],
        ["Infra"] = [],
        ["Model"] = [],
    };

    /// <summary>Namespaces that aren't a module's own name: generated code, by the module that owns its source.
    /// </summary>
    private static readonly Dictionary<string, string> Generated = new() { ["HistoryProto"] = "History" };

    [Test]
    public async Task Every_module_is_in_the_table()
    {
        var folders = Directory.EnumerateDirectories(Path.Combine(VerdictSource.RepoRoot, Cli))
            .Where(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories).Any())
            .Select(d => Path.GetFileName(d))
            .Where(d => d is not ("bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .ToList();

        await Assert.That(folders).IsEquivalentTo(MayReference.Keys.Order(StringComparer.Ordinal).ToList())
            .Because("a new module needs a row in MayReference and in ARCHITECTURE.md");
    }

    [Test]
    public async Task Modules_reference_each_other_only_in_the_direction_the_map_allows()
    {
        var compilation = Compile(out var trees);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString()).ToList();
        await Assert.That(errors).IsEmpty()
            .Because("a name the compiler can't bind is a reference this test can't see");

        var found = new ConcurrentBag<(string File, int Line, string Text)>();
        Parallel.ForEach(trees, tree =>
        {
            var file = Path.GetRelativePath(VerdictSource.RepoRoot, tree.FilePath).Replace('\\', '/');
            if (ModuleOfFile(file) is not { } from)
            {
                return;
            }

            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                var (to, what) = node switch
                {
                    UsingDirectiveSyntax { Name: { } name } => (Imported(model, name), $"using {name}"),
                    SimpleNameSyntax name when !name.Ancestors().OfType<UsingDirectiveSyntax>().Any() =>
                        Referenced(model, name),
                    _ => (null, ""),
                };
                if (to is not null && to != from && !MayReference[from].Contains(to))
                {
                    found.Add((file, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        $"{from} → {to} ({what})"));
                }
            }
        });

        await Assert.That(found.Distinct().OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line)
                .Select(f => $"{f.File}:{f.Line}: {f.Text}").ToList()).IsEmpty()
            .Because("ARCHITECTURE.md § Dependency direction: move the code to a module that may reference it, or "
                + "turn the dependency around");
    }

    /// <summary>The module a name binds to, and the name as a failure prints it. Null for anything outside the CLI's
    /// modules: a local, a namespace, the framework, the worker contract.</summary>
    private static (string? Module, string What) Referenced(SemanticModel model, SimpleNameSyntax name)
    {
        if (name is IdentifierNameSyntax { IsVar: true })
        {
            return (null, "");
        }
        var info = model.GetSymbolInfo(name);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        var type = symbol switch
        {
            INamedTypeSymbol t => t,
            IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol => symbol.ContainingType,
            _ => null,
        };
        var outer = type;
        while (outer?.ContainingType is { } containing)
        {
            outer = containing;
        }
        return outer?.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? (ModuleOf(ns.ToDisplayString()), symbol is INamedTypeSymbol ? type!.Name : $"{type!.Name}.{symbol!.Name}")
            : (null, "");
    }

    /// <summary>The module a using directive brings in: a namespace, or the type of a <c>using static</c> or an
    /// alias. Bound rather than read as text, so <c>global::</c> and aliases can't hide it.</summary>
    private static string? Imported(SemanticModel model, NameSyntax name) =>
        model.GetSymbolInfo(name).Symbol switch
        {
            INamespaceSymbol ns => ModuleOf(ns.ToDisplayString()),
            INamedTypeSymbol type => ModuleOf(type.ContainingNamespace.ToDisplayString()),
            _ => null,
        };

    /// <summary>The module a namespace is: <c>Mutato.Cli.Sweep</c> and below are <c>Sweep</c>.</summary>
    private static string? ModuleOf(string ns)
    {
        const string prefix = "Mutato.Cli.";
        if (!ns.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }
        var first = ns[prefix.Length..].Split('.')[0];
        return Generated.GetValueOrDefault(first, first);
    }

    /// <summary>The module a file belongs to: its folder under <c>src/Mutato.Cli</c>. Null for the linked worker
    /// contract and shared sources.</summary>
    private static string? ModuleOfFile(string file) =>
        file.StartsWith(Cli + "/", StringComparison.Ordinal) && file.Split('/') is { Length: > 3 } parts
            ? parts[2]
            : null;

    /// <summary>The CLI as its project compiles it: its own sources, the linked ones, its references and the SDK's
    /// generators. The built <c>Mutato.Cli.dll</c> is among the references, for the code a package's build step adds
    /// (the history's protobuf classes, the server-mode client); where both define a type, the source's wins.
    /// </summary>
    private static Compilation Compile(out List<SyntaxTree> trees)
    {
        var root = VerdictSource.RepoRoot;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(root, Cli, "Mutato.Cli.csproj"));
        var linked = project.Descendants("Compile").Select(c => c.Attribute("Include")?.Value).OfType<string>()
            .Select(include => include.Replace('\\', '/'))
            .SelectMany(include => Directory.EnumerateFiles(
                Path.GetFullPath(Path.Combine(root, Cli, Path.GetDirectoryName(include)!)), Path.GetFileName(include)));
        var sources = Directory.EnumerateFiles(Path.Combine(root, Cli), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Replace('\\', '/').Split('/').Any(part => part is "bin" or "obj"))
            .Concat(linked);
        trees = [.. sources.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), options, p))];

        // What ImplicitUsings gives a console project.
        var implicitUsings = CSharpSyntaxTree.ParseText(string.Concat(
            new[]
            {
                "System",
                "System.IO",
                "System.Linq",
                "System.Collections.Generic",
                "System.Net.Http",
                "System.Threading",
                "System.Threading.Tasks",
            }.Select(n => $"global using {n};")), options);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => !Path.GetFileNameWithoutExtension(p).Equals("Cli.Tests", StringComparison.OrdinalIgnoreCase))
            .Select(p => MetadataReference.CreateFromFile(p));
        // Named as the assembly Mutato.Cli shows its internals to, so the generated types in its dll bind.
        var compilation = CSharpCompilation.Create("Cli.Tests", [.. trees, implicitUsings], references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication,
                nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));

        CSharpGeneratorDriver.Create(Generators(), parseOptions: options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);
        return generated;
    }

    /// <summary>The regex and JSON source generators, from the newest targeting pack of the runtime these tests run on.
    /// </summary>
    private static IEnumerable<ISourceGenerator> Generators()
    {
        var runtime = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var packs = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref");
        string[] names = ["System.Text.RegularExpressions.Generator.dll", "System.Text.Json.SourceGeneration.dll"];
        var major = runtime.Name.Split('.')[0];
        var pack = Directory.Exists(packs)
            ? Directory.EnumerateDirectories(packs)
                .Select(d => (Dir: Path.Combine(d, "analyzers", "dotnet", "cs"),
                    Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                .Where(p => p.Version?.Major.ToString(System.Globalization.CultureInfo.InvariantCulture) == major
                    && names.All(n => File.Exists(Path.Combine(p.Dir, n))))
                .MaxBy(p => p.Version)
                .Dir
            : null;
        if (pack is null)
        {
            throw new InvalidOperationException($"no {major}.x targeting pack with the SDK's generators under {packs}");
        }
        return names.SelectMany(n => new AnalyzerFileReference(Path.Combine(pack, n), new Loader())
            .GetGenerators(LanguageNames.CSharp));
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public System.Reflection.Assembly LoadFromPath(string fullPath) =>
            System.Reflection.Assembly.LoadFrom(fullPath);
    }
}
