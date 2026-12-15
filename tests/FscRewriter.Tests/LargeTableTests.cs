using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace FscRewriter.Tests;

/// <summary>
/// A list literal of many entries must still instrument to a program the runtime accepts.
///
/// <para>With debug info on, fsc stores the evaluation stack in fresh locals before each schema's
/// <c>if</c>, and a list's later elements run over every head before them, so the locals grow with
/// the square of the table. Past 65,535 the runtime refuses the method, and since a module's values
/// share one static initializer, the whole module fails to load. The wrapper declines a literal's
/// mutants once the file's literals would spill past its budget, and says so.</para>
/// </summary>
public class LargeTableTests
{
    /// <summary>One entry per line, continuation lines indented to <paramref name="indent"/>.</summary>
    private static string Rows(int pairs, int indent, string prefix = "a") =>
        string.Join(
            "\n" + new string(' ', indent),
            Enumerable.Range(0, pairs).Select(k => $"\"{prefix}{k}\", \"b{k}\""));

    private static string Table(int pairs) => $$"""
        module Repro.Table

        let pairs =
            [ {{Rows(pairs, 6)}}
            ]

        let find (key: string) = pairs |> List.find (fun (k, _) -> k = key) |> snd
        """;

    private static string LazyTable(int pairs) => $$"""
        module Repro.Table

        let private pairs =
            lazy
                [ {{Rows(pairs, 10)}}
                ]

        let find (key: string) = pairs.Value |> List.find (fun (k, _) -> k = key) |> snd
        """;

    /// <summary>The most locals any method of the assembly declares.</summary>
    private static int MostLocals(string dll)
    {
        using var pe = new PEReader(File.OpenRead(dll));
        var md = pe.GetMetadataReader();
        var most = 0;
        foreach (var h in md.MethodDefinitions)
        {
            var m = md.GetMethodDefinition(h);
            if (m.RelativeVirtualAddress == 0)
            {
                continue;
            }
            var body = pe.GetMethodBody(m.RelativeVirtualAddress);
            if (body.LocalSignature.IsNil)
            {
                continue;
            }
            var sig = md.GetBlobReader(md.GetStandaloneSignature(body.LocalSignature).Signature);
            sig.ReadByte();
            most = Math.Max(most, sig.ReadCompressedInteger());
        }
        return most;
    }

    [Test]
    [Arguments(false, 160)]
    [Arguments(true, 240)]
    public async Task A_large_table_instruments_to_a_module_that_loads(bool inLazy, int pairs)
    {
        var r = Snippets.Rewrite(inLazy ? LazyTable(pairs) : Table(pairs), debugInfo: true);

        // The static initializer runs here: an invalid one throws TypeInitializationException.
        await Assert
            .That(Snippets.Call(r.LoadMutated(), "Repro.Table", "find", ["a5"]))
            .IsEqualTo("b5")
            .Because(r.Dump());
        await Assert.That(
                r.Log.Any(l => l.Contains($"large literal: declined {2 * pairs} mutants in a {pairs}-element literal")))
            .IsTrue().Because(r.Dump());
        await Assert.That(r.Recovery!.ExcludedCount("large-literal", "literal")).IsEqualTo(1).Because(r.Dump());

        // The table's mutants go; the code that reads it keeps its own.
        await Assert.That(r.Catalog.Any(m => m.Category == "String")).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsGreaterThan(0).Because(r.Dump());
    }

    [Test]
    public async Task The_largest_table_the_budget_keeps_compiles_well_inside_the_local_limit()
    {
        // Near the budget: 52 pairs would be over it.
        var r = Snippets.Rewrite(Table(50), debugInfo: true);

        await Assert.That(r.Log.Any(l => l.Contains("large literal"))).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String")).IsEqualTo(100).Because(r.Dump());
        await Assert
            .That(Snippets.Call(r.LoadMutated(), "Repro.Table", "find", ["a5"]))
            .IsEqualTo("b5")
            .Because(r.Dump());
        await Assert.That(MostLocals(r.MutatedDll)).IsLessThan(16_384).Because(
            "the estimate must not run far below what fsc really spills");
    }

    [Test]
    public async Task Tables_in_one_file_share_the_budget()
    {
        // Each fits alone; together they are over it, so the costlier is declined and the other kept.
        var source = $$"""
            module Repro.Two

            let small =
                [ {{Rows(30, 6, "s")}}
                ]

            let large =
                [ {{Rows(45, 6)}}
                ]

            let find (key: string) = small @ large |> List.find (fun (k, _) -> k = key) |> snd
            """;
        var r = Snippets.Rewrite(source, debugInfo: true);

        await Assert
            .That(r.Log.Any(l => l.Contains("declined 90 mutants in a 45-element literal")))
            .IsTrue()
            .Because(r.Dump());
        await Assert.That(r.Recovery!.ExcludedCount("large-literal", "literal")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String")).IsEqualTo(60).Because(r.Dump());
        await Assert
            .That(Snippets.Call(r.LoadMutated(), "Repro.Two", "find", ["a5"]))
            .IsEqualTo("b5")
            .Because(r.Dump());
    }
}
