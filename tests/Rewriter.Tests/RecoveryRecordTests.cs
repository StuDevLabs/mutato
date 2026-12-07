using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Rewriter.Tests;

/// <summary>
/// #430's acceptance surface: a C# run leaves a trace of the candidates the backstop took.
///
/// <para>The incident: on Dekaf the backstop reverted RecordAccumulator.cs whole and
/// 2,559 of ~5,600 candidates went with it, and nothing but MUTATO_LOG said so. The record
/// is the same one fsc-mutato writes (#238), so the CLI reads both unchanged; these tests
/// assert on the record, never the log, and check every row against the catalog it claims
/// to explain — collected minus lost has to BE what shipped.</para>
///
/// <para>The errors are planted with the harness's <c>damage</c> hook rather than borrowed
/// from a live rewriter bug: Dekaf's CS1028 is being fixed (#429), and the record still has
/// to be exercised once it is.</para>
/// </summary>
public class RecoveryRecordTests
{
    private const string Calc = """
        namespace Probe
        {
            public static class Calc
            {
                public static int Add(int a, int b) => a + b;
                public static bool Pos(int n) => n > 0;
            }
        }
        """;

    private const string Other = """
        namespace Probe
        {
            public static class Other
            {
                public static int Sub(int a, int b) => a - b;
            }
        }
        """;

    [Test]
    public async Task A_clean_run_records_every_candidate_as_kept()
    {
        var r = Snippets.Rewrite(Calc, backstop: true);
        var rec = r.Recovery;

        await Assert.That(r.Catalog).IsNotEmpty();
        await Assert.That(rec.Outcome).IsEqualTo("ok");
        await Assert.That(rec.Reason).IsEqualTo("");
        await Assert.That(rec.Collected).IsEqualTo(r.Catalog.Count);
        await Assert.That(rec.Kept).IsEqualTo(r.Catalog.Count);
        var f = rec.Files.Single();
        await Assert.That(f.File).IsEqualTo("/snippets/Snippet.cs");
        await Assert.That(f.Losses).IsEmpty();
    }

    [Test]
    public async Task Backstop_arm_drops_merge_into_one_loss_with_the_first_diagnostic()
    {
        // One arm poisoned in each method: `IsActive(n) ? "damaged" : …` is CS0029 inside the schema
        // (target-typed to the member's return), so the backstop pins each on its own id and
        // the rest of the file stays.
        var clean = Snippets.Rewrite(Calc, backstop: true);
        var r = Snippets.Rewrite(Calc, backstop: true, damage: PoisonFirstArmPerMethod);
        var rec = r.Recovery;
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);

        await Assert.That(rec.Outcome).IsEqualTo("ok");
        await Assert.That(rec.Collected).IsEqualTo(clean.Catalog.Count).Because(dump);
        await Assert.That(rec.Kept).IsEqualTo(clean.Catalog.Count - 2).Because(dump);
        await Assert.That(rec.Kept).IsEqualTo(r.Catalog.Count).Because(dump);

        // Two drops of one reason are ONE row, the way a 600-drop file is one row.
        var loss = rec.Files.Single().Losses.Single();
        await Assert.That(loss.Reason).IsEqualTo("backstop");
        await Assert.That(loss.Dropped).IsEqualTo(2);
        await Assert.That(loss.Reverted).IsFalse();
        await Assert.That(loss.Diagnostic).Contains("CS0029").Because(loss.Diagnostic);
    }

    [Test]
    public async Task A_whole_file_revert_is_its_own_loss_and_spares_its_sibling()
    {
        var sources = new Dictionary<string, string> { ["Calc.cs"] = Calc, ["Other.cs"] = Other };
        var r = Snippets.Rewrite(sources, backstop: true, damage: t => t.FilePath.EndsWith("Calc.cs")
            ? AppendUnattributable(t)
            : t);
        var rec = r.Recovery;
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);

        var calc = rec.Files.Single(f => f.File.EndsWith("Calc.cs"));
        var other = rec.Files.Single(f => f.File.EndsWith("Other.cs"));

        // The reverted file: everything collected, nothing kept, and the loss says WHY with
        // the diagnostic nothing could attribute — the one line Dekaf never got.
        await Assert.That(calc.Collected).IsGreaterThan(0).Because(dump);
        await Assert.That(calc.Kept).IsEqualTo(0).Because(dump);
        var revert = calc.Losses.Single();
        await Assert.That(revert.Reason).IsEqualTo("backstop");
        await Assert.That(revert.Reverted).IsTrue();
        await Assert.That(revert.Dropped).IsEqualTo(calc.Collected);
        await Assert.That(revert.Diagnostic).Contains("CS0029").Because(revert.Diagnostic);
        await Assert.That(r.Catalog).DoesNotContain(m => m.File.EndsWith("Calc.cs"));

        // The sibling is untouched, and the totals are the sum of the rows.
        await Assert.That(other.Kept).IsEqualTo(other.Collected);
        await Assert.That(other.Losses).IsEmpty();
        await Assert.That(rec.Kept).IsEqualTo(r.Catalog.Count);
        await Assert.That(rec.Collected).IsEqualTo(calc.Collected + other.Collected);
    }

    [Test]
    public async Task A_revert_names_the_unattributable_error_not_the_files_first()
    {
        // An attributable error FIRST — a mutant arm whose constant arithmetic overflows,
        // CS0220 inside its IsActive schema — then the unattributable member that actually
        // reverts the file. The revert has to name the second one, in the record and in
        // the log alike.
        var r = Snippets.Rewrite(Calc, backstop: true, damage: t => AppendUnattributable(OverflowFirstArm(t)));
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);

        var revert = r.Recovery.Files.Single().Losses.Single(l => l.Reverted);
        await Assert.That(revert.Diagnostic).Contains("CS0029").Because(dump);
        await Assert.That(revert.Diagnostic).DoesNotContain("CS0220").Because(dump);
        var line = r.Log.Single(l => l.Contains("backstop: reverted"));
        await Assert.That(line).Contains("CS0029").Because(dump);
        await Assert.That(line).DoesNotContain("CS0220").Because(dump);
    }

    [Test]
    public async Task The_ledger_never_merges_a_revert_and_drops_empty_losses()
    {
        var ledger = new RecoveryLedger();
        ledger.Collect("/a.cs", 5);
        ledger.AddLoss("/a.cs", "backstop", 1, reverted: false, "first");
        ledger.AddLoss("/a.cs", "backstop", 1, reverted: false, "second");
        ledger.AddLoss("/a.cs", "backstop", 3, reverted: true, "unattributable");
        ledger.AddLoss("/a.cs", "backstop", 0, reverted: true, "nothing left to lose");

        var losses = ledger.Build([]).Files.Single().Losses;
        await Assert.That(losses.Length).IsEqualTo(2);
        await Assert.That(losses[0]).IsEqualTo(new RecoveryLoss("backstop", 2, false, "first"));
        await Assert.That(losses[1]).IsEqualTo(new RecoveryLoss("backstop", 3, true, "unattributable"));

        // A bail zeroes Kept whatever the catalog holds: the original argv was forwarded.
        var bail = ledger.Build([], "mutated compile failed: exit 1");
        await Assert.That(bail.Outcome).IsEqualTo("bail");
        await Assert.That(bail.Kept).IsEqualTo(0);
        await Assert.That(bail.Collected).IsEqualTo(5);
    }

    [Test]
    public async Task Pruning_a_mutant_leaves_a_users_own_IsActive_call_alone()
    {
        // The backstop knows a schema by its call to the emitted MutantContext.IsActive. A user type whose name
        // merely ends in MutantContext, called with the same literal as a dropped mutant, is not a schema: pruning
        // it would quietly swap the user's conditional for its false branch.
        var poisonedId = -1;
        var r = Snippets.Rewrite(Calc, backstop: true, damage: t =>
        {
            var root = t.GetRoot();
            var first = root.DescendantNodes().OfType<ConditionalExpressionSyntax>()
                .First(c => c.Condition.ToString().Contains("IsActive("));
            poisonedId = (int)first.Condition.DescendantNodes().OfType<LiteralExpressionSyntax>().First().Token.Value!;
            var damaged = root.ReplaceNode(first,
                first.WithWhenTrue(SyntaxFactory.ParseExpression("\"damaged\"").WithTriviaFrom(first.WhenTrue)));
            return CSharpSyntaxTree.ParseText(
                damaged.ToFullString() + $$"""

                    static class UserMutantContext { public static bool IsActive(int id) => id < 0; }
                    static class User { public static int Keep() => UserMutantContext.IsActive({{poisonedId}}) ? 1 : 2; }
                    """,
                (CSharpParseOptions)t.Options, t.FilePath);
        });
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);

        await Assert.That(r.Catalog).DoesNotContain(m => m.Id == poisonedId).Because(dump);
        var text = r.Mutated.SyntaxTrees.Single(t => t.FilePath == "/snippets/Snippet.cs").ToString();
        await Assert.That(text).Contains($"UserMutantContext.IsActive({poisonedId}) ? 1 : 2").Because(dump);
    }

    private const string Shifted = """
        namespace Probe
        {
            public static class Loops
            {
                private const int Marker = 7;

                public static int Sum(int n)
                {
                    var total = 0;
                    for (var i = 0; i < n; i++)
                    {
                        total += i;
                    }

                    int seen = Marker;
                    return total + seen;
                }
            }
        }
        """;

    // Where `needle` starts in the original snippet, 1-based, as csc prints it.
    private static (int Line, int Column) At(string source, string needle)
    {
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, l => l.Contains(needle, StringComparison.Ordinal));
        return (line + 1, lines[line].IndexOf(needle, StringComparison.Ordinal) + 1);
    }

    [Test]
    public async Task A_loss_names_its_error_where_it_sits_in_the_original_source()
    {
        // The guards add lines above the read (#849: TestBase's HttpResponseMessageShoulds.cs(40,110)
        // was reported in a 39-line file), so a position in the instrumented text points nowhere.
        var clean = Snippets.Rewrite(Shifted, backstop: true);
        var rewritten = clean.Mutated.SyntaxTrees.Single(t => t.FilePath == "/snippets/Snippet.cs").ToString();
        var (line, column) = At(Shifted, "Marker;");
        await Assert.That(At(rewritten, "Marker;")).IsNotEqualTo((line, column)).Because(rewritten);

        // The read is renamed outside every schema, so nothing pins it and the file reverts.
        var r = Snippets.Rewrite(Shifted, backstop: true, damage: t =>
        {
            var root = t.GetRoot();
            var read = root.DescendantNodes().OfType<IdentifierNameSyntax>().Single(n => n.Identifier.Text == "Marker");
            return t.WithRootAndOptions(
                root.ReplaceNode(read, SyntaxFactory.IdentifierName("Mraker").WithTriviaFrom(read)),
                t.Options);
        });
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);
        var revert = r.Recovery.Files.Single().Losses.Single(l => l.Reverted);
        await Assert.That(revert.Diagnostic).StartsWith($"/snippets/Snippet.cs({line},{column}): error CS0103")
            .Because(dump);
        await Assert.That(r.Log.Single(l => l.Contains("backstop: reverted"))).Contains($"Snippet.cs({line},{column})")
            .Because(dump);
    }

    [Test]
    public async Task An_arm_drop_names_the_line_of_its_site_in_the_original_source()
    {
        // Each method's guard line pushes its body down one, so Pos's arm sits two lines lower
        // in the instrumented text than in Calc.
        var r = Snippets.Rewrite(Calc, backstop: true, damage: PoisonFirstArmPerMethod);
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);
        var loss = r.Recovery.Files.Single().Losses.Single();
        await Assert.That(loss.Diagnostic).StartsWith($"/snippets/Snippet.cs({At(Calc, "Add(").Line},")
            .Because(dump);
    }

    private const string Blocks = """
        namespace Probe
        {
            public static class Calc
            {
                public static int Add(int a, int b)
                {
                    return a + b;
                }
            }
        }
        """;

    [Test]
    public async Task An_arm_drop_in_a_rebuilt_statement_names_the_statements_line()
    {
        // The return statement is rebuilt around its schema, but its `return` keyword is carried
        // over, and it, not the parameter list two lines up, is the code just before the arm.
        var r = Snippets.Rewrite(Blocks, backstop: true, damage: PoisonFirstArmPerMethod);
        var dump = r.Dump() + "\n" + string.Join("\n", r.Log);
        var loss = r.Recovery.Files.Single().Losses.Single();
        await Assert.That(loss.Diagnostic).StartsWith($"/snippets/Snippet.cs({At(Blocks, "return a + b;").Line},")
            .Because(dump);
    }

    // The outermost schema in each method gets a string-typed mutant arm.
    private static SyntaxTree PoisonFirstArmPerMethod(SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var targets = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Select(m => m.DescendantNodes().OfType<ConditionalExpressionSyntax>()
                .FirstOrDefault(c => c.Condition.ToString().Contains("IsActive(")))
            .OfType<ConditionalExpressionSyntax>()
            .ToList();
        var damaged = root.ReplaceNodes(targets, (_, c) =>
            c.WithWhenTrue(SyntaxFactory.ParseExpression("\"damaged\"").WithTriviaFrom(c.WhenTrue)));
        return tree.WithRootAndOptions(damaged, tree.Options);
    }

    // The first schema in the file gets an arm that overflows at compile time (CS0220).
    private static SyntaxTree OverflowFirstArm(SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var first = root.DescendantNodes().OfType<ConditionalExpressionSyntax>()
            .First(c => c.Condition.ToString().Contains("IsActive("));
        var damaged = root.ReplaceNode(first,
            first.WithWhenTrue(SyntaxFactory.ParseExpression("2147483647 + 1").WithTriviaFrom(first.WhenTrue)));
        return tree.WithRootAndOptions(damaged, tree.Options);
    }

    // A member with no schema in or around it: the backstop can pin its error on no mutant.
    private static SyntaxTree AppendUnattributable(SyntaxTree tree) =>
        CSharpSyntaxTree.ParseText(tree.ToString() + "\nstatic class Damaged { static int M() => \"unattributable\"; }\n",
            (CSharpParseOptions)tree.Options, tree.FilePath);
}
