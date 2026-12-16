using Mutato;
using Mutato.Cli.Records;
using Mutato.Cli.Scope;

namespace Cli.Tests;

/// <summary>
/// The zero-match guard and line ranges on <c>--files</c> (ADR 0005): every selector names something in the code or
/// stops the run, and a range takes the mutants whose span overlaps it.
/// </summary>
public class ScopeSelectorTests
{
    private static readonly SelectorGuard.Origin Flags = new(false, false);

    private static SelectorGuard.Declared Target(string name, string[] files, string[]? types = null) =>
        new(name, new DeclaredCode(files, types));

    private static readonly SelectorGuard.Declared ByteSizeLib = Target("ByteSizeLib",
        ["/repo/src/ByteSizeLib/ByteSize.cs", "/repo/src/ByteSizeLib/BinaryByteSize.cs"],
        ["ByteSizeLib.ByteSize", "ByteSizeLib.ByteSize.Units", "ByteSizeLib.ByteSizeTypeConverter",
            "ByteSizeLib.EnumerableExtensions<T>"]);

    [Test]
    [Arguments("src/Foo.cs:400-420", "src/Foo.cs", 400, 420)]
    [Arguments("Foo.cs:57", "Foo.cs", 57, 57)]
    [Arguments("**/Retry/*.cs", "**/Retry/*.cs", 1, int.MaxValue)]
    [Arguments(@"C:\src\Foo.cs:3-4", @"C:\src\Foo.cs", 3, 4)]
    [Arguments("weird:name.cs", "weird:name.cs", 1, int.MaxValue)]
    public async Task Only_a_trailing_line_or_line_range_is_a_range(string entry, string glob, int from, int to)
    {
        var s = FileSelector.Parse(entry);

        await Assert.That(s.Glob).IsEqualTo(glob);
        await Assert.That(s.From).IsEqualTo(from);
        await Assert.That(s.To).IsEqualTo(to);
        await Assert.That(s.Entry).IsEqualTo(entry);
    }

    [Test]
    public async Task A_range_takes_the_mutants_whose_span_overlaps_it()
    {
        var selectors = FileSelector.Split("src/Foo.cs:10-20,Bar.cs");

        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 20, 20)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 5, 10)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 8, 30)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 21, 22)).IsFalse();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Foo.cs", 1, 9)).IsFalse();
        // An entry without a range takes every line of its files.
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Bar.cs", 900, 900)).IsTrue();
        await Assert.That(FileSelector.InScope(selectors, "/repo/src/Baz.cs", 15, 15)).IsFalse();
        await Assert.That(FileSelector.InScope([], "/repo/src/Baz.cs", 15, 15)).IsTrue();
    }

    [Test]
    public async Task The_front_ends_get_the_globs_without_their_ranges()
    {
        // Moving a range doesn't change what is compiled, so it mustn't bust the instrument cache.
        await Assert.That(FileSelector.Globs("src/Foo.cs:10-20,src/Foo.cs:40,Bar.cs")).IsEqualTo("src/Foo.cs,Bar.cs");
        await Assert.That(FileSelector.Globs(null)).IsNull();
    }

    [Test]
    [Arguments("Foo.cs:0", "lines count from 1")]
    [Arguments("Foo.cs:0-2147483647", "lines count from 1")]
    [Arguments("Foo.cs:20-10", "ends before it starts")]
    [Arguments("Foo.cs:2147483648-2147483647", "too large")]
    public async Task A_range_that_names_no_line_is_refused(string entry, string problem)
    {
        await Assert.That(FileSelector.Parse(entry).Problem()).Contains(problem);
        await Assert.That(FileSelector.Parse("Foo.cs:10-20").Problem()).IsNull();
    }

    [Test]
    public async Task Each_filter_entry_must_name_a_type_or_namespace_on_its_own()
    {
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize,ByteSizeLib.Bytesize", null, [ByteSizeLib], Flags);

        // The entry that matches doesn't hide the one that doesn't.
        await Assert.That(misses).Count().IsEqualTo(1);
        await Assert.That(misses[0]).IsEqualTo(
            "--filter entry 'ByteSizeLib.Bytesize' names no type or namespace in ByteSizeLib. "
            + "Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task A_comma_inside_brackets_is_not_an_entry_separator()
    {
        await Assert.That(TypeFilter.Split("Ns.Map<TKey, TValue>, Ns.U ,,Ns.W"))
            .IsEquivalentTo(new[] { "Ns.Map<TKey, TValue>", "Ns.U", "Ns.W" });
        await Assert.That(SelectorGuard.Misses("ByteSizeLib.EnumerableExtensions<T, U>", null, [ByteSizeLib], Flags))
            .IsEmpty();
    }

    [Test]
    public async Task Namespaces_types_nested_types_and_generic_types_all_count_as_named()
    {
        await Assert.That(SelectorGuard.Misses(
                "ByteSizeLib,ByteSizeLib.ByteSize.Units,ByteSizeLib.EnumerableExtensions", null, [ByteSizeLib], Flags))
            .IsEmpty();
    }

    [Test]
    public async Task A_member_shaped_entry_points_at_its_type()
    {
        var misses = SelectorGuard.Misses("ByteSizeLib.ByteSize.Clamp", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task A_short_type_name_suggests_its_full_name()
    {
        var misses = SelectorGuard.Misses("ByteSize", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).EndsWith("Did you mean ByteSizeLib.ByteSize?");
    }

    [Test]
    public async Task Nothing_near_is_suggested_from_nothing()
    {
        var misses = SelectorGuard.Misses("Completely.Unrelated", null, [ByteSizeLib], Flags);

        await Assert.That(misses.Single()).DoesNotContain("Did you mean");
    }

    [Test]
    public async Task Each_files_entry_must_match_a_source_file_and_says_where_it_came_from()
    {
        var misses = SelectorGuard.Misses(null, "Nope*.cs,ByteSize.cs,BinaryBytSize.cs", [ByteSizeLib],
            new SelectorGuard.Origin(false, FilesFromConfig: true));

        await Assert.That(misses).Count().IsEqualTo(2);
        await Assert.That(misses[0]).IsEqualTo(
            "the config's files entry 'Nope*.cs' matches no source file of ByteSizeLib.");
        await Assert.That(misses[1]).StartsWith("the config's files entry 'BinaryBytSize.cs' matches no source file");
        await Assert.That(misses[1]).EndsWith("BinaryByteSize.cs?");
    }

    [Test]
    public async Task A_range_past_the_end_of_every_file_it_matches_is_a_miss()
    {
        int? Lines(string path) => path.EndsWith("ByteSize.cs", StringComparison.Ordinal) ? 687 : 147;

        await Assert.That(SelectorGuard.Misses(null, "ByteSize.cs:400-420", [ByteSizeLib], Flags, Lines)).IsEmpty();
        var misses = SelectorGuard.Misses(null, "ByteSize.cs:900-910", [ByteSizeLib], Flags, Lines);
        await Assert.That(misses.Single()).Contains("starts past the end of every file it matches");
        await Assert.That(misses.Single()).Contains("has 687 lines");
        // A range that fits one of the files a glob matches names lines in it.
        await Assert.That(SelectorGuard.Misses(null, "*.cs:600", [ByteSizeLib], Flags, Lines)).IsEmpty();
    }

    [Test]
    public async Task With_several_targets_an_entry_must_name_something_in_one_of_them()
    {
        var other = Target("Other", ["/repo/src/Other/Thing.cs"], ["Other.Thing"]);

        await Assert.That(SelectorGuard.Misses("Other.Thing,ByteSizeLib", "Thing.cs,ByteSize.cs", [ByteSizeLib, other],
            Flags)).IsEmpty();
        await Assert.That(SelectorGuard.Misses("Other.Thingy", null, [ByteSizeLib, other], Flags).Single())
            .Contains("in ByteSizeLib or Other");
    }

    [Test]
    public async Task A_target_that_recorded_no_types_leaves_the_filter_unchecked()
    {
        // A record without types can't tell a miss: the entry may name that target's code.
        var untyped = Target("Other", ["/repo/src/Other/Thing.cs"]);

        await Assert.That(SelectorGuard.Misses("Other.Thing", null, [ByteSizeLib, untyped], Flags)).IsEmpty();
    }

    [Test]
    public async Task A_recheck_keeps_the_runs_file_entries_that_match_its_mutants_ranges_and_all()
    {
        var repo = Path.Combine(Path.GetTempPath(), "mutato-recheck-" + Guid.NewGuid().ToString("N"));
        string[] args = ["run", "--files", $"{repo}/src/Foo.cs:10-20,Bar.cs", "--files=*.cs:5"];

        // Each file by its own path, with each range an entry of the run names it under, absolute or a glob.
        await Assert.That(MutantQueries.RecheckFiles(args, ["src/Foo.cs", "src/Qux.cs"], repo))
            .IsEqualTo("src/Foo.cs:10-20,src/Foo.cs:5-5,src/Qux.cs:5-5");
        // An entry without a range takes the whole file.
        await Assert.That(MutantQueries.RecheckFiles(args, ["src/Bar.cs"], repo)).IsEqualTo("src/Bar.cs");
        await Assert.That(MutantQueries.RecheckFiles(["run", "--since", "main"], ["src/Foo.cs", "src/Foo.cs"], repo))
            .IsEqualTo("src/Foo.cs");
    }

    [Test]
    public async Task A_recheck_keeps_the_ranges_the_config_named()
    {
        var repo = Path.Combine(Path.GetTempPath(), "mutato-recheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, ".mutato"));
        try
        {
            File.WriteAllText(Path.Combine(repo, ".mutato", "config.json"), """{ "files": ["Foo.cs:10-20"] }""");

            await Assert.That(MutantQueries.RecheckFiles(["run"], ["src/Foo.cs"], repo)).IsEqualTo("src/Foo.cs:10-20");
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }
}
