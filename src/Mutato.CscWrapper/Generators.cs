using System.Reflection;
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
/// a file on any unattributable error — silently drops every mutant in those files
/// (first seen on Brighter's CommandProcessor: 0 of its mutants survived the prune).
/// Running the generators here makes the analysis compilation match what csc compiles.
/// </summary>
static class Generators
{
    public static CSharpCompilation Run(CSharpCompilation comp, CommandLineArguments parsed, string baseDir,
        CSharpParseOptions parseOptions, Action<string> log)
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
                    if (!File.Exists(path))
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
                return comp;
            }

            // Feed the compiler's /additionalfile inputs (e.g. the .yml / .json / .txt data a
            // generator reads via AdditionalTextsProvider) into the driver. Without them a
            // data-driven generator emits nothing here, its generated symbols are absent, and
            // the backstop reverts every mutant in files that reference them — silently
            // yielding 0 mutants for real code (first seen on Humanizer's ByteSize, whose
            // .cs references a LocaleNumberFormattingOverrides type generated from .yml files).
            var additionalTexts = parsed.AdditionalFiles
                .Select(af => Path.GetFullPath(af.Path, baseDir))
                .Where(File.Exists)
                .Select(p => (AdditionalText)new SourceTextAdditionalFile(p))
                .ToList();

            var driver = CSharpGeneratorDriver.Create(
                generators,
                additionalTexts: additionalTexts,
                parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(comp, out var updated, out _);
            int added = updated.SyntaxTrees.Count() - comp.SyntaxTrees.Count();
            if (added > 0)
            {
                log($"[csc-mutato] {generators.Count} source generator(s) contributed {added} tree(s)");
            }

            return (CSharpCompilation)updated;
        }
        catch (Exception e)
        {
            log($"[csc-mutato] generator pass skipped: {e.Message}");
            return comp;
        }
    }

    private sealed class PathLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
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
