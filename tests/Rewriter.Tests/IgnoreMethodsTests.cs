using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// <c>ignore-methods</c>: the project's own carve-outs, in Stryker.NET's glob syntax so
/// <c>init --from-stryker</c> imports the list as-is. A matched call or constructor gets no
/// mutant anywhere inside it, and the statement that only makes it is not removed, the
/// treatment the registry gives <c>Debug.Assert</c>. It covers a project's own
/// throw helpers and exception messages, which no built-in registry can know about.
/// </summary>
public class IgnoreMethodsTests
{
    private const string Source = """
        using System;
        using System.Threading.Tasks;

        namespace Lib.Errors
        {
            public static class ThrowHelper
            {
                public static void ThrowWildcard(string what) => throw new InvalidOperationException(what);
                public static int ThrowRange(int got) => throw new ArgumentOutOfRangeException(nameof(got), got, "range");
            }
        }

        namespace Lib
        {
            using Lib.Errors;
            using static Lib.Errors.ThrowHelper;

            public sealed class LibException : Exception
            {
                public LibException(string message) : base(message + "!") { }
            }

            public sealed class PrimaryException(int x) : Exception("primary " + (x + 7));

            public class Uses
            {
                private int _n;

                public void Qualified(int x)
                {
                    ThrowHelper.ThrowWildcard("qualified " + (x + 1));
                }

                public void Unqualified(int x)
                {
                    // spelled without its type: only the resolved name says it is Lib.Errors'
                    ThrowWildcard("unqualified " + (x - 1));
                }

                public int Assigned(int x)
                {
                    _n = ThrowRange(x * 2);
                    return _n;
                }

                public Exception Constructed(int x) => new LibException("built " + (x + 3));

                public LibException TargetTyped(int x)
                {
                    LibException e = new("target typed " + (x + 4));
                    return e;
                }

                public async Task Awaited(int x)
                {
                    await Report(x + 5);
                }

                private Task Report(int x) => Task.CompletedTask;

                public void Kept(int x)
                {
                    Record(x + 6);
                }

                private void Record(int x) => _n = x;

                public int DirectReturn(int x) => ThrowRange(x);

                public int BlockReturn(int x)
                {
                    return ThrowHelper.ThrowRange(x);
                }
            }
        }
        """;

    private static readonly string[] Patterns = ["Lib.Errors.*.Throw*", "*Exception.ctor", "Report"];

    [Test]
    public async Task Nothing_inside_an_ignored_call_is_mutated_and_it_is_not_removed()
    {
        var r = Snippets.Rewrite(Source, gated: [
            GatedOperator.GuardRemoval,
            GatedOperator.AssignmentRemoval,
            GatedOperator.CallRemoval
        ],
            ignoreMethods: Patterns);
        await Snippets.AssertMutatedCompiles(r);

        foreach (var method in new[]
        {
            "Qualified",
            "Unqualified",
            "Assigned",
            "Constructed",
            "TargetTyped",
            "Awaited"
        })
        {
            // Assigned keeps its `return _n`, which makes no call
            var leaked = r.In(method).Where(m => m.Category != "Return").ToArray();
            await Assert.That(leaked).IsEmpty().Because($"{method}\n{r.Dump()}");
        }

        // a return of an ignored call keeps the call: no `return 0` in its place
        foreach (var method in new[] { "DirectReturn", "BlockReturn" })
        {
            await Assert.That(r.In(method)).IsEmpty().Because($"{method}\n{r.Dump()}");
        }

        // `: base(message + "!")` is a constructor call to an ignored *Exception.ctor too
        await Assert.That(r.In(".ctor").Where(m => m.DeclaringType.EndsWith("LibException", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
        // and so is a primary constructor's base call
        await Assert.That(r.Catalog.Where(m => m.DeclaringType.EndsWith("PrimaryException", StringComparison.Ordinal)))
            .IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Calls_no_pattern_names_are_still_mutated()
    {
        var r = Snippets.Rewrite(Source, ignoreMethods: Patterns);

        await Assert.That(r.In("Kept").Select(m => m.Category)).Contains("Arithmetic").Because(r.Dump());
        await Assert.That(r.In("Kept").Select(m => m.Category)).Contains("BlockRemoval").Because(r.Dump());
    }

    [Test]
    public async Task Without_patterns_the_same_calls_are_mutated()
    {
        var r = Snippets.Rewrite(Source);

        foreach (var method in new[]
        {
            "Qualified",
            "Unqualified",
            "Awaited",
            "DirectReturn",
            "BlockReturn"
        })
        {
            await Assert.That(r.In(method)).IsNotEmpty().Because($"{method}\n{r.Dump()}");
        }

        // An exception's message only feeds a diagnostic, pattern or not.
        await Assert.That(r.In("Constructed")).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.DeclaringType.EndsWith("PrimaryException", StringComparison.Ordinal)))
            .IsNotEmpty().Because(r.Dump());
    }

    [Test]
    [Arguments("ThrowWildcard", true)] // a bare name matches the last segment
    [Arguments("ThrowHelper.ThrowWildcard", true)] // as written
    [Arguments("throwhelper.throwwildcard", true)] // case is ignored, as in Stryker
    [Arguments("Lib.Errors.ThrowHelper.ThrowWildcard", true)] // resolved, though not written so
    [Arguments("Throw*", true)]
    [Arguments("Lib.*.ThrowWildcard", false)] // `*` is one segment: Lib.Errors.ThrowHelper is two
    [Arguments("Wildcard", false)] // not a whole segment
    [Arguments("ThrowHelper", false)] // the type is not the method
    public async Task Patterns_follow_strykers_glob_rules(string pattern, bool ignored)
    {
        var r = Snippets.Rewrite(Source, ignoreMethods: [pattern]);

        await Assert.That(r.In("Qualified").Any()).IsEqualTo(!ignored).Because(r.Dump());
    }
}
