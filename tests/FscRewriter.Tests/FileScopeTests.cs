using System.Text.Json;
using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// --files and --exclude-files on the F# front-end. An F# run scoped to one file must instrument only that
/// file, not print a scope it never applied. These pin the glob semantics (csc-mutato's
/// FileGlobMatches, glob-for-glob) and, through the wrapper binary, the whole wire:
/// env key → wrapper record → RewriteCore scope.
/// </summary>
public class FileScopeTests
{
    private const string ExtraName = "Extra.fs";

    private const string Extra = """
        namespace Probe

        module Extra =
            let plus (a: int) (b: int) = a + b
        """;

    private const string Main = """
        namespace Probe

        module Main =
            let minus (a: int) (b: int) = a - b
        """;

    private static IReadOnlyList<string> Files(IEnumerable<CatalogMutant> catalog) =>
        catalog.Select(m => Path.GetFileName(m.File)).Distinct().Order().ToList();

    [Test]
    public async Task Unscoped_run_catalogues_both_files()
    {
        // The control the scoped assertions lean on: with no glob set, both files carry a
        // candidate — so "only one file catalogued" below can never pass vacuously.
        var r = Snippets.Collect(Main, extraSources: [(ExtraName, Extra)]);

        await Assert.That(Files(r.Catalog).SequenceEqual([ExtraName, "Snippet.fs"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Files_scope_catalogues_only_the_matching_file()
    {
        var r = Snippets.Collect(Main, fileGlobs: "Snippet.fs", extraSources: [(ExtraName, Extra)]);

        await Assert.That(Files(r.Catalog).SequenceEqual(["Snippet.fs"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Files_scope_matches_a_name_wildcard()
    {
        var r = Snippets.Collect(Main, fileGlobs: "Extra*.fs", extraSources: [(ExtraName, Extra)]);

        await Assert.That(Files(r.Catalog).SequenceEqual([ExtraName])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Files_scope_matching_nothing_writes_an_empty_catalog()
    {
        // Not an error: an all-excluding scope is a pass-through compile with an EMPTY
        // catalog (the "no candidates" outcome), never a missing one.
        var r = Snippets.Collect(Main, fileGlobs: "Nope.fs", extraSources: [(ExtraName, Extra)]);

        await Assert.That(r.Catalog).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Every_source_and_type_is_declared_whatever_the_scope_leaves()
    {
        // The record the CLI checks each selector against: a file --files leaves out, and a type --filter leaves out,
        // are still named, so a selector naming them is an empty scope rather than a miss.
        var r = Snippets.Collect(Main, typeFilter: "Probe.Main", fileGlobs: "Snippet.fs",
            extraSources: [(ExtraName, Extra)]);

        var declared = DeclaredCode.Read(Path.Combine(r.Dir, "catalog.json")) ?? throw new InvalidOperationException(
            r.Dump());
        await Assert.That(declared.Files.Select(Path.GetFileName).Order().SequenceEqual([ExtraName, "Snippet.fs"]))
            .IsTrue().Because(string.Join(", ", declared.Files));
        await Assert.That(declared.Types!.Order().SequenceEqual(["Probe.Extra", "Probe.Main"])).IsTrue()
            .Because(string.Join(", ", declared.Types!));
    }

    private const string Owners = """
        namespace Probe

        module Calc =
            let scale (x: int) =
                let inner y = y + 1
                if x > 3 then inner x else x - 1

        type Box(n: int) =
            let twice = n * 2
            member _.Add(m: int) = n + m + twice
            member val Size = n - 1 with get, set
            interface System.IDisposable with
                member _.Dispose() = ignore (n + 1)

        [<AbstractClass>]
        type Shape() =
            abstract Area: int -> int

        module Tail =
            let (lo, hi) = (let helper v = v * 3 in helper 1), 2
        """;

    [Test]
    public async Task A_mutant_belongs_to_the_outermost_binding_around_it()
    {
        var r = Snippets.Collect(Owners);

        var owners = r.Catalog.Select(m => (m.StartLine, m.Owner)).Distinct().ToList();
        // inner is scale's: a selector names the binding a reader sees, as C# names a lambda's member.
        await Assert.That(r.Catalog.Where(m => m.StartLine is 5 or 6).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "Probe.Calc.scale" }).Because(string.Join("; ", owners));
        await Assert.That(r.Catalog.Where(m => m.StartLine == 10).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "Probe.Box.Add" }).Because(string.Join("; ", owners));
        await Assert.That(r.Catalog.Where(m => m.StartLine == 9).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "Probe.Box.twice" }).Because(string.Join("; ", owners));
        // An auto-property's initializer is the property's, an interface member's body the member's.
        await Assert.That(r.Catalog.Where(m => m.StartLine == 11).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "Probe.Box.Size" }).Because(string.Join("; ", owners));
        await Assert.That(r.Catalog.Where(m => m.StartLine == 13).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "Probe.Box.Dispose" }).Because(string.Join("; ", owners));
        // A local in no member's binding is no member: such a mutant is selected by its type alone.
        await Assert.That(r.Catalog.Where(m => m.StartLine == 20).Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new string?[] { null }).Because(string.Join("; ", owners));
        // MethodName keeps its own attribution: the mutant handle and the run history key on it.
        var methods = string.Join("; ", r.Catalog.Select(m => $"{m.StartLine} {m.MethodName}"));
        await Assert.That(r.Catalog.Where(m => m.StartLine == 5).Select(m => m.MethodName).Distinct())
            .IsEquivalentTo(new[] { "inner" }).Because(methods);
        await Assert.That(r.Catalog.Where(m => m.StartLine == 11).Select(m => m.MethodName).Distinct())
            .DoesNotContain("Size").Because(methods);
    }

    [Test]
    public async Task Under_a_filter_the_members_of_the_types_it_reaches_are_declared()
    {
        var r = Snippets.Collect(Owners, typeFilter: "Probe.Box.Add,Probe.Shape.Area");

        var declared = DeclaredCode.Read(Path.Combine(r.Dir, "catalog.json")) ?? throw new InvalidOperationException(
            r.Dump());
        // An interface's members, implemented in the type, and an abstract member, which has no code.
        await Assert.That(declared.Members!.Order(StringComparer.Ordinal).SequenceEqual([
                "Probe.Box.Add",
                "Probe.Box.Dispose",
                "Probe.Box.Size",
                "Probe.Box.twice",
                "Probe.Shape.Area"
            ]))
            .IsTrue().Because(string.Join(", ", declared.Members!));
    }

    [Test]
    public async Task A_signature_file_is_a_declared_source()
    {
        // --files Snippet.fsi names a file in the compile: an empty scope, not a miss.
        var r = Snippets.Collect(Main, signature: """
            namespace Probe

            module Main =
                val minus: int -> int -> int
            """);

        var declared = DeclaredCode.Read(Path.Combine(r.Dir, "catalog.json")) ?? throw new InvalidOperationException(
            r.Dump());
        await Assert.That(declared.Files.Select(Path.GetFileName).Order().SequenceEqual(["Snippet.fs", "Snippet.fsi"]))
            .IsTrue().Because(string.Join(", ", declared.Files));
    }

    [Test]
    public async Task Without_a_filter_no_types_are_declared()
    {
        var r = Snippets.Collect(Main, extraSources: [(ExtraName, Extra)]);

        var declared = DeclaredCode.Read(Path.Combine(r.Dir, "catalog.json")) ?? throw new InvalidOperationException(
            r.Dump());
        await Assert.That(declared.Types).IsNull();
        await Assert.That(declared.Files).Count().IsEqualTo(2);
    }

    [Test]
    public async Task Exclude_files_leaves_the_matching_file_out_and_counts_it()
    {
        var r = Snippets.Collect(Main, excludeFileGlobs: "Extra*.fs", extraSources: [(ExtraName, Extra)]);

        await Assert.That(Files(r.Catalog).SequenceEqual(["Snippet.fs"])).IsTrue().Because(r.Dump());
        var recovery = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        await Assert.That(recovery.ExcludedCount(Exclusions.ExcludeFiles, Exclusions.File)).IsEqualTo(1)
            .Because(r.Dump());
    }

    [Test]
    public async Task Exclude_files_wins_over_files()
    {
        var r = Snippets.Collect(Main, fileGlobs: "*.fs", excludeFileGlobs: ExtraName,
            extraSources: [(ExtraName, Extra)]);

        await Assert.That(Files(r.Catalog).SequenceEqual(["Snippet.fs"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Exclude_files_counts_only_files_the_scope_would_have_mutated()
    {
        // --files already leaves Extra.fs out, so only Snippet.fs counts as excluded.
        var r = Snippets.Collect(Main, fileGlobs: "Snippet.fs", excludeFileGlobs: "*.fs",
            extraSources: [(ExtraName, Extra)]);

        await Assert.That(r.Catalog).IsEmpty().Because(r.Dump());
        var recovery = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        await Assert.That(recovery.ExcludedCount(Exclusions.ExcludeFiles, Exclusions.File)).IsEqualTo(1)
            .Because(r.Dump());
    }

    [Test]
    public async Task MUTATO_EXCLUDE_FILES_scopes_the_wrapper_binary()
    {
        var (exit, output, log, catalog, recovery) = Snippets.RunWrapper(Main, excludeFileGlobs: ExtraName,
            extraSources: [(ExtraName, Extra)]);

        await Assert.That(exit).IsEqualTo(0).Because(output);
        var rows = JsonSerializer.Deserialize<List<CatalogMutant>>(catalog)!;
        await Assert.That(Files(rows).SequenceEqual(["Snippet.fs"])).IsTrue()
            .Because(string.Join("\n", log));
        await Assert.That(recovery!.ExcludedCount(Exclusions.ExcludeFiles, Exclusions.File)).IsEqualTo(1)
            .Because(string.Join("\n", log));
    }

    [Test]
    public async Task MUTATO_FILES_scopes_the_wrapper_binary()
    {
        // Through fsc-mutato itself, with the scope travelling as the CLI writes it — the
        // defect was precisely this wire: the field was carried and never read.
        var (exit, output, log, catalog, _) = Snippets.RunWrapper(Main, fileGlobs: "Snippet.fs",
            extraSources: [(ExtraName, Extra)]);

        await Assert.That(exit).IsEqualTo(0).Because(output);
        var rows = JsonSerializer.Deserialize<List<CatalogMutant>>(catalog)!;
        await Assert.That(Files(rows).SequenceEqual(["Snippet.fs"])).IsTrue()
            .Because(string.Join("\n", log));
    }
}
