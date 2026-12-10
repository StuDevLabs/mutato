using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// A declaration marked <c>[ExcludeFromCodeCoverage]</c> gets no mutants, nor does anything
/// inside it: nested types, initializers, accessors, local functions and lambdas. The author
/// has declared the code out of the suite's scope, coverage tools already leave it out, and
/// Stryker.NET skips it by default, so a migrated repo would otherwise gain survivors it had
/// triaged away (FlatSharp, docs/REALWORLD-FLATSHARP.md). The attribute is resolved through
/// the declared symbol: one part of a partial type excludes every part, and a user type that
/// only shares the name excludes nothing.
/// </summary>
public class ExcludeFromCodeCoverageTests
{
    private const string Source = """
        using System;
        using System.Diagnostics.CodeAnalysis;

        namespace Scoped
        {
            public class Members
            {
                private int _n = 2;

                public int Kept(int x) => x + _n;

                [ExcludeFromCodeCoverage]
                public int Method(int x)
                {
                    int Local(int y) => y * 2;
                    Func<int, bool> even = v => v % 2 == 0;
                    return even(x) ? Local(x) + 1 : x - 1;
                }

                [ExcludeFromCodeCoverage]
                public Members(int n)
                {
                    _n = n + 1;
                }

                public Members() { }

                [ExcludeFromCodeCoverage]
                public int Property
                {
                    get => _n * 3;
                    set => _n = value - 1;
                }

                public int Accessors
                {
                    [ExcludeFromCodeCoverage]
                    get => _n * 4;
                    set => _n = value + 4;
                }

                [ExcludeFromCodeCoverageAttribute]
                public bool LongName() => _n > 1;

                [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "debug aid")]
                public bool Qualified() => _n < 5 && _n != 3;

                public int WithExcludedLocal(int x)
                {
                    [ExcludeFromCodeCoverage]
                    int Helper(int y) => y - 7;
                    return Helper(x) + 1;
                }

                [ExcludeFromCodeCoverage]
                public event EventHandler? Changed
                {
                    add { _n++; }
                    remove { _n--; }
                }

                [ExcludeFromCodeCoverage]
                public event Func<int, int>? FieldLike = x => x + 1;
            }

            [ExcludeFromCodeCoverage]
            public class WholeType
            {
                private static readonly int Seed = 3 * 7;
                public int Value { get; } = Seed + 1;
                public int Twice(int x) => x * 2;

                public class Nested
                {
                    public bool Check(int x) => x > Seed;
                }
            }

            [ExcludeFromCodeCoverage]
            public struct WholeStruct
            {
                public int Half(int x) => x / 2;
            }

            [ExcludeFromCodeCoverage]
            public record WholeRecord(int A)
            {
                public int Next() => A + 1;
            }

            // the attribute on one part excludes the type, so every part is skipped
            [ExcludeFromCodeCoverage]
            public partial class Split
            {
            }

            public partial class Split
            {
                public int OtherPart(int x) => x - 3;
            }

            // the attribute on a partial member's defining part covers its implementation
            public partial class PartialMembers
            {
                [ExcludeFromCodeCoverage]
                public partial int Method(int x);

                [ExcludeFromCodeCoverage]
                public partial int Property { get; }

                public partial int Accessor { [ExcludeFromCodeCoverage] get; }
            }

            public partial class PartialMembers
            {
                private int _n = 1;

                public partial int Method(int x) => x * 5;

                public partial int Property => _n + 6;

                public partial int Accessor => _n - 8;

                public int Kept(int x) => x + 2;
            }
        }

        namespace LookAlike
        {
            [AttributeUsage(AttributeTargets.All)]
            public sealed class ExcludeFromCodeCoverageAttribute : Attribute
            {
            }

            public class User
            {
                // a user attribute that only shares the name is no declaration of intent
                [ExcludeFromCodeCoverage]
                public int Mutated(int x) => x + 9;
            }
        }
        """;

    [Test]
    public async Task Nothing_inside_an_excluded_declaration_is_mutated()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        var excludedTypes = new[] { "WholeType", "Nested", "WholeStruct", "WholeRecord", "Split" };
        var leaked = r.Catalog.Where(m =>
                excludedTypes.Any(t => m.DeclaringType.EndsWith(t, StringComparison.Ordinal))
                || (m.DeclaringType.EndsWith("PartialMembers", StringComparison.Ordinal)
                    && m.MethodName is not ("Kept" or ".ctor"))
                || (m.DeclaringType.EndsWith("Members", StringComparison.Ordinal)
                    && m.MethodName is not ("Kept" or "set_Accessors" or "WithExcludedLocal" or ".ctor")))
            .ToArray();
        await Assert.That(leaked).IsEmpty().Because(r.Dump());

        // the excluded constructor is skipped; its sibling has nothing to mutate, so any
        // .ctor mutant would be the excluded one's
        await Assert.That(r.In(".ctor").Where(m => m.DeclaringType.EndsWith("Members", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Siblings_of_an_excluded_declaration_are_still_mutated()
    {
        var r = Snippets.Rewrite(Source);

        foreach (var method in new[] { "Kept", "set_Accessors", "Mutated" })
        {
            await Assert.That(r.In(method)).IsNotEmpty().Because($"{method}\n{r.Dump()}");
        }

        // the enclosing method keeps its own `+ 1`; only the excluded local function is skipped
        await Assert.That(r.In("WithExcludedLocal").Select(m => m.Replacement))
            .Contains("Helper(x) - 1").Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Replacement.Contains("y + 7", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
    }

    // Counter has no other part and no mutant left: it is the file the attribute empties. Split's two parts are in
    // two files and are one type.
    private static readonly Dictionary<string, string> Counted = new()
    {
        ["Counter.cs"] = """
            using System.Diagnostics.CodeAnalysis;

            namespace Counted;

            [ExcludeFromCodeCoverage]
            public sealed class Counter
            {
                public int Calls;

                public void Touch()
                {
                    if (Calls < 10)
                    {
                        Calls++;
                    }
                }

                public class Inner
                {
                    public int Back(int x) => x - 1;
                }
            }
            """,
        ["Split.cs"] = """
            using System.Diagnostics.CodeAnalysis;

            namespace Counted;

            [ExcludeFromCodeCoverage]
            public partial class Split
            {
                public int One(int x) => x * 2;
            }
            """,
        ["Split.Other.cs"] = """
            namespace Counted;

            public partial class Split
            {
                public int Two(int x) => x * 3;
            }
            """,
        ["Members.cs"] = """
            using System;
            using System.Diagnostics;
            using System.Diagnostics.CodeAnalysis;

            namespace Counted;

            public class Members
            {
                private int _n = 1;

                [ExcludeFromCodeCoverage]
                public int Skipped(int x) => x + _n;

                [ExcludeFromCodeCoverage]
                public int Property => _n + 4;

                public int Kept(int x)
                {
                    Debug.Assert(x > 0);
                    return x + 5;
                }

                public void Throws(string s)
                {
                    ArgumentNullException.ThrowIfNull(s);
                    Helpers.Fail(s.Length > 2);
                }
            }

            public static class Helpers
            {
                public static void Fail(bool b) { }
            }
            """,
    };

    /// <summary>The recovery record counts what was left out on purpose, a type once however many parts it has and
    /// whether or not its file has a mutant left, so a run left with none can say why.</summary>
    [Test]
    public async Task The_recovery_record_counts_what_was_excluded()
    {
        var r = Snippets.Rewrite(Counted, ignoreMethods: ["Helpers.Fail"]);

        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Type)).IsEqualTo(2)
            .Because(r.Dump());
        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Member)).IsEqualTo(2)
            .Because(r.Dump());
        await Assert.That(Count(r, Exclusions.IgnoreMethods, Exclusions.Call)).IsEqualTo(1).Because(r.Dump());
        await Assert.That(Count(r, Exclusions.Invariant, Exclusions.Call)).IsEqualTo(2).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.File.EndsWith("Counter.cs", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_type_filter_counts_only_what_it_would_have_mutated()
    {
        var r = Snippets.Rewrite(Counted, typeFilter: t => t == "Counted.Members",
            ignoreMethods: ["Helpers.Fail"]);

        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Type)).IsEqualTo(0)
            .Because(r.Dump());
        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Member)).IsEqualTo(2)
            .Because(r.Dump());
        await Assert.That(Count(r, Exclusions.IgnoreMethods, Exclusions.Call)).IsEqualTo(1).Because(r.Dump());
    }

    [Test]
    public async Task A_filter_on_a_nested_type_counts_the_excluded_type_around_it()
    {
        var r = Snippets.Rewrite(Counted, typeFilter: t => t == "Counted.Counter.Inner");

        await Assert.That(r.Catalog).IsEmpty().Because(r.Dump());
        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Type)).IsEqualTo(1)
            .Because(r.Dump());
    }

    /// <summary>A nested type counts only from a file in scope: the excluded part in Outer.cs holds no Inner, and
    /// the part that does is outside --files.</summary>
    [Test]
    public async Task A_nested_type_in_a_part_outside_files_is_not_counted()
    {
        var sources = new Dictionary<string, string>
        {
            ["Outer.cs"] = """
                using System.Diagnostics.CodeAnalysis;

                namespace Ns;

                [ExcludeFromCodeCoverage]
                public partial class Outer
                {
                    public int A(int x) => x + 1;
                }
                """,
            ["Outer.Other.cs"] = """
                namespace Ns;

                public partial class Outer
                {
                    public class Inner
                    {
                        public int B(int x) => x - 1;
                    }
                }
                """,
        };

        var outOfScope = Snippets.Rewrite(sources, typeFilter: t => t == "Ns.Outer.Inner", scopeFiles: ["Outer.cs"]);
        await Assert.That(Count(outOfScope, Exclusions.ExcludeFromCodeCoverage, Exclusions.Type)).IsEqualTo(0)
            .Because(outOfScope.Dump());

        var inScope = Snippets.Rewrite(sources, typeFilter: t => t == "Ns.Outer.Inner");
        await Assert.That(Count(inScope, Exclusions.ExcludeFromCodeCoverage, Exclusions.Type)).IsEqualTo(1)
            .Because(inScope.Dump());
    }

    /// <summary>Each excluded member counts once: both events of one declaration, two local functions that share a
    /// signature in different methods, and a partial property whose getter carries the attribute on one part.</summary>
    [Test]
    public async Task Each_excluded_member_counts_once_however_it_is_declared()
    {
        var r = Snippets.Rewrite("""
            using System;
            using System.Diagnostics.CodeAnalysis;

            namespace Shapes;

            public partial class Holder
            {
                private int _n = 1;

                [ExcludeFromCodeCoverage]
                public event EventHandler? A, B;

                public int First(int x)
                {
                    [ExcludeFromCodeCoverage]
                    int Helper(int y) => y + 1;
                    return Helper(x) * 2;
                }

                public int Second(int x)
                {
                    [ExcludeFromCodeCoverage]
                    int Helper(int y) => y + 1;
                    return Helper(x) * 3;
                }

                public partial int Accessor { [ExcludeFromCodeCoverage] get; }
            }

            public partial class Holder
            {
                public partial int Accessor => _n - 8;
            }
            """);

        await Assert.That(Count(r, Exclusions.ExcludeFromCodeCoverage, Exclusions.Member)).IsEqualTo(5)
            .Because(r.Dump());
    }

    [Test]
    public async Task A_target_with_nothing_excluded_records_nothing()
    {
        var r = Snippets.Rewrite("""
            namespace Plain;

            public class Calc
            {
                public int Add(int a, int b) => a + b;
            }
            """);

        await Assert.That(r.Recovery.Excluded).IsEmpty().Because(r.Dump());
    }

    private static int Count(Rewritten r, string reason, string kind) =>
        r.Recovery.Excluded.Where(x => x.Reason == reason && x.Kind == kind).Sum(x => x.Count);
}
