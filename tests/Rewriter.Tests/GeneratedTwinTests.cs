using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Rewriter.Tests;

/// <summary>
/// A source generator that copies a method body (such as Zomp.SyncMethodGenerator) compiles
/// whatever the rewrite left in that body a second time, in a generated tree. The await guard's
/// <c>await Guard(x)</c> becomes <c>Guard(x)</c> in the sync twin, a type error there. A backstop
/// that judges against the generator output of the UNMUTATED sources never sees the error, so the
/// real csc rejects the mutated build and the whole project bails with 0 mutants.
///
/// <para><see cref="SyncTwinGenerator"/> stands in for Zomp: for each <c>[CreateSyncVersion]</c>
/// async method it emits a partial of the same type holding a sync twin, the body copied with
/// every <c>await</c> dropped and every <c>FooAsync(</c> call renamed to <c>Foo(</c>.</para>
/// </summary>
public class GeneratedTwinTests
{
    private const string Validator = """
        namespace Probe;

        [AttributeUsage(AttributeTargets.Method)]
        public sealed class CreateSyncVersionAttribute : Attribute;

        public partial class Validator
        {
            [CreateSyncVersion]
            public async Task<int> CheckAsync(int x)
            {
                var v = await GetAsync(x);
                return v > 0 ? v + 1 : 0;
            }

            private Task<int> GetAsync(int x) => Task.FromResult(x * 2);

            private int Get(int x) => x * 2;
        }
        """;

    private const string Other = """
        namespace Probe;

        public static class Other
        {
            public static async Task<int> TwiceAsync(Task<int> t) => await t * 2;
        }
        """;

    private static readonly Dictionary<string, string> Sources = new()
    {
        ["Validator.cs"] = Validator,
        ["Other.cs"] = Other,
    };

    [Test]
    public async Task The_harness_reproduces_the_failure_without_the_backstop()
    {
        var r = Snippets.Rewrite(Sources, generators: [new SyncTwinGenerator()]);

        var errors = r.Mutated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Any(e => e.Id == "CS1503")).IsTrue()
            .Because("the guarded await, copied into the sync twin, passes an int where Guard takes a Task");
    }

    [Test]
    public async Task The_backstop_sees_generator_output_and_turns_the_guard_off_in_the_copied_file_only()
    {
        var unguarded = Snippets.Rewrite(Sources, awaitGuard: false, generators: [new SyncTwinGenerator()]);
        var r = Snippets.Rewrite(Sources, backstop: true, generators: [new SyncTwinGenerator()]);

        await Snippets.AssertMutatedCompiles(r);
        // Not a single mutant is lost: the guard adds none, and turning it off takes none away.
        await Assert.That(r.Catalog.Count).IsEqualTo(unguarded.Catalog.Count).Because(r.Dump());
        await Assert.That(r.Recovery.Files.SelectMany(f => f.Losses)).IsEmpty();

        var validator = r
            .Mutated
            .SyntaxTrees
            .Single(t => t.FilePath.EndsWith("Validator.cs", StringComparison.Ordinal));
        var other = r.Mutated.SyntaxTrees.Single(t => t.FilePath.EndsWith("Other.cs", StringComparison.Ordinal));
        await Assert.That(validator.ToString()).DoesNotContain("MutantContext.Guard(");
        await Assert.That(other.ToString()).Contains("MutantContext.Guard(")
            .Because("a file no generator copies keeps its guard");
        await Assert.That(r.Log.Any(l => l.Contains("await guard off in Validator.cs", StringComparison.Ordinal)))
            .IsTrue().Because(string.Join("\n", r.Log));
    }

    [Test]
    public async Task A_mutant_that_breaks_only_the_generated_copy_is_dropped_alone()
    {
        // Wrap every mutant arm of the copied body in `OnlyAsync(arm)`, which the sync twin
        // renames to `Only(arm)`, a method that doesn't exist: CheckAsync's arms compile and the
        // twin's don't. Each error sits inside an IsActive arm of the generated tree, so it is pinned
        // on that mutant; nothing is reverted, and the other file is untouched.
        var clean = Snippets.Rewrite(Sources, backstop: true, awaitGuard: false, generators: [new SyncTwinGenerator()]);
        var r = Snippets.Rewrite(Sources, backstop: true, awaitGuard: false, generators: [new SyncTwinGenerator()],
            damage: t => t.FilePath.EndsWith("Validator.cs", StringComparison.Ordinal) ? PoisonArms(t) : t);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.In("CheckAsync").Count()).IsLessThan(clean.In("CheckAsync").Count()).Because(r.Dump());
        await Assert.That(r.In("TwiceAsync").Count()).IsEqualTo(clean.In("TwiceAsync").Count());
        var losses = r.Recovery.Files.SelectMany(f => f.Losses).ToList();
        await Assert.That(losses).IsNotEmpty();
        await Assert.That(losses.All(l => !l.Reverted)).IsTrue().Because(string.Join("\n", r.Log));
    }

    [Test]
    public async Task A_copy_that_still_fails_without_the_guard_reverts_its_file_alone()
    {
        // A call outside every IsActive arm of CheckAsync, `OnlyAsync(0);`, which the twin renames to a
        // method that doesn't exist. Taking the guard out (pass 1) doesn't fix it, so Validator.cs
        // is reverted (pass 2); Other.cs keeps its guard and its mutants.
        var clean = Snippets.Rewrite(Sources, backstop: true, generators: [new SyncTwinGenerator()]);
        var r = Snippets.Rewrite(Sources, backstop: true, generators: [new SyncTwinGenerator()],
            damage: t => t.FilePath.EndsWith("Validator.cs", StringComparison.Ordinal) ? PoisonBody(t) : t);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Log.Any(l => l.Contains("await guard off in Validator.cs", StringComparison.Ordinal)))
            .IsTrue().Because(string.Join("\n", r.Log));
        var validator = r.Recovery.Files.Single(f => f.File.EndsWith("Validator.cs", StringComparison.Ordinal));
        await Assert.That(validator.Kept).IsEqualTo(0);
        await Assert.That(validator.Losses.Any(l => l.Reverted)).IsTrue().Because(string.Join("\n", r.Log));
        await Assert.That(r.In("TwiceAsync").Count()).IsEqualTo(clean.In("TwiceAsync").Count());
        var other = r.Mutated.SyntaxTrees.Single(t => t.FilePath.EndsWith("Other.cs", StringComparison.Ordinal));
        await Assert.That(other.ToString()).Contains("MutantContext.Guard(");
    }

    // The type's other half, with neither a copied method nor an await: it never had a guard to take out.
    private const string ValidatorPlain = """
        namespace Probe;

        public partial class Validator
        {
            public int Clamp(int x) => x > 10 ? 10 : x + 1;
        }
        """;

    private static readonly Dictionary<string, string> SplitSources = new(Sources)
    {
        ["Validator.Plain.cs"] = ValidatorPlain,
    };

    [Test]
    public async Task A_partial_beside_the_copied_method_keeps_its_mutants_when_the_guard_was_the_cause()
    {
        var unguarded = Snippets.Rewrite(SplitSources, awaitGuard: false, generators: [new SyncTwinGenerator()]);
        var r = Snippets.Rewrite(SplitSources, backstop: true, generators: [new SyncTwinGenerator()]);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.In("Clamp")).IsNotEmpty();
        await Assert.That(r.Catalog.Count).IsEqualTo(unguarded.Catalog.Count).Because(r.Dump());
        await Assert.That(r.Recovery.Files.SelectMany(f => f.Losses)).IsEmpty()
            .Because(string.Join("\n", r.Log));
    }

    [Test]
    public async Task Every_partial_is_reverted_once_the_copy_fails_with_no_guard_left()
    {
        var r = Snippets.Rewrite(SplitSources, backstop: true, generators: [new SyncTwinGenerator()],
            damage: t => t.FilePath.EndsWith("Validator.cs", StringComparison.Ordinal) ? PoisonBody(t) : t);

        await Snippets.AssertMutatedCompiles(r);
        var reverted = r.Recovery.Files.Where(f => f.Losses.Any(l => l.Reverted)).Select(f => Path.GetFileName(f.File));
        await Assert.That(reverted).IsEquivalentTo(["Validator.cs", "Validator.Plain.cs"])
            .Because(string.Join("\n", r.Log));
        await Assert.That(r.In("TwiceAsync")).IsNotEmpty();
    }

    private const string Lib = """
        namespace Probe;

        [AttributeUsage(AttributeTargets.Method)]
        public sealed class CreateSyncVersionAttribute : Attribute;

        public static class Lib
        {
            [CreateSyncVersion]
            public static async Task<int> CheckAsync(int x)
            {
                var v = await Lib.GetAsync(x);
                return v > 0 ? v + 1 : 0;
            }

            public static Task<int> GetAsync(int x) => Task.FromResult(x * 2);

            public static int Get(int x) => x * 2;
        }
        """;

    [Test]
    public async Task A_copy_in_a_type_of_its_own_turns_the_guard_off_in_every_file()
    {
        // The twin lands in a generated `LibSync` class that no source file declares, so the
        // error can't be traced to a file: every guarded file goes unguarded, as
        // --no-await-guard would, and still no mutant is lost.
        var sources = new Dictionary<string, string> { ["Lib.cs"] = Lib, ["Other.cs"] = Other };
        var unguarded = Snippets.Rewrite(
            sources,
            awaitGuard: false,
            generators: [new SyncTwinGenerator(ownType: true)]);
        var r = Snippets.Rewrite(sources, backstop: true, generators: [new SyncTwinGenerator(ownType: true)]);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count).IsEqualTo(unguarded.Catalog.Count).Because(r.Dump());
        await Assert.That(r.Recovery.Files.SelectMany(f => f.Losses)).IsEmpty();
        foreach (var file in new[] { "Lib.cs", "Other.cs" })
        {
            var tree = r.Mutated.SyntaxTrees.Single(t => t.FilePath.EndsWith("/" + file, StringComparison.Ordinal));
            await Assert.That(tree.ToString()).DoesNotContain("MutantContext.Guard(").Because(file);
            await Assert.That(r.Log.Any(l => l.Contains($"await guard off in {file}", StringComparison.Ordinal)))
                .IsTrue().Because(string.Join("\n", r.Log));
        }
    }

    // Puts `OnlyAsync(0);` first in CheckAsync's body, outside any mutant arm.
    private static SyntaxTree PoisonBody(SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var check = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "CheckAsync");
        var poisoned = root.ReplaceNode(check.Body!, check.Body!.WithStatements(
            check.Body.Statements.Insert(0, SyntaxFactory.ParseStatement("OnlyAsync(0);"))));
        var validator = poisoned.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(c => c.Identifier.ValueText == "Validator");
        poisoned = poisoned.ReplaceNode(validator, validator.AddMembers(
            SyntaxFactory.ParseMemberDeclaration("private static int OnlyAsync(int x) => x;")!));
        return tree.WithRootAndOptions(poisoned, tree.Options);
    }

    // Wraps each mutant arm (the true branch of an `IsActive(n) ? arm : original` schema) of
    // CheckAsync in OnlyAsync(arm).
    private static SyntaxTree PoisonArms(SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var arms = root.DescendantNodes().OfType<ConditionalExpressionSyntax>()
            .Where(c => c.Condition is InvocationExpressionSyntax active
                && active.Expression.ToString().EndsWith(".IsActive", StringComparison.Ordinal)
                && c.Ancestors().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText == "CheckAsync"))
            .Select(c => c.WhenTrue)
            .ToList();
        var poisoned = root.ReplaceNodes(arms, (_, arm) =>
            SyntaxFactory.ParseExpression($"OnlyAsync({arm.WithoutTrivia()})").WithTriviaFrom(arm));
        var validator = poisoned.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(c => c.Identifier.ValueText == "Validator");
        poisoned = poisoned.ReplaceNode(validator, validator.AddMembers(
            SyntaxFactory.ParseMemberDeclaration("private static T OnlyAsync<T>(T x) => x;")!));
        return tree.WithRootAndOptions(poisoned, tree.Options);
    }
}

/// <summary>A minimal Zomp.SyncMethodGenerator: a sync twin of each [CreateSyncVersion] method,
/// in a partial of its type, or (<paramref name="ownType"/>) as a static method of a generated
/// <c>{Type}Sync</c> class that no source file declares.</summary>
internal sealed class SyncTwinGenerator(bool ownType = false) : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var methods = context.SyntaxProvider.CreateSyntaxProvider(
            (n, _) => n is MethodDeclarationSyntax m
                && m.AttributeLists.SelectMany(a => a.Attributes).Any(a => a.Name.ToString() == "CreateSyncVersion"),
            (c, _) => (MethodDeclarationSyntax)c.Node);
        var own = ownType;
        context.RegisterSourceOutput(methods, (spc, m) =>
        {
            var type = (TypeDeclarationSyntax)m.Parent!;
            var ns = m.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
            var body = (BlockSyntax)new Desync().Visit(m.Body!)!;
            var returns = m.ReturnType is GenericNameSyntax { Identifier.ValueText: "Task" } g
                ? g.TypeArgumentList.Arguments[0].ToString()
                : "void";
            var name = m.Identifier.ValueText[..^"Async".Length];
            spc.AddSource($"{type.Identifier.ValueText}.{name}.g.cs", $$"""
                {{(ns is null ? "" : $"namespace {ns};")}}

                {{(own ? "static" : "partial")}} class {{type.Identifier.ValueText}}{{(own ? "Sync" : "")}}
                {
                    public {{(own ? "static " : "")}}{{returns}} {{name}}{{m.ParameterList}}
                    {{body.ToFullString()}}
                }
                """);
        });
    }

    private sealed class Desync : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitAwaitExpression(AwaitExpressionSyntax node) =>
            Visit(node.Expression)!.WithTriviaFrom(node);

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) =>
            node.Identifier.ValueText is { Length: > 5 } n && n.EndsWith("Async", StringComparison.Ordinal)
                ? node.WithIdentifier(SyntaxFactory.Identifier(n[..^"Async".Length]).WithTriviaFrom(node.Identifier))
                : node;
    }
}
