using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init`'s report on `// Stryker disable` comments (#466). mutato doesn't read them;
/// init names the tool-neutral equivalent, [ExcludeFromCodeCoverage], when a region is exactly
/// whole declarations that can take it, and says why not otherwise.
/// </summary>
public class StrykerCommentsTests
{
    [Test]
    public async Task A_region_around_one_declaration_maps_to_the_attribute_with_its_reason()
    {
        // fennecs' JobPool (src/fennecs/pools/JobPool.cs)
        var regions = StrykerComments.Scan(
            """
            public static class JobPool<T> where T : new()
            {
                private static readonly System.Collections.Concurrent.ConcurrentBag<T> Pool = [];

                // Stryker disable all : prefill is a tuning optimization, not behavior
                static JobPool()
                {
                    for (var i = 0; i < 32; i++) Pool.Add(new T());
                }
                // Stryker restore all

                public static T Rent() => Pool.TryTake(out var job) ? job : new T();
            }
            """);

        await Assert.That(regions).HasSingleItem();
        var r = regions[0];
        await Assert.That(r.Line).IsEqualTo(5);
        await Assert.That(r.Why).IsNull();
        await Assert.That(r.Declarations).IsEquivalentTo(["JobPool's static constructor"]);
        await Assert.That(r.Attribute)
            .IsEqualTo("[ExcludeFromCodeCoverage(Justification = \"prefill is a tuning optimization, not behavior\")]");
    }

    [Test]
    public async Task Once_before_a_declaration_and_a_region_of_several_map_to_each()
    {
        var regions = StrykerComments.Scan(
            """
            namespace N;

            class C
            {
                // Stryker disable once all
                int A(int x) => x + 1;

                // stryker disable all
                int B(int x) => x - 1;
                int P => 3 * 2;
                // stryker restore all

                int Kept(int x) => x * 2;
            }
            """);

        await Assert.That(regions.Count).IsEqualTo(2);
        await Assert.That(regions[0].Once).IsTrue();
        await Assert.That(regions[0].Declarations).IsEquivalentTo(["C.A"]);
        await Assert.That(regions[0].Attribute).IsEqualTo("[ExcludeFromCodeCoverage]");
        await Assert.That(regions[1].Declarations).IsEquivalentTo(["C.B", "C.P"]);
    }

    [Test]
    public async Task Regions_with_no_equivalent_say_why()
    {
        var regions = StrykerComments.Scan(
            """
            class C
            {
                int _n;

                void Part(int x)
                {
                    // Stryker disable all : tuning
                    _n = x + 1;
                    // Stryker restore all
                    _n++;
                }

                void Statement(int x)
                {
                    // Stryker disable once Arithmetic
                    _n = x * 2;
                }

                // Stryker disable Equality,Boolean : flags
                bool Only(int x) => x == 2;
                // Stryker restore Equality,Boolean

                // Stryker disable all
                static readonly int Seed = 3 + 4;
                // Stryker restore all

                // Stryker disable all
                // Stryker restore all
            }

            // Stryker disable all
            partial class P
            {
                int A(int x) => x + 1;
            }
            // Stryker restore all

            partial class P
            {
                int B(int x) => x - 1;
            }
            """);

        await Assert.That(regions.Select(r => r.Declarations.Count)).IsEquivalentTo([0, 0, 0, 0, 0, 0]);
        await Assert.That(regions[0].Why).StartsWith("covers part of C.Part");
        await Assert.That(regions[1].Why).StartsWith("applies to one statement in C.Statement");
        await Assert.That(regions[2].Why).StartsWith("disables only Equality,Boolean");
        await Assert.That(regions[2].Reason).IsEqualTo("flags");
        await Assert.That(regions[3].Why).StartsWith("covers a field (C.Seed)");
        await Assert.That(regions[4].Why).IsEqualTo("covers no code");
        await Assert.That(regions[5].Why).StartsWith("covers one part of partial class P");
    }

    [Test]
    public async Task A_region_restored_only_in_part_has_no_equivalent()
    {
        var regions = StrykerComments.Scan(
            """
            class C
            {
                // Stryker disable all
                int A(int x) => x + 1;
                // Stryker restore Boolean
                bool B(int x) => x > 1;
                // Stryker restore all

                // Stryker disable Equality,Boolean
                bool D(int x) => x == 1;
                // Stryker restore boolean, equality
            }
            """);

        await Assert.That(regions.Count).IsEqualTo(2);
        await Assert.That(regions[0].Declarations).IsEmpty();
        await Assert.That(regions[0].Why).StartsWith(
            "is only partly restored (`// Stryker restore Boolean` at line 5)");
        // a restore naming the same mutators in another order and case closes the region
        await Assert.That(regions[1].Why).StartsWith("disables only Equality,Boolean");
    }

    [Test]
    public async Task Top_level_statements_and_enum_members_have_no_equivalent_but_local_functions_do()
    {
        var regions = StrykerComments.Scan(
            """
            // Stryker disable all
            var n = args.Length + 1;
            // Stryker restore all

            System.Console.WriteLine(Twice(n));

            // Stryker disable all
            static int Twice(int x) => x * 2;
            // Stryker restore all

            enum E
            {
                // Stryker disable all
                A = 1 << 2,
                // Stryker restore all
                B,
            }
            """);

        await Assert.That(regions.Count).IsEqualTo(3);
        await Assert.That(regions[0].Why).StartsWith("covers top-level statements");
        await Assert.That(regions[1].Declarations).IsEquivalentTo(["Twice"]);
        await Assert.That(regions[2].Why).StartsWith("covers an enum member (E.A)");
    }

    [Test]
    public async Task A_region_with_no_restore_runs_to_the_end_of_the_file()
    {
        var regions = StrykerComments.Scan(
            """
            class C
            {
                int Kept(int x) => x + 1;

                // Stryker disable all
                int A(int x) => x + 1;
                int B(int x) => x + 2;
            }
            """);

        await Assert.That(regions).HasSingleItem();
        await Assert.That(regions[0].Declarations).IsEquivalentTo(["C.A", "C.B"]);
    }

    [Test]
    public async Task Files_without_stryker_comments_and_build_output_are_skipped()
    {
        await Assert.That(StrykerComments.Scan("class C { int A(int x) => x + 1; }")).IsEmpty();

        var dir = Directory.CreateTempSubdirectory("mutato-stryker-comments-").FullName;
        try
        {
            foreach (var rel in new[] { "A.cs", "Sub/B.cs", "obj/Debug/G.cs", "bin/H.cs", ".git/I.cs", "C.txt" })
            {
                var path = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }

            await Assert.That(StrykerComments.Sources(dir).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')))
                .IsEquivalentTo(["A.cs", "Sub/B.cs"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
