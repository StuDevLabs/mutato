using Mutato;
using FscProgram = Mutato.FscWrapper.Program;

namespace FscRewriter.Tests;

/// <summary>
/// Pins the two places the typed instrumentation contract (arch #2) still crosses into
/// strings on the F# side. First: the env payload the C# <see cref="InstrumentationRequest"/>
/// writes is what fsc-mutato's mirror record reads — field for field. Second: every
/// canonical gated-operator name (<see cref="GatedOperators"/>) activates the F# row that
/// claims it — RewriteCore.fs checks each flag with its own string literal, and a
/// misspelled key would look exactly like a row that found nothing to mutate
/// (the gap MutationConfigTests names but cannot cover from the C# side alone).
/// </summary>
public class InstrumentationContractTests
{
    // The payload writes the since list beside the catalog, so the test owns the catalog
    // dir and takes it (list file and all) away again.
    readonly string catalogDir = Directory.CreateTempSubdirectory("mutato-contract-test").FullName;

    [After(Test)]
    public void DeleteCatalogDir() => Directory.Delete(catalogDir, recursive: true);

    [Test]
    public async Task The_env_payload_the_cli_writes_is_what_fsc_mutato_reads()
    {
        var req = new InstrumentationRequest
        {
            CatalogPath = Path.Combine(catalogDir, "mutants.json"),
            OnlyAssembly = "Lib.dll",
            OnlyTargetFramework = ".NETCoreApp,Version=v10.0",
            TypeFilter = "Lib.Ns.Type",
            FileGlobs = "Window*.cs",
            SinceFiles = ["/repo/src/A.fs", "/repo/src/B.fs"],
            NumericLiterals = true,
            DataDetail = true,
            Gated = new HashSet<GatedOperator> { GatedOperator.CollectionLiterals, GatedOperator.ForceConditionals },
            IncludeGenerated = true,
            IgnoreMethods = ["*Exception.ctor", "Lib.*.Throw*"],
        };
        var env = req.ToEnvironment();

        var fs = FscProgram.InstrumentationRequest.FromLookup(k => env.GetValueOrDefault(k)!);

        await Assert.That(fs.CatalogPath).IsEqualTo(req.CatalogPath);
        await Assert.That(fs.OnlyAssembly).IsEqualTo(req.OnlyAssembly);
        await Assert.That(fs.OnlyTargetFramework).IsEqualTo(req.OnlyTargetFramework);
        await Assert.That(fs.TypeFilter).IsEqualTo(req.TypeFilter);
        await Assert.That(fs.FileGlobs).IsEqualTo(req.FileGlobs);
        await Assert.That(fs.NumericLiterals).IsTrue();
        await Assert.That(fs.DataDetail).IsTrue();
        await Assert.That(fs.GatedOps).IsEqualTo("collection-literals,force-conditionals");
        await Assert.That(fs.IncludeGenerated).IsTrue();
        await Assert.That(fs.IgnoreMethods).IsEqualTo("*Exception.ctor|Lib.*.Throw*");
        // The since set travels as a list file; the F# mirror keeps the path (its
        // consumer would read it), so pin the transported CONTENT.
        await Assert.That(File.ReadAllLines(fs.SinceFilesPath).SequenceEqual(req.SinceFiles!)).IsTrue();
    }

    [Test]
    public async Task An_empty_environment_reads_as_the_empty_request()
    {
        var fs = FscProgram.InstrumentationRequest.FromLookup(_ => null!);

        await Assert.That(fs.CatalogPath).IsEqualTo("");
        await Assert.That(fs.OnlyAssembly).IsEqualTo("");
        await Assert.That(fs.OnlyTargetFramework).IsEqualTo("");
        await Assert.That(fs.TypeFilter).IsEqualTo("");
        await Assert.That(fs.GatedOps).IsEqualTo("");
        await Assert.That(fs.NumericLiterals).IsFalse();
        await Assert.That(fs.DataDetail).IsFalse();
        await Assert.That(fs.IncludeGenerated).IsFalse();
        await Assert.That(fs.IgnoreMethods).IsEqualTo("");
    }

    private const string Rows = """
        namespace Probe

        open System

        module Contract =
            let verbs () : string list = [ "GET"; "HEAD" ]
            let clamp (x: int) : string = if x > 3 then "big" else "small"
            let orElse (o: int option) : int = Option.defaultValue 9 o
            let blank (s: string) : bool = String.IsNullOrEmpty s
            let route (c: char) : int =
                match c with
                | 'i' -> 1
                | _ -> 0
        """;

    /// <summary>ONE compile with every canonical name on: each F# row only fires on its own
    /// literal (`gated "collection-literals"` …), so seeing all five rows emit proves each
    /// C#-canonical spelling matched its F# consumer — no string re-typed in this test.</summary>
    [Test]
    public async Task Every_canonical_gated_name_activates_its_fsharp_row()
    {
        var csv = GatedOperators.Csv(GatedOperators.All.ToHashSet());
        var r = Snippets.Collect(Rows, gatedOps: csv);

        foreach (var category in new[] { "CollectionLiteral", "PatternConstant", "ForcedConditional", "OptionDefault" })
        {
            await Assert.That(r.Catalog.Any(m => m.Category == category)).IsTrue()
                .Because($"a canonical gated name failed to activate the {category} row via `{csv}`:\n{r.Dump()}");
        }

        // blank-predicates shares tranche 3's StringMethod category — key on the swap.
        await Assert.That(r.Catalog.Any(m => m.To == "IsNullOrWhiteSpace")).IsTrue()
            .Because($"`{GatedOperators.BlankPredicates}` failed to activate the IsNullOrEmpty swap:\n{r.Dump()}");
    }
}
