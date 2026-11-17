using System.Text.Json;

namespace FscRewriter.Tests;

/// <summary>
/// --files on the F# front-end (#230). MUTATO_FILES used to be read by csc-mutato only,
/// so an F# run scoped to one file instrumented everything while the CLI printed the
/// scope it never applied — the one debugging tool for a file poisoning a run was a
/// no-op that reported success. These pin the glob semantics (csc-mutato's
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

    private static IReadOnlyList<string> Files(IEnumerable<FsMutant> catalog) =>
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
    public async Task MUTATO_FILES_scopes_the_wrapper_binary()
    {
        // Through fsc-mutato itself, with the scope travelling as the CLI writes it — the
        // defect was precisely this wire: the field was carried and never read.
        var (exit, output, log, catalog, _) = Snippets.RunWrapper(Main, fileGlobs: "Snippet.fs",
            extraSources: [(ExtraName, Extra)]);

        await Assert.That(exit).IsEqualTo(0).Because(output);
        var rows = JsonSerializer.Deserialize<List<FsMutant>>(catalog)!;
        await Assert.That(Files(rows).SequenceEqual(["Snippet.fs"])).IsTrue()
            .Because(string.Join("\n", log));
    }
}
