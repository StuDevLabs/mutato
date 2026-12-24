using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

/// <summary>
/// Runs the rsp's source generators over the analysis compilation. The real csc runs
/// generators during emit, so generated partial implementations (LoggerMessage stubs,
/// GeneratedRegex, JSON codegen, ...) exist in the produced assembly but NOT in the
/// wrapper's re-created compilation. Without them, every file that declares a
/// generator-backed partial carries phantom errors (CS8795 partial-lacks-implementation
/// and its cascade), the semantic model degrades there, and the backstop — which reverts
/// a file on any unattributable error — silently drops every mutant in those files.
/// Running the generators here makes the analysis compilation match what csc compiles.
/// The run comes back too, so the backstop can generate again over the mutated sources.
/// </summary>
static class Generators
{
    public static (CSharpCompilation Comp, GeneratorRun? Run) Run(CSharpCompilation comp, CommandLineArguments parsed,
        string baseDir, CSharpParseOptions parseOptions, AnalyzerConfigOptionsProvider? optionsProvider,
        Action<string> log)
    {
        try
        {
            var loader = new PathLoader();
            var generators = new List<ISourceGenerator>();
            foreach (var ar in parsed.AnalyzerReferences)
            {
                try
                {
                    var path = Path.GetFullPath(ar.FilePath, baseDir);
                    if (!File.Exists(path) || !MayContainGenerators(path))
                    {
                        continue;
                    }

                    generators.AddRange(new AnalyzerFileReference(path, loader).GetGenerators(LanguageNames.CSharp));
                }
                catch (Exception ex)
                {
                    // Diagnostics-only analyzer, or one built against a Roslyn newer than the
                    // wrapper links (its [Generator] types then fail to load) — skip it. The
                    // backstop's baseline-error subtraction keeps its files' mutants alive.
                    log(
                        $"[csc-mutato] analyzer load skipped {Path.GetFileName(ar.FilePath)}: {ex.GetType().Name} {ex.Message}");
                }
            }
            if (generators.Count == 0)
            {
                return (comp, null);
            }

            // Feed the compiler's /additionalfile inputs (e.g. the .yml / .json / .txt data a
            // generator reads via AdditionalTextsProvider) into the driver. Without them a
            // data-driven generator emits nothing here, its generated symbols are absent, and
            // the backstop reverts every mutant in files that reference them — silently
            // yielding 0 mutants for real code.
            var additionalTexts = parsed.AdditionalFiles
                .Select(af => Path.GetFullPath(af.Path, baseDir))
                .Where(File.Exists)
                .Select(p => (AdditionalText)new SourceTextAdditionalFile(p))
                .ToList();

            // And the /analyzerconfig options: a generator that reads
            // build_property.* emits nothing here without them (see AnalyzerConfigs).
            var driver = CSharpGeneratorDriver.Create(
                generators,
                additionalTexts: additionalTexts,
                parseOptions: parseOptions,
                optionsProvider: optionsProvider);
            var ran = driver.RunGeneratorsAndUpdateCompilation(comp, out var updated, out _);
            var input = comp.SyntaxTrees.ToHashSet();
            var trees = updated.SyntaxTrees.Where(t => !input.Contains(t)).ToList();
            if (trees.Count > 0)
            {
                log($"[csc-mutato] {generators.Count} source generator(s) contributed {trees.Count} tree(s)");
            }

            // When no generator emitted a tree for the unmutated sources, there is no generated
            // code for the backstop to regenerate over mutated method bodies.
            return ((CSharpCompilation)updated, trees.Count > 0 ? new GeneratorRun(ran, trees) : null);
        }
        catch (Exception e)
        {
            log($"[csc-mutato] generator pass skipped: {e.Message}");
            return (comp, null);
        }
    }

    /// <summary>Inspects PE metadata without loading the assembly so diagnostic-only analyzers
    /// that reference no Roslyn generator type are skipped.</summary>
    internal static bool MayContainGenerators(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return false;
            }

            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeReferences)
            {
                var tr = reader.GetTypeReference(handle);
                if (!reader.StringComparer.Equals(tr.Namespace, "Microsoft.CodeAnalysis"))
                {
                    continue;
                }

                if (reader.StringComparer.Equals(tr.Name, "GeneratorAttribute")
                    || reader.StringComparer.Equals(tr.Name, "ISourceGenerator")
                    || reader.StringComparer.Equals(tr.Name, "IIncrementalGenerator"))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
            or InvalidOperationException)
        {
            return true;
        }
    }

    private sealed class PathLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public System.Reflection.Assembly LoadFromPath(string fullPath) => System
            .Reflection
            .Assembly
            .LoadFrom(fullPath);
    }

    // Minimal AdditionalText over a file on disk — Roslyn ships no public concrete type.
    private sealed class SourceTextAdditionalFile(string path) : AdditionalText
    {
        public override string Path
        {
            get;
        } = path;

        public override SourceText? GetText(CancellationToken cancellationToken = default)
        {
            try
            {
                using var stream = File.OpenRead(Path);
                return SourceText.From(stream);
            }
            catch
            {
                return null;
            }
        }
    }
}
