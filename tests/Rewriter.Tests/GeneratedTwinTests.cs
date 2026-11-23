using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Rewriter.Tests;

/// <summary>
/// #564: a source generator that copies a method body (Zomp.SyncMethodGenerator, on
/// FluentValidation) compiles whatever the rewrite left in that body a second time, in a
/// generated tree. The await guard's <c>await Guard(x)</c> becomes <c>Guard(x)</c> in the sync
/// twin, a type error there. The backstop judged the program against the generator output of the
/// UNMUTATED sources, so it never saw the error, the real csc rejected the mutated build, and the
/// whole project bailed with 0 mutants.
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
        // twin's don't. Each error sits inside a Sel arm of the generated tree, so it is pinned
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

    // Wraps each mutant arm (the true branch of a `Sel(n) == n ? arm : original` schema) of
    // CheckAsync in OnlyAsync(arm).
    private static SyntaxTree PoisonArms(SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var arms = root.DescendantNodes().OfType<ConditionalExpressionSyntax>()
            .Where(c => c.Condition is BinaryExpressionSyntax { Left: InvocationExpressionSyntax sel }
                && sel.Expression.ToString().EndsWith(".Sel", StringComparison.Ordinal)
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
/// in a partial of its type.</summary>
internal sealed class SyncTwinGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var methods = context.SyntaxProvider.CreateSyntaxProvider(
            (n, _) => n is MethodDeclarationSyntax m
                && m.AttributeLists.SelectMany(a => a.Attributes).Any(a => a.Name.ToString() == "CreateSyncVersion"),
            (c, _) => (MethodDeclarationSyntax)c.Node);
        context.RegisterSourceOutput(methods, static (spc, m) =>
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

                partial class {{type.Identifier.ValueText}}
                {
                    public {{returns}} {{name}}{{m.ParameterList}}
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
