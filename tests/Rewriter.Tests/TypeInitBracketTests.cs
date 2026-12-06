using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Type-initialization brackets (#825, <see cref="TypeInitBrackets"/>). A static default instance
/// (<c>static readonly Options Default = new()</c>) runs its type's instance initializers once, under whichever test
/// first reads it, and every later test reads what they built without running them. csc-mutato brackets each static
/// initializer and static constructor, and the coverage pass marks a mutant hit inside one, so the orchestrator can
/// read it by more than the tests that ran it.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class TypeInitBracketTests
{
    private const string Options = """
        namespace Probe;
        public sealed class Options
        {
            public bool Strict { get; init; } = true;
            public string Name { get; init; } = "app";
            public bool Accepts(string arg) => !Strict || !arg.StartsWith("-");
        }
        """;

    // No mutant of its own: the file is bracketed anyway.
    private const string Registry = """
        namespace Probe;
        public static class Registry
        {
            public static readonly Options Default = new();
            public static bool Read() => Default.Strict;
        }
        """;

    private static string Text(Rewritten r, string file) =>
        r.Mutated.SyntaxTrees.Single(t => t.FilePath == "/snippets/" + file).ToString();

    [Test]
    public async Task A_mutant_hit_while_a_default_instance_is_built_is_marked_type_init()
    {
        var r = Snippets.Rewrite(new Dictionary<string, string>
        {
            ["Options.cs"] = Options,
            ["Registry.cs"] = Registry
        });
        await Snippets.AssertMutatedCompiles(r);
        var strict = r.Catalog.Single(m => m.LineText.Contains("Strict {") && m.Replacement == "false");
        var accepts = r.In("Accepts").Select(m => m.Id).ToHashSet();
        await Assert.That(accepts).IsNotEmpty().Because(r.Dump());

        var asm = r.LoadMutated();
        MutantContext.ClearCoverage();
        MutantContext.Recording = true;
        IReadOnlyDictionary<int, HashSet<string>> coverage;
        try
        {
            await Assert.That((bool)Snippets.Call(asm, "Probe.Registry", "Read")!).IsTrue();
            var options = Activator.CreateInstance(asm.GetType("Probe.Options", throwOnError: true)!)!;
            options.GetType().GetMethod("Accepts")!.Invoke(options, ["-x"]);
            coverage = MutantContext.Coverage;
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.ClearCoverage();
        }

        var dump = string.Join(
            "\n",
            coverage.OrderBy(c => c.Key).Select(c => $"#{c.Key}: {string.Join(",", c.Value)}"));
        await Assert.That(coverage[strict.Id]).Contains(MutantContext.TypeInit).Because(dump + "\n" + r.Dump());
        await Assert.That(
                coverage.Where(c => accepts.Contains(c.Key)).Any(c => c.Value.Contains(MutantContext.TypeInit)))
            .IsFalse().Because(dump);
    }

    [Test]
    public async Task A_static_constructor_body_runs_inside_the_bracket()
    {
        var r = Snippets.Rewrite("""
            namespace Probe;
            public static class Table
            {
                public static readonly int Size;
                static Table()
                {
                    Size = Pick(4);
                }

                public static int Pick(int n) => n > 2 ? n * 2 : n;
                public static int Read() => Size;
            }
            """);
        await Snippets.AssertMutatedCompiles(r);
        var pick = r.In("Pick").Select(m => m.Id).ToHashSet();

        var asm = r.LoadMutated();
        MutantContext.ClearCoverage();
        MutantContext.Recording = true;
        IReadOnlyDictionary<int, HashSet<string>> coverage;
        try
        {
            await Assert.That(Snippets.Call(asm, "Probe.Table", "Read")).IsEqualTo(8);
            coverage = MutantContext.Coverage;
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.ClearCoverage();
        }

        await Assert.That(pick.Where(coverage.ContainsKey).All(id => coverage[id].Contains(MutantContext.TypeInit)))
            .IsTrue();
        await Assert.That(pick.Any(coverage.ContainsKey)).IsTrue().Because(r.Dump());
    }

    /// <summary>Every shape a static initializer comes in compiles bracketed, and the brackets keep the lines of the
    /// source.</summary>
    [Test]
    public async Task Each_static_initializer_shape_compiles_bracketed_on_its_own_lines()
    {
        const string source = """
            #define FEATURE
            namespace Probe;
            public unsafe class Shapes
            {
                public const int Limit = 4;
                public static readonly int Plain = 3;
                public static readonly int Sum = Limit + Plain;
                public static int[] Array = { 1, 2, Limit };
                public static int[] Collection = [1, 2, Limit];
                public static readonly List<int> Listed = new() { Limit };
                public static readonly List<int> Sized = new() { Capacity = Limit };
                public static readonly int Parsed;
                public static readonly bool Valid = int.TryParse("1", out Parsed);
                public static int Count;
                public static readonly int Next = Count++ + Limit;
                public static readonly Dictionary<string,
                    List<int>> Multi = new() { ["a"] = [Limit] };
                public static readonly (int A, string B) Pair = (Limit, "b");
                public static readonly Func<int, int> Twice = x => x * 2;
                public static readonly string Named = nameof(Limit);
                public static readonly Type Kind = typeof(int);
                public static int* Pointer = (int*)Limit;
                public static delegate*<int, int> Function = &Double;
                private static int Double(int x) => x * 2;
                public static int A = Limit + 1, B = A + 1;
                public static int Prop { get; } = Limit * 3;
                public static readonly Shapes Default = new();
                [ThreadStatic] public static int PerThread = Limit - 1;
                public int Instance = Limit + 2;
                public static event Action? Changed = () => { };

                static Shapes()
                {
            #if FEATURE
                    Prop2 = Limit + 5;
            #endif
                }

                public static int Prop2 { get; set; }
            }

            public static class Arrow
            {
                public static int X;
                static Arrow() => X = Shapes.Limit + 1;
                public static int Read() => X;
            }

            public static class ArrowLines
            {
                public static int Y;
                static ArrowLines() =>
            #if FEATURE
                    Y = Shapes.Limit + 2
            #else
                    Y = 0
            #endif
                    ;
                public static int Read() => Y;
            }

            public readonly struct Name
            {
                public readonly string Value;
                public Name(string value) => Value = value;
                public static implicit operator Name(string value) => new(value);
            }

            public readonly struct Holder
            {
                public readonly int Length;
                public Holder(int length) => Length = length;
                public static implicit operator Holder(string? value) => new(value?.Length ?? -1);
            }

            public static class Converted
            {
                // A literal that goes through a user-defined conversion runs code.
                public static readonly Name App = "app";
                // So does null, through an operator from string?.
                public static readonly Holder Held = null;
                public static readonly string? Nothing = null;
                public static event Action? Built = Handler();
                private static Action Handler() => () => { };
            }

            public struct Point
            {
                public static readonly Point Origin = new(0, 0);
                public Point(int x, int y) { X = x; Y = y; }
                public int X;
                public int Y;
            }

            public interface IHasDefault
            {
                static readonly string Fallback = "a" + Shapes.Limit;
            }

            public static class Generic<T> where T : new()
            {
                public static readonly T Instance = new();
                public static readonly List<T> Many = [Instance];
            }
            """;
        var r = Snippets.Rewrite(source);
        await Snippets.AssertMutatedCompiles(r);
        var text = Text(r, "Snippet.cs");
        // The bracket pass on its own (the guard weave adds lines of its own) adds none.
        var bracketedOnly = TypeInitBrackets.Apply(CSharpSyntaxTree.ParseText(source, Snippets.ParseOpts).GetRoot())
            .ToFullString();
        await Assert.That(bracketedOnly.Split('\n').Length).IsEqualTo(source.Split('\n').Length).Because(bracketedOnly);

        string Line(string marker) => text.Split('\n').Single(l => l.Contains(marker));

        foreach (var bracketed in new[]
        {
            "Sum =",
            "Array =",
            "Collection =",
            "Listed =",
            "Sized =",
            "Name App =",
            "Holder Held =",
            // Into a type that isn't predefined, even typeof may go through a conversion.
            "Kind =",
            "Built =",
            "Pair =",
            "Prop {",
            "Shapes Default =",
            "PerThread =",
            "Origin =",
            "Fallback =",
            "T Instance =",
            "Many =",
            "int A =",
        })
        {
            await Assert.That(Line(bracketed)).Contains("RunTypeInit<").Because(text);
        }

        foreach (var left in new[]
        {
            "Limit = 4",
            "Plain = 3",
            "Twice =",
            "Named =",
            "Pointer =",
            "Function =",
            "int Instance =",
            "Changed =",
            "Valid =",
            "Nothing =",
            "Next ="
        })
        {
            await Assert.That(Line(left)).DoesNotContain("TypeInit").Because(text);
        }

        await Assert.That(Line("int A =")).Contains("B = global::Mutato.MutantContext.RunTypeInit<int>").Because(text);
        // A generic type declared over two lines is copied onto one.
        await Assert
            .That(string.Join(" ", Line("List<int>> Multi =").Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Contains("RunTypeInit<Dictionary<string, List<int>>>(")
            .Because(text);

        string Bracketed(string start) => bracketedOnly.Split('\n').Single(l => l.TrimStart().StartsWith(start));

        await Assert.That(Bracketed("static Arrow()")).EndsWith(
            "static Arrow() { global::Mutato.MutantContext.EnterTypeInit(); try { X = Shapes.Limit + 1;} finally {"
            + " global::Mutato.MutantContext.ExitTypeInit(); } }").Because(bracketedOnly);
        await Assert.That(Bracketed("{ global::Mutato.MutantContext.EnterTypeInit(); try {").Trim())
            .IsEqualTo("{ global::Mutato.MutantContext.EnterTypeInit(); try {").Because(bracketedOnly);
        await Assert.That(Bracketed("} finally").Trim())
            .IsEqualTo("} finally { global::Mutato.MutantContext.ExitTypeInit(); } }").Because(bracketedOnly);
    }

    /// <summary>The pristine program and the bracketed one compute the same values: the bracket changes when nothing
    /// runs.</summary>
    [Test]
    public async Task Bracketed_initializers_keep_their_values_and_order()
    {
        var r = Snippets.Rewrite("""
            namespace Probe;
            public static class Order
            {
                public static readonly List<string> Log = new();
                public static readonly int First = Note("first", 1);
                public static readonly int[] Both = { First, Note("second", 2) };
                public static string Read() => string.Join(",", Log) + ":" + Both[0] + Both[1];

                static Order()
                {
                    Log.Add("ctor");
                }

                private static int Note(string what, int v)
                {
                    Log.Add(what);
                    return v;
                }
            }
            """);
        await Snippets.AssertMutatedCompiles(r);
        var expected = Snippets.Call(r.LoadPristine(), "Probe.Order", "Read");
        await Assert.That(expected).IsEqualTo("first,second,ctor:12");
        await Assert.That(Snippets.Call(r.LoadMutated(), "Probe.Order", "Read")).IsEqualTo(expected);
    }
}
