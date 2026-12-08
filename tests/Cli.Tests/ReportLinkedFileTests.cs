using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #857: a source file compiled into several targets (XenoAtom.Interop links <c>UTF8Marshaler.cs</c> into every binding
/// assembly) has the same file, line and operator once per target. The Stryker JSON keys files by path, so each row
/// names its target: a <c>target</c> field on every mutant of a run with several (the schema allows extra fields), and,
/// for a linked file, in the <c>description</c> a viewer shows. The HTML lists each target's files under it already
/// (ADR 0002).
/// </summary>
public class ReportLinkedFileTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-report-linked-").FullName;

    [After(Test)]
    public void Cleanup() => Directory.Delete(dir, recursive: true);

    Mutant Sourced(int id, string file)
    {
        var src = Path.Combine(dir, file);
        if (!File.Exists(src))
        {
            File.WriteAllText(src, "    bool Empty(string s) => s == null;\n");
        }
        return new Mutant
        {
            Id = id,
            DeclaringType = "M",
            MethodName = "Empty",
            Operator = "Equality",
            Symbol = "==  ->  !=",
            Replacement = "s != null",
            Source = new SourceInfo(src, 1, 33, 1, 42, "    bool Empty(string s) => s == null;"),
        };
    }

    static List<JsonNode> Mutants(JsonNode report, string file) =>
        [.. report["files"]!.AsObject().Single(f => f.Key.EndsWith(file)).Value!["mutants"]!.AsArray()!.Select(m => m!)];

    [Test]
    public async Task A_linked_files_rows_name_their_target()
    {
        // UTF8Marshaler.cs in two binding assemblies; Own.cs in one.
        var catalog = new[] { Sourced(1, "UTF8Marshaler.cs"), Sourced(2, "UTF8Marshaler.cs"), Sourced(3, "Own.cs") };
        var target = new Dictionary<int, string>
        {
            [1] = "Interop.libdrm.dll",
            [2] = "Interop.zlib.dll",
            [3] = "Interop.zlib.dll"
        };
        var ledger = new VerdictLedger();
        foreach (var m in catalog)
        {
            ledger.Record(m.Id, MutantStatus.Survived);
        }

        var json = JsonNode.Parse(ReportSchema.BuildReport(ledger.Snapshot(catalog), targetOf: m => target[m.Id]))!;

        var linked = Mutants(json, "UTF8Marshaler.cs");
        await Assert.That(linked.Select(m => m["target"]!.GetValue<string>()))
            .IsEquivalentTo(["Interop.libdrm.dll", "Interop.zlib.dll"]);
        await Assert.That(linked.Select(m => m["description"]!.GetValue<string>())).IsEquivalentTo(
            ["==  ->  != (in Interop.libdrm.dll)", "==  ->  != (in Interop.zlib.dll)"]);
        // A file in one target carries the field, and keeps its description as it was.
        var own = Mutants(json, "Own.cs").Single();
        await Assert.That(own["target"]!.GetValue<string>()).IsEqualTo("Interop.zlib.dll");
        await Assert.That(own["description"]!.GetValue<string>()).IsEqualTo("==  ->  !=");
    }

    [Test]
    public async Task A_run_with_one_target_names_none()
    {
        var catalog = new[] { Sourced(1, "Own.cs") };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed);

        var json = JsonNode.Parse(ReportSchema.BuildReport(ledger.Snapshot(catalog)))!;

        var only = Mutants(json, "Own.cs").Single();
        await Assert.That(only["target"]).IsNull();
        await Assert.That(only["description"]!.GetValue<string>()).IsEqualTo("==  ->  !=");
    }
}
