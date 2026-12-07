namespace Rewriter.Tests;

/// <summary>
/// Five rewriter shapes from the second Dec 6 sweep (#849) whose instrumented code did not
/// compile, so the backstop dropped their mutants or reverted the file (CppAst.NET lost 19% of
/// its candidates). Each source is cut down from the real site:
///
/// 1. <b><c>|</c> → <c>&amp;</c> on a user type that defines only <c>|</c></b> (CS0019): Irony's
///    <c>BOOLEAN.Rule = TRUE_KEYWORD | FALSE_KEYWORD;</c> in CppAst.NET, and XenoAtom.Terminal.UI's
///    <c>Style</c>, whose only <c>&amp;</c> takes a <c>TextStyle</c>, with <c>|=</c> too.
/// 2. <b>Removing a call whose <c>&amp;local</c> argument is the local's first write</b> (CS0165):
///    CppAst.NET's <c>clang.tokenize(tu, range, &amp;tokens, &amp;size)</c>. Taking a local's address
///    assigns it for definite assignment, just as an <c>out</c> argument does.
/// 3. <b>An injected <c>global::</c> in an interpolation hole</b> (CS0103): the await guard wraps
///    <c>{t.Result}</c> as <c>{global::Mutato.MutantContext.GuardSync(t).Result}</c>, and csc reads
///    the hole as <c>global</c> plus the format string <c>:Mutato…</c> (akka.net, TestBase).
/// 4. <b>A mutant in an interpolation alignment</b> (CS0150): kalk's
///    <c>{"…",-(columnWidth * 2 + alignStandard + 1)}</c>, where the alignment must be constant.
/// 5. <b><c>x is T</c> → <c>x is not T</c> where a member named <c>T</c> shadows the type</b>
///    (CS0150, CS9135): akka.net's <c>message is OnComplete</c> beside an <c>OnComplete()</c> method,
///    and <c>e is TryPull</c> beside <c>TryPull()</c>. The <c>is</c> operator binds its right side as a
///    type, but <c>is not T</c> is a pattern, whose bare name binds as an expression first.
///
/// The same shapes are rows in <see cref="HostileShapesTests"/>; these tests pin which mutants
/// each site keeps.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class CompileShapeTests
{
    private const string UserOperators = """
        namespace Probe;

        public abstract class BnfTerm
        {
            public static BnfExpression operator |(BnfTerm a, BnfTerm b) => new();
        }

        public sealed class BnfExpression : BnfTerm { }

        public sealed class KeyTerm : BnfTerm { }

        public sealed class NonTerminal : BnfTerm
        {
            public BnfExpression? Rule;
        }

        [Flags]
        public enum TextStyle { None = 0, Bold = 1, Italic = 2 }

        public readonly struct Style
        {
            public readonly int Bits;
            public readonly TextStyle Text;

            public Style(int bits, TextStyle text)
            {
                Bits = bits;
                Text = text;
            }

            public static Style operator |(Style a, Style b) => new(a.Bits | b.Bits, a.Text | b.Text);

            public static Style operator |(Style a, TextStyle style) => new(a.Bits, a.Text | style);

            public static Style operator &(Style a, TextStyle style) => new(a.Bits, a.Text & style);
        }

        // CONTROL: both operators, so the swap compiles.
        public readonly struct Mask
        {
            public readonly int Bits;

            public Mask(int bits) => Bits = bits;

            public static Mask operator |(Mask a, Mask b) => new(a.Bits | b.Bits);

            public static Mask operator &(Mask a, Mask b) => new(a.Bits & b.Bits);
        }

        public class MaskHolder
        {
            public MaskHolder(Mask mask) => Mask = mask;

            public Mask Mask { get; }
        }

        // CONTROL: a primary constructor's base argument belongs to no member but the type.
        public sealed class Merged(Mask a, Mask b) : MaskHolder(a | b);

        // && needs & plus operator false; || needs | plus operator true. Only & here.
        public readonly struct Vote
        {
            public readonly bool Yes;

            public Vote(bool yes) => Yes = yes;

            public static Vote operator &(Vote a, Vote b) => new(a.Yes && b.Yes);

            public static bool operator true(Vote v) => v.Yes;

            public static bool operator false(Vote v) => !v.Yes;
        }

        public static class Grammar
        {
            public static NonTerminal Boolean(KeyTerm trueKeyword, KeyTerm falseKeyword)
            {
                var boolean = new NonTerminal();
                boolean.Rule = trueKeyword | falseKeyword;
                return boolean;
            }

            public static Style Merge(Style a, Style b) => a | b;

            public static Style Accumulate(Style a, Style b)
            {
                a |= b;
                return a;
            }

            public static Style WithText(Style a, TextStyle t) => a & t;

            public static Mask Masks(Mask a, Mask b) => a | b;

            public static Mask MaskAccumulate(Mask a, Mask b)
            {
                a |= b;
                return a;
            }

            public static bool Both(Vote a, Vote b) => a && b ? true : false;
        }
        """;

    [Test]
    public async Task And_or_swaps_on_a_user_type_need_the_counterpart_operator()
    {
        var r = Snippets.Rewrite(UserOperators);
        await Snippets.AssertMutatedCompiles(r);

        string[] refused = ["Boolean", "Merge", "Accumulate", "Both"];
        await Assert.That(r.Catalog.Where(m => refused.Contains(m.MethodName)
                && m.Category is "Logical" or "Bitwise" or "Assignment"))
            .IsEmpty().Because(r.Dump());
        // Style & TextStyle has its | counterpart. Mask defines both for two Masks, so its swaps
        // stay, as an expression and as a compound assignment.
        await Assert.That(r.In("WithText")).Contains(m => m.Category == "Logical" && m.Replacement == "a | t")
            .Because(r.Dump());
        await Assert.That(r.In("Masks")).Contains(m => m.Category == "Logical" && m.Replacement.Contains("&"))
            .Because(r.Dump());
        await Assert.That(r.In("MaskAccumulate")).Contains(
                m => m.Category == "Assignment" && m.Replacement.Contains("&="))
            .Because(r.Dump());
        await Assert.That(r.Catalog).Contains(m => m.DeclaringType == "Probe.Merged" && m.Category == "Logical"
                && m.Replacement == "a & b")
            .Because(r.Dump());
    }

    private const string AddressOf = """
        namespace Probe;

        public static unsafe class Tokens
        {
            private static void Tokenize(int n, int** tokens, uint* size)
            {
                *tokens = null;
                *size = (uint)n;
            }

            private static void Fill(int* value) => *value = 7;

            public static int First(int n)
            {
                int* tokens;
                uint size;
                Tokenize(n, &tokens, &size);
                if (size == 0)
                {
                    return -1;
                }

                return tokens == null ? (int)size : tokens[0];
            }

            public static bool Filled(bool fill)
            {
                int value;
                if (fill && Fill2(&value))
                {
                    return value > 3;
                }

                return false;
            }

            private static bool Fill2(int* value)
            {
                *value = 7;
                return true;
            }

            // CONTROL: both locals are assigned before the call, so removing it compiles.
            public static int Assigned(int n)
            {
                int* tokens = null;
                uint size = 0;
                Tokenize(n, &tokens, &size);
                return (int)size;
            }

            // CONTROL: the address of a local that is already assigned.
            public static int Refill()
            {
                int value = 0;
                Fill(&value);
                return value;
            }
        }
        """;

    [Test]
    public async Task Taking_a_locals_address_counts_as_its_first_assignment()
    {
        var r = Snippets.RewriteWithEveryOperator(AddressOf);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.In("First")).DoesNotContain(m => m.Category is "BlockRemoval").Because(r.Dump());
        // && -> || would let `value` be read with Fill2 skipped.
        await Assert.That(r.In("Filled")).DoesNotContain(m => m.Category == "Logical").Because(r.Dump());
        await Assert.That(r.In("Assigned")).Contains(m => m.Category == "BlockRemoval").Because(r.Dump());
        await Assert.That(r.In("Refill")).Contains(m => m.Category == "BlockRemoval").Because(r.Dump());
    }

    private const string Holes = """
        namespace Probe;

        public static class Messages
        {
            public static string Describe(Task<string> content, int code) =>
                $"(Did you include a handler mapping for this event)? \nGot:\n{code + 1}\nContent:\n{content.Result}";

            public static async Task<string> Await(Task<string> content, int code) =>
                $"[{await content}] {code - 1:D3} {content.Result,8}";

            public static string Width(string name)
            {
                const int alignStandard = 13;
                const int columnWidth = 3 + 4 + 1;
                return $" {"ASCII printable characters",-(columnWidth * 2 + alignStandard + 1)} {name}";
            }
        }
        """;

    [Test]
    public async Task A_rewritten_interpolation_hole_is_parenthesised_and_its_alignment_left_alone()
    {
        var r = Snippets.Rewrite(Holes);
        await Snippets.AssertMutatedCompiles(r);

        var text = r.Mutated.SyntaxTrees.Single(t => t.FilePath.EndsWith("Snippet.cs")).ToString();
        await Assert.That(text).Contains("{(global::Mutato.MutantContext.GuardSync(");
        // The holes' own mutants stay.
        await Assert.That(r.In("Describe")).Contains(m => m.Category == "Arithmetic").Because(r.Dump());
        await Assert.That(r.In("Await")).Contains(m => m.Category == "Arithmetic").Because(r.Dump());
        // The alignment is a constant: nothing in it is mutated.
        await Assert.That(r.In("Width").Where(m => m.LineText.Contains("columnWidth * 2")
                && m.StartColumn > m.LineText.IndexOf(",-(", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
    }

    private const string Shadowed = """
        namespace Probe
        {
            public sealed class OnComplete
            {
                public static readonly OnComplete Instance = new();
            }

            public class Processor
            {
                public int Completed;

                protected virtual void OnComplete() => Completed++;

                public bool Receive(object message)
                {
                    if (message is OnComplete)
                        OnComplete();
                    else
                        return false;
                    return true;
                }
            }

            public sealed class Hub<T>
            {
                private interface IHubEvent { }

                private sealed class TryPull : IHubEvent
                {
                    public static TryPull Instance { get; } = new();
                }

                private sealed class Logic
                {
                    public int Pulls;

                    private void TryPull() => Pulls++;

                    public void OnEvent(IHubEvent e)
                    {
                        if (e is TryPull)
                            TryPull();
                    }
                }

                public static int Run()
                {
                    var logic = new Logic();
                    logic.OnEvent(TryPull.Instance);
                    return logic.Pulls;
                }
            }

            public sealed class Token { }

            // A constant shadows the type too, and `x is not Token` would bind (to `x is not 0`).
            public static class Lexer
            {
                private const int Token = 0;

                public static int IsToken(object x)
                {
                    if (x is Token)
                        return 1;
                    return 2;
                }
            }
        }
        """;

    [Test]
    public async Task A_type_test_flips_even_where_a_member_shadows_the_type_name()
    {
        var r = Snippets.Rewrite(Shadowed);
        await Snippets.AssertMutatedCompiles(r);

        var receive = r.In("Receive").Single(m => m.Category == "Pattern");
        var onEvent = r.In("OnEvent").Single(m => m.Category == "Pattern");
        var asm = r.LoadMutated();

        // The flip still means `is not` the TYPE: a message that IS an OnComplete is now refused.
        var processor = asm.CreateInstance("Probe.Processor")!;
        var receiveMethod = processor.GetType().GetMethod("Receive")!;
        var onComplete = asm.GetType("Probe.OnComplete")!.GetField("Instance")!.GetValue(null);
        await Assert.That((bool)receiveMethod.Invoke(processor, [onComplete])!).IsTrue();
        await Assert.That(Activation.With(receive.Id, () => (bool)receiveMethod.Invoke(processor, [onComplete])!))
            .IsFalse();

        var run = asm.GetType("Probe.Hub`1")!.MakeGenericType(typeof(int)).GetMethod("Run")!;
        await Assert.That((int)run.Invoke(null, null)!).IsEqualTo(1);
        await Assert.That(Activation.With(onEvent.Id, () => (int)run.Invoke(null, null)!)).IsEqualTo(0);

        // Flipped, it still tests the type, not the constant of the same name.
        var isToken = r.In("IsToken").Single(m => m.Category == "Pattern");
        var lexer = asm.GetType("Probe.Lexer")!.GetMethod("IsToken")!;
        var token = asm.CreateInstance("Probe.Token")!;
        await Assert.That((int)lexer.Invoke(null, [token])!).IsEqualTo(1);
        await Assert.That(Activation.With(isToken.Id, () => (int)lexer.Invoke(null, [token])!)).IsEqualTo(2)
            .Because(isToken.Replacement);
    }
}
