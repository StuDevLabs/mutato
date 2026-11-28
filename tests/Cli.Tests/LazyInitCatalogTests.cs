using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A mutant the rewriter places in a lazy initialization of a static field (#569) runs once per process in effect:
/// the catalog carries the mark and the engine routes it cold with the <c>.cctor</c> and static-init mutants.
/// </summary>
public class LazyInitCatalogTests
{
    [Test]
    public async Task A_lazy_init_row_loads_as_a_once_per_process_mutant()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "lazy-init", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cat = Path.Combine(dir, "mutants.json");
            File.WriteAllText(cat, """
                [
                  { "Id": 1, "DeclaringType": "Lib.C", "MethodName": "get_ReturnUnit", "Category": "Equality",
                    "Symbol": "== -> !=", "Replacement": "_returnUnit != null", "File": "/src/C.cs", "StartLine": 3,
                    "StartColumn": 5, "EndLine": 3, "EndColumn": 24, "LineText": "if (_returnUnit == null)",
                    "LazyInit": true },
                  { "Id": 2, "DeclaringType": "Lib.C", "MethodName": "N", "Category": "Equality", "Symbol": "== -> !=",
                    "Replacement": "a != b", "File": "/src/C.cs", "StartLine": 9, "StartColumn": 5, "EndLine": 9,
                    "EndColumn": 11, "LineText": "    a == b" }
                ]
                """);
            var rows = BuildTooling.LoadCatalog(cat);
            await Assert.That(rows[0].IsLazyInit).IsTrue();
            await Assert.That(rows[0].RunsOncePerProcess).IsTrue();
            // A catalog from an older front-end has no mark: warm, as before.
            await Assert.That(rows[1].IsLazyInit).IsFalse();
            await Assert.That(rows[1].RunsOncePerProcess).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
