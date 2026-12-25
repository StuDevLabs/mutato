using System.Text.RegularExpressions;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Disable comments (ADR 0004). A mutant a comment covers is in the catalog with the comment's reason and gets no arm, so
/// the report can list it as Ignored and no run tests it. <c>// Stryker …</c> reads as Stryker.NET 5.2 reads it: a
/// comment applies to the node after it, a region ends with its block or member, and each <c>disable</c> replaces what
/// is disabled. <c>// mutation …</c> is mutato's own: an end-of-line comment covers its own statement, a region ends
/// with its braces, and each <c>disable</c> adds to what is disabled. <c>exclude-operators</c> makes no mutant at all.
/// </summary>
public partial class DisableCommentsTests
{
    private const string Stryker = """
        namespace Probe
        {
            public static class S
            {
                private static int _n;

                public static int Once(int a, int b)
                {
                    // Stryker disable once all
                    var x = a + b;
                    var y = a - b;
                    return x * y;
                }

                public static int Region(int a, int b)
                {
                    var x = a + b;
                    // Stryker disable Arithmetic : sums are checked elsewhere
                    var y = a - b;
                    var z = a * b;
                    // Stryker restore all
                    return x / (y + z + 1);
                }

                public static int After(int a, int b) => a % b;

                public static bool Replaces(int a, int b)
                {
                    // Stryker disable Arithmetic
                    // Stryker disable Equality
                    return a + b == b;
                }

                public static int NextLine(int a, int b)
                {
                    var x = a + b; // Stryker disable once all
                    var y = a - b;
                    return x * y;
                }

                public static void Statement(int a)
                {
                    // Stryker disable once Statement
                    Touch(a + 1);
                    Touch(a);
                }

                private static void Touch(int a) => _n = a;
            }
        }
        """;

    private const string Mutation = """
        namespace Probe
        {
            public static class M
            {
                public static int Once(int a, int b)
                {
                    // mutation disable once
                    var x = a + b;
                    var y = a - b;
                    return x * y;
                }

                public static int EndOfLine(int a, int b)
                {
                    var x = a + b; // mutation disable arithmetic: the offset is cosmetic
                    var y = a - b;
                    return x * y;
                }

                public static bool Adds(int a, int b)
                {
                    // mutation disable arithmetic
                    // mutation disable equality
                    var s = a + b;
                    if (s == b)
                    {
                        return true;
                    }

                    // mutation restore
                    return a - b == 0;
                }

                public static int Scoped(int a, int b)
                {
                    if (a > 0)
                    {
                        // mutation disable arithmetic
                        a = a * 2;
                    }

                    return a + b;
                }
            }
        }
        """;

    private const string Warned = """
        namespace Probe
        {
            public static class W
            {
                public static int Unused(int a)
                {
                    // mutation disable linq
                    return a * 2;
                }

                public static int Unknown(int a)
                {
                    // mutation disable statement
                    // Stryker disable frobnicate
                    // mutation restore equality
                    // mutation testing is a technique, not a directive
                    // Stryker was here
                    return a + 1;
                }

                public static int Misplaced(int a)
                {
                    var b = a + 1; // mutation restore
                    return b;
                    // mutation disable once
                }
            }
        }
        """;

    [Test]
    public async Task Stryker_once_covers_the_next_statement_only()
    {
        var r = Snippets.Rewrite(Stryker);

        await Assert.That(Disabled(r, "Once")).IsEquivalentTo(["var x = a + b;"]).Because(r.Dump());
        await Assert.That(r.In("Once").Where(m => m.Disabled is not null).Select(m => m.Disabled!).Distinct())
            .IsEquivalentTo(["Ignored via code comment."]);
    }

    [Test]
    public async Task A_Stryker_region_runs_to_a_restore_and_never_past_its_member()
    {
        var r = Snippets.Rewrite(Stryker);

        await Assert.That(Disabled(r, "Region")).IsEquivalentTo(["var y = a - b;", "var z = a * b;"]).Because(r.Dump());
        await Assert.That(r.In("Region").Where(m => m.Disabled is not null).Select(m => m.Disabled!).Distinct())
            .IsEquivalentTo(["sums are checked elsewhere"]);
        await Assert.That(r.In("After")).IsNotEmpty().Because(r.Dump());
        await Assert.That(Disabled(r, "After")).IsEmpty();
    }

    [Test]
    public async Task A_Stryker_disable_replaces_the_one_before_it()
    {
        var r = Snippets.Rewrite(Stryker);

        var replaces = r.In("Replaces").ToList();
        await Assert.That(replaces.Where(m => m.Category == "Equality").All(m => m.Disabled is not null)).IsTrue()
            .Because(r.Dump());
        await Assert.That(replaces.Where(m => m.Category == "Arithmetic").All(m => m.Disabled is null)).IsTrue()
            .Because(r.Dump());
        await Assert.That(replaces.Any(m => m.Category == "Arithmetic")).IsTrue();
    }

    [Test]
    public async Task A_Stryker_comment_at_the_end_of_a_line_covers_the_line_after_it()
    {
        var r = Snippets.Rewrite(Stryker);

        await Assert.That(Disabled(r, "NextLine")).IsEquivalentTo(["var y = a - b;"]).Because(r.Dump());
    }

    [Test]
    public async Task Strykers_Statement_mutator_is_the_removals()
    {
        var r = Snippets.Rewrite(Stryker);

        var statement = r.In("Statement").ToList();
        await Assert.That(statement.Where(m => m.Disabled is not null).Select(m => (m.Category, m.StartLine)))
            .HasSingleItem().Because(r.Dump());
        var disabled = statement.Single(m => m.Disabled is not null);
        await Assert.That(disabled.Category).IsEqualTo("BlockRemoval");
        await Assert.That(statement.Single(m => m.Category == "Arithmetic").Disabled).IsNull();
        await Assert.That(statement.Count(m => m.Category == "BlockRemoval" && m.Disabled is null)).IsEqualTo(1);
    }

    [Test]
    public async Task Strykers_Equality_and_Logical_split_the_pattern_mutants()
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class P
                {
                    public static bool Eq(object o, int n)
                    {
                        // Stryker disable once Equality
                        return o is string && n is > 0 and < 10;
                    }

                    public static bool Log(object o, int n)
                    {
                        // Stryker disable once Logical
                        return o is string && n is > 0 and < 10;
                    }
                }
            }
            """);

        List<string> Symbols(string member, bool disabled) =>
            [.. r.In(member).Where(m => m.Category == "Pattern" && (m.Disabled is not null) == disabled)
                    .Select(m => m.Symbol).Distinct()];

        await Assert.That(Symbols("Eq", disabled: false)).IsEquivalentTo(["and -> or"]).Because(r.Dump());
        await Assert.That(Symbols("Eq", disabled: true)).IsEquivalentTo(["is -> is not"]).Because(r.Dump());
        await Assert.That(Symbols("Log", disabled: false)).IsEquivalentTo(["is -> is not"]).Because(r.Dump());
        await Assert.That(Symbols("Log", disabled: true)).IsEquivalentTo(["and -> or"]).Because(r.Dump());
    }

    // Stryker.NET's Boolean mutator also negates `if` and `while` conditions (NegateConditionMutator), except `!x`,
    // `==`, `!=` and a bare `is` pattern; its Conditional mutator forces a ternary's condition. mutato forces both.
    private const string Conditions = """
        namespace Probe
        {
            public static class C
            {
                private static int _n;

                public static void If(bool flag, int a)
                {
                    // Stryker disable once Boolean : no means to test this
                    if (flag) _n = a; else _n = -a;
                }

                public static void While(int a)
                {
                    // Stryker disable once Boolean
                    while (a > _n) _n++;
                }

                public static void NotNegated(bool flag, object o, int a)
                {
                    // Stryker disable once Boolean
                    if (!flag) _n = a;
                    // Stryker disable once Boolean
                    if ((a == _n)) _n = 0;
                    // Stryker disable once Boolean
                    if (o is null) _n = 1;
                    // Stryker disable once Boolean
                    do _n++; while (_n < a);
                }

                public static int Ternary(bool flag, int a)
                {
                    // Stryker disable once Boolean
                    return flag ? a : -a;
                }

                public static int TernaryConditional(bool flag, int a)
                {
                    // Stryker disable once Conditional
                    return flag ? a : -a;
                }

                public static void IfConditional(bool flag, int a)
                {
                    // Stryker disable once Conditional
                    if (flag) _n = a; else _n = -a;
                }

                public static void RestoreBoolean(bool flag, int a)
                {
                    // Stryker disable all
                    // Stryker restore Boolean
                    if (flag) _n = a; else _n = -a;
                }
            }
        }
        """;

    [Test]
    public async Task Strykers_Boolean_covers_the_forced_if_and_while_conditions_it_would_negate()
    {
        var r = Snippets.Rewrite(Conditions, gated: [GatedOperator.ForceConditionals]);
        await Snippets.AssertMutatedCompiles(r);

        List<string> Forced(string member, bool disabled) =>
            [.. r.In(member).Where(m => m.Category == "ForcedConditional" && (m.Disabled is not null) == disabled)
                    .Select(m => m.Symbol)];

        await Assert.That(Forced("If", disabled: true))
            .IsEquivalentTo(["force if-else true (bare)", "force if-else false (bare)"]).Because(r.Dump());
        await Assert.That(r.In("If").Where(m => m.Category == "ForcedConditional").Select(m => m.Disabled!).Distinct())
            .IsEquivalentTo(["no means to test this"]);
        await Assert.That(Forced("While", disabled: true)).IsEquivalentTo(["force while false (comparison)"])
            .Because(r.Dump());
        await Assert.That(Forced("RestoreBoolean", disabled: false)).Count().IsEqualTo(2).Because(r.Dump());

        // Stryker makes no negation here, and a ternary's condition is its Conditional mutator's.
        await Assert.That(Forced("NotNegated", disabled: false)).IsEquivalentTo([
            "force if true (negation)", "force if false (negation)", "force if true (comparison)",
            "force if false (comparison)", "force if true (pattern)", "force if false (pattern)",
            "force do false (comparison)",
        ]).Because(r.Dump());
        foreach (var member in new[] { "NotNegated", "Ternary", "IfConditional" })
        {
            await Assert.That(Forced(member, disabled: true)).IsEmpty().Because(r.Dump());
            await Assert.That(Forced(member, disabled: false)).IsNotEmpty().Because(r.Dump());
        }
        await Assert.That(Forced("TernaryConditional", disabled: false)).IsEmpty().Because(r.Dump());
        await Assert.That(Forced("TernaryConditional", disabled: true)).Count().IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Stryker_Boolean_above_an_if_counts_as_used_with_forcing_on_or_off(bool forcing)
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class G
                {
                    private static int _n;

                    public static void If(bool flag, int a)
                    {
                        // Stryker disable once Boolean : no means to test this
                        if (flag) _n = a;
                        // Stryker disable once Boolean
                        _n = a + 1;
                    }
                }
            }
            """, gated: forcing
                ? [GatedOperator.ForceConditionals]
                : []);

        await Assert.That(r.Catalog.Any(m => m.Category == "ForcedConditional")).IsEqualTo(forcing).Because(r.Dump());
        await Assert.That(r.Recovery.Warnings)
            .IsEquivalentTo(["Snippet.cs:11: `// Stryker disable once Boolean` leaves no mutant out"]);
    }

    private const string Nulls = """
        #nullable enable
        namespace Probe
        {
            public static class N
            {
                private static string? _s;

                public static string Coalesce(string? a, string b)
                {
                    // Stryker disable once NullCoalescing : the default is cosmetic
                    return a ?? b;
                }

                public static string CoalesceAssignment(string? a, string b)
                {
                    // Stryker disable once Assignment
                    return a ?? b;
                }

                public static void Assign(string b)
                {
                    // Stryker disable once Assignment
                    _s ??= b;
                }

                public static string AssignExpression(string b)
                {
                    // Stryker disable once Assignment
                    return _s ??= b;
                }

                public static void AssignCoalescing(string b)
                {
                    // Stryker disable once NullCoalescing
                    _s ??= b;
                }

                public static string? Access(string? a)
                {
                    // Stryker disable once NullCoalescing, Assignment
                    return a?.Trim();
                }

                public static string? AccessAll(string? a)
                {
                    // Stryker disable once all
                    return a?.Trim();
                }
            }
        }
        """;

    [Test]
    public async Task Strykers_NullCoalescing_and_Assignment_split_the_null_handling_mutants_as_Stryker_does()
    {
        var r = Snippets.Rewrite(Nulls, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);

        List<string> Of(string member, bool disabled) =>
            [.. r.In(member).Where(m => m.Category == "NullHandling" && (m.Disabled is not null) == disabled)
                    .Select(m => m.Symbol)];

        await Assert.That(Of("Coalesce", disabled: true)).IsEquivalentTo(["a ?? b -> a", "a ?? b -> b"])
            .Because(r.Dump());
        await Assert.That(Of("Assign", disabled: true)).IsEquivalentTo(["??= -> ="]).Because(r.Dump());
        await Assert.That(Of("AssignExpression", disabled: true)).IsEquivalentTo(["??= -> ="]).Because(r.Dump());
        await Assert.That(Of("AccessAll", disabled: true)).IsEquivalentTo(["?. -> ."]).Because(r.Dump());

        // The other mutator's, or no mutator's at all.
        foreach (var member in new[] { "CoalesceAssignment", "AssignCoalescing", "Access" })
        {
            await Assert.That(Of(member, disabled: true)).IsEmpty().Because(r.Dump());
            await Assert.That(Of(member, disabled: false)).IsNotEmpty().Because(r.Dump());
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Stryker_comment_above_a_coalesce_counts_as_used_with_null_handling_on_or_off(bool on)
    {
        var r = Snippets.Rewrite(Nulls, gated: on ? [GatedOperator.NullHandling] : []);

        await Assert.That(r.Catalog.Any(m => m.Category == "NullHandling")).IsEqualTo(on).Because(r.Dump());
        // Only the comments that name the wrong mutator for their line.
        await Assert.That(r.Recovery.Warnings).IsEquivalentTo([
            "Snippet.cs:16: `// Stryker disable once Assignment` leaves no mutant out",
            "Snippet.cs:34: `// Stryker disable once NullCoalescing` leaves no mutant out",
            "Snippet.cs:40: `// Stryker disable once NullCoalescing, Assignment` leaves no mutant out",
        ]);
    }

    [Test]
    public async Task Mutation_once_covers_the_statement_below_it()
    {
        var r = Snippets.Rewrite(Mutation);

        await Assert.That(Disabled(r, "Once")).IsEquivalentTo(["var x = a + b;"]).Because(r.Dump());
        await Assert.That(r.In("Once").Where(m => m.Disabled is not null).Select(m => m.Disabled!).Distinct())
            .IsEquivalentTo(["no reason given"]);
    }

    [Test]
    public async Task A_mutation_comment_at_the_end_of_a_line_covers_its_own_statement()
    {
        var r = Snippets.Rewrite(Mutation);

        await Assert.That(Disabled(r, "EndOfLine")).IsEquivalentTo(
            ["var x = a + b; // mutation disable arithmetic: the offset is cosmetic"]).Because(r.Dump());
        await Assert.That(r.In("EndOfLine").Single(m => m.Disabled is not null).Disabled)
            .IsEqualTo("the offset is cosmetic");
    }

    [Test]
    public async Task An_end_of_line_comment_after_a_braceless_else_covers_only_its_statement()
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class E
                {
                    private static int _n;

                    public static void Branch(int a, int max)
                    {
                        if (a > max)
                        {
                            _n = a - 1;
                        }
                        else
                            _n = a + 1; // mutation disable : the else is cosmetic
                    }
                }
            }
            """);

        await Assert.That(Disabled(r, "Branch")).IsEquivalentTo([
                "_n = a + 1; // mutation disable : the else is cosmetic"
            ])
            .Because(r.Dump());
        await Assert.That(r.In("Branch").Where(m => m.Disabled is null).Select(m => m.Category)).Contains("Comparison")
            .Because(r.Dump());
    }

    [Test]
    public async Task A_comment_on_an_excluded_operator_is_not_warned_about()
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class X
                {
                    public static int Add(int a, int b)
                    {
                        // Stryker disable once Arithmetic : migrated
                        return a + b;
                    }
                }
            }
            """, excludeOperators: [
            "Arithmetic"
        ]);

        await Assert.That(r.Recovery.Warnings).IsEmpty();
        await Assert.That(r.Catalog.Where(m => m.Category == "Arithmetic")).IsEmpty();
    }

    [Test]
    public async Task Mutation_disables_add_up_until_a_restore()
    {
        var r = Snippets.Rewrite(Mutation);

        await Assert.That(Disabled(r, "Adds")).IsEquivalentTo(["var s = a + b;", "if (s == b)"]).Because(r.Dump());
        var live = r.In("Adds").Where(m => m.Disabled is null).Select(m => m.Category).ToList();
        await Assert.That(live).Contains("Arithmetic").Because(r.Dump());
        await Assert.That(live).Contains("Equality").Because(r.Dump());
    }

    [Test]
    public async Task A_mutation_region_ends_with_its_braces()
    {
        var r = Snippets.Rewrite(Mutation);

        await Assert.That(Disabled(r, "Scoped")).IsEquivalentTo(["a = a * 2;"]).Because(r.Dump());
    }

    [Test]
    public async Task A_mutation_region_in_a_switch_ends_with_its_braces()
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class Sw
                {
                    public static int Pick(int a, int b)
                    {
                        switch (a)
                        {
                            case 1:
                                // mutation disable arithmetic
                                b = b + 1;
                                break;
                            default:
                                b = b - 1;
                                break;
                        }
                        return b * 2;
                    }
                }
            }
            """);

        await Assert.That(Disabled(r, "Pick")).IsEquivalentTo(["b = b + 1;", "b = b - 1;"]).Because(r.Dump());
    }

    [Test]
    public async Task A_mutation_comment_that_cant_be_read_is_warned_about_and_disables_nothing()
    {
        var r = Snippets.Rewrite("""
            namespace Probe
            {
                public static class Bad
                {
                    public static int Add(int a, int b)
                    {
                        // mutation disableonce arithmetic
                        var x = a + b;
                        // mutation testing finds weak assertions
                        return x * 2;
                    }
                }
            }
            """);

        await Assert.That(r.Catalog.Where(m => m.Disabled is not null)).IsEmpty().Because(r.Dump());
        await Assert.That(r.Recovery.Warnings)
            .IsEquivalentTo(["Snippet.cs:7: `// mutation disableonce arithmetic` can't be read"]);
    }

    [Test]
    public async Task A_disabled_mutant_has_an_id_but_no_arm()
    {
        var r = Snippets.Rewrite(Mutation);
        await Snippets.AssertMutatedCompiles(r);

        var woven = Woven(r);
        var disabled = r.Catalog.Where(m => m.Disabled is not null).ToList();
        await Assert.That(disabled).IsNotEmpty();
        await Assert.That(disabled.Where(m => woven.Contains(m.Id))).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Disabled is null).All(m => woven.Contains(m.Id))).IsTrue()
            .Because(r.Dump());
    }

    [Test]
    public async Task The_record_counts_disabled_mutants_as_left_out_not_kept()
    {
        var r = Snippets.Rewrite(Mutation);

        var disabled = r.Catalog.Count(m => m.Disabled is not null);
        await Assert.That(r.Recovery.Kept).IsEqualTo(r.Catalog.Count - disabled);
        await Assert.That(r.Recovery.Collected).IsEqualTo(r.Catalog.Count - disabled);
        await Assert.That(r.Recovery.Excluded)
            .Contains(new RecoveryExclusion(Exclusions.DisableComment, Exclusions.Mutant, disabled));
    }

    [Test]
    public async Task A_file_with_every_mutant_disabled_is_left_as_it_was()
    {
        var r = Snippets.Rewrite("""
            // mutation disable
            namespace Probe
            {
                public static class All
                {
                    public static int Add(int a, int b) => a + b;
                }
            }
            """);

        await Assert.That(r.Catalog).IsNotEmpty();
        await Assert.That(r.Catalog.All(m => m.Disabled is not null)).IsTrue().Because(r.Dump());
        await Assert.That(Woven(r)).IsEmpty();
    }

    [Test]
    public async Task Comments_that_do_nothing_are_warned_about()
    {
        var r = Snippets.Rewrite(Warned);

        var warnings = r.Recovery.Warnings;
        await Assert.That(warnings).IsEquivalentTo([
            "Snippet.cs:7: `// mutation disable linq` leaves no mutant out",
            "Snippet.cs:13: `// mutation disable statement` names `statement`, which isn't one of mutato's operators",
            "Snippet.cs:14: `// Stryker disable frobnicate` names `frobnicate`, which isn't one of Stryker's mutators",
            "Snippet.cs:15: `// mutation restore equality` has nothing to restore",
            "Snippet.cs:23: `// mutation restore` restores at the end of a line; put it on a line of its own",
            "Snippet.cs:25: `// mutation disable once` has no statement or declaration after it to cover",
        ]);
    }

    [Test]
    public async Task A_type_filter_keeps_quiet_about_comments_it_may_not_have_reached()
    {
        var r = Snippets.Rewrite(Warned, typeFilter: t => t == "Probe.W");

        await Assert.That(r.Recovery.Warnings.Any(w => w.EndsWith("leaves no mutant out", StringComparison.Ordinal)))
            .IsFalse();
        await Assert.That(r.Recovery.Warnings).IsNotEmpty();
    }

    [Test]
    public async Task Exclude_operators_makes_no_mutant_of_them()
    {
        var r = Snippets.Rewrite(Mutation, excludeOperators: ["Arithmetic"]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Arithmetic")).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "Equality")).IsNotEmpty();
        var excluded = r.Recovery.Excluded.Single(e => e.Reason == Exclusions.ExcludeOperators);
        await Assert.That(excluded.Kind).IsEqualTo(Exclusions.Mutant);
        await Assert.That(excluded.Count).IsEqualTo(
            Snippets.Rewrite(Mutation).Catalog.Count(m => m.Category == "Arithmetic"));
    }

    [Test]
    public async Task Operator_names_are_kebab_case_and_read_back()
    {
        await Assert.That(MutationOperators.Name("BlockRemoval")).IsEqualTo("block-removal");
        await Assert.That(
                MutationOperators.Categories.Where(c => MutationOperators.Category(MutationOperators.Name(c)) != c))
            .IsEmpty();
        await Assert.That(MutationOperators.Category("blockremoval")).IsEqualTo("BlockRemoval");
        await Assert.That(MutationOperators.Category("Statement")).IsNull();
    }

    // The lines of the mutants in `method` a comment took out.
    private static List<string> Disabled(Rewritten r, string method) =>
        [.. r.In(method).Where(m => m.Disabled is not null).Select(m => m.LineText.Trim()).Distinct()];

    private static HashSet<int> Woven(Rewritten r) =>
    [
        .. r.Mutated.SyntaxTrees.SelectMany(t => ActiveId().Matches(t.ToString()))
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)),
    ];

    [GeneratedRegex(@"MutantContext\.IsActive\((\d+)\)")]
    private static partial Regex ActiveId();
}
