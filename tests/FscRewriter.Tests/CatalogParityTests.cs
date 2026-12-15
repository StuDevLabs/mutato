using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// fsc-mutato writes the catalog from its own F# record, so nothing but this test holds it to
/// <see cref="CatalogMutant"/>, the one definition the CLI reads. Each row it writes must read back as a
/// <see cref="CatalogMutant"/> and serialize to the same JSON, and the fields it leaves out must be ones the reader
/// fills with a default.
/// </summary>
public class CatalogParityTests
{
    /// <summary>The fields fsc-mutato leaves to the reader: the F# front-end routes nothing cold for static or lazy
    /// initialization, groups no idioms and reads no disable comments yet. A field added on either side without the
    /// other fails the test until it is written by both or named here.</summary>
    private static readonly string[] LeftToDefaults =
    [
        nameof(CatalogMutant.StaticInit), nameof(CatalogMutant.Idiom), nameof(CatalogMutant.LazyInit),
        nameof(CatalogMutant.Disabled),
    ];

    private const string Source = """
        namespace Probe

        module Calc =
            let scale (x: int) = if x > 3 then x + 1 else x - 1
        """;

    [Test]
    public async Task Every_row_fsc_mutato_writes_is_a_CatalogMutant_minus_the_defaulted_fields()
    {
        var r = Snippets.Collect(Source);
        var written = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, "catalog.json")))!.AsArray();
        await Assert.That(written.Count).IsGreaterThan(0).Because(r.Dump());

        foreach (var row in written.Select(n => n!.AsObject()))
        {
            var read = row.Deserialize<CatalogMutant>()!;
            var reserialized = JsonSerializer.SerializeToNode(read)!.AsObject();

            var defaulted = LeftToDefaults.ToDictionary(k => k, k => reserialized[k]?.DeepClone());
            foreach (var k in LeftToDefaults)
            {
                reserialized.Remove(k);
            }

            await Assert.That(row.Select(p => p.Key)).IsEquivalentTo(reserialized.Select(p => p.Key))
                .Because($"fsc-mutato's catalog fields differ from CatalogMutant's:\n{row.ToJsonString()}");
            await Assert.That(JsonNode.DeepEquals(row, reserialized)).IsTrue()
                .Because($"a field fsc-mutato writes does not read back as CatalogMutant's:\n{row.ToJsonString()}");
            await Assert.That(defaulted.Values.All(v => v is null || v.GetValueKind() is JsonValueKind.False))
                .IsTrue().Because("a field fsc-mutato leaves out must read as its default");
        }
    }

    [Test]
    public async Task The_fields_fsc_mutato_leaves_out_have_defaults()
    {
        var parameters = typeof(CatalogMutant).GetConstructors().Single().GetParameters();
        foreach (var name in LeftToDefaults)
        {
            await Assert.That(parameters.Single(p => p.Name == name).HasDefaultValue).IsTrue();
        }
    }
}
