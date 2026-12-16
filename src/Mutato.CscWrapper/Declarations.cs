using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Mutato;

/// <summary>The types a compile's user sources declare, named as <see cref="SchemataRewriter"/> names a mutant's
/// declaring type, for <see cref="DeclaredCode"/>. Read from the declarations alone, so no reference has to
/// resolve.</summary>
internal static class Declarations
{
    public static IEnumerable<string> TypesIn(Compilation comp, IReadOnlyList<string> files)
    {
        var declared = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return comp.GetSymbolsWithName(_ => true, SymbolFilter.Type)
            .OfType<INamedTypeSymbol>()
            .Where(t => t.DeclaringSyntaxReferences.Any(r => declared.Contains(r.SyntaxTree.FilePath)))
            .Select(t => t.ToDisplayString())
            .ToList();
    }

    /// <summary>For a compile with nothing left in scope, which never built its compilation: the files are parsed
    /// here, into one that only declares.</summary>
    public static IEnumerable<string> TypesIn(IReadOnlyList<string> files, ParseOptions options)
    {
        var trees = new SyntaxTree?[files.Count];
        Parallel.For(0, files.Count, i =>
        {
            try
            {
                trees[i] = CSharpSyntaxTree.ParseText(File.ReadAllText(files[i]), (CSharpParseOptions)options,
                    files[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
        return TypesIn(CSharpCompilation.Create("declared", trees.OfType<SyntaxTree>()), files);
    }
}
