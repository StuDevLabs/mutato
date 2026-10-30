namespace Rewriter.Tests;

/// <summary>
/// The carve-out registry (#409, roadmap F1 + F2): one list of never-asserted contexts,
/// consulted by the String literal operator (a carved call's string arguments get no
/// mutant) and by BlockRemoval (a carved void call is not removed). Each context is
/// checked from both sides, against a look-alike user type with the same member names
/// that must still be mutated, and against the F2 keep-list: <c>Debug.Assert</c> and
/// <c>ThrowIf*</c> removals stay in the default set because they expose genuine gaps.
/// </summary>
public class CarveOutRegistryTests
{
    private const string Source = """
        using System;
        using System.Diagnostics;
        using Microsoft.Extensions.Logging;

        namespace CarveOuts
        {
            public sealed class Diagnostics : IDisposable
            {
                private readonly ILogger _log;

                public Diagnostics(ILogger log) => _log = log;

                public void Logging()
                {
                    _log.LogWarning("logged");
                }

                // Every spelling of the same ILogger call gets the same verdict.
                public void LoggingSpellings(ILogger? maybe)
                {
                    maybe?.LogWarning("conditional");
                    LoggerExtensions.LogWarning(_log, "static form");
                }

                // A carved call whose receiver or arguments do work: removing the statement
                // skips that work too, so the removal is a real mutant.
                public void CarvedCallsWithEffects()
                {
                    _log.LogInformation("next {N}", Next());
                    GetLogger().LogWarning("from a factory");
                    Trace.WriteIf(Check(), "checked");
                }

                private int _n;
                private int Next() => ++_n;
                private bool Check() => ++_n > 1;
                private ILogger GetLogger() { _n++; return _log; }

                public void TraceCalls()
                {
                    Trace.WriteLine("trace line");
                    Trace.TraceInformation("trace info");
                    System.Diagnostics.Trace.WriteIf(true, "trace if");
                    Trace.Flush();
                }

                public void DebugWrites()
                {
                    Debug.Write("debug write");
                    Debug.WriteLine("debug line");
                    Debug.WriteIf(true, "debug if");
                    Debug.WriteLineIf(true, "debug line if");
                    Debug.WriteLine($"state {_n} of {_log}");
                }

                public void Dispose()
                {
                    GC.SuppressFinalize(this);
                }

                // F2: assertion and guard removals stay; the message is still carved.
                public void Asserts(string? s)
                {
                    Debug.Assert(s is not null, "assert message");
                    Trace.Assert(s is not null, "trace assert message");
                    ArgumentNullException.ThrowIfNull(s);
                    if (s.Length == 0)
                    {
                        Debug.Fail("fail message");
                    }
                }
            }
        }

        // Look-alikes: user types sharing the BCL names. A type in the enclosing namespace
        // beats a using directive, so `Trace` and `GC` below bind to these, not System's.
        namespace LookAlike
        {
            public static class Trace
            {
                public static readonly System.Collections.Generic.List<string> Lines = new();
                public static void WriteLine(string s) => Lines.Add(s);
            }

            public static class GC
            {
                public static int Suppressed;
                public static void SuppressFinalize(object o) => Suppressed++;
            }

            public sealed class LookAlikes
            {
                public readonly System.Collections.Generic.List<string> Out = new();

                public void UserTrace()
                {
                    Trace.WriteLine("user trace");
                }

                public void UserGc()
                {
                    GC.SuppressFinalize(this);
                }

                // The user's own Write* method, named like Debug's.
                public void WriteLine(string s) => Out.Add(s);

                public void UserWrite()
                {
                    WriteLine("user write");
                }

                // A user log a test can read back: removing the call is a real mutant.
                public void UserLog(Audit audit)
                {
                    audit.Log("user log");
                }

                public void UserAssert(int x)
                {
                    Debug.Assert(x > 0, "user assert");
                }
            }

            public sealed class Audit
            {
                public readonly System.Collections.Generic.List<string> Entries = new();
                public void Log(string s) => Entries.Add(s);
            }

            public static class Debug
            {
                public static void Assert(bool c, string message) { if (!c) throw new InvalidOperationException(message); }
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(Source));

    [Test]
    public async Task Mutated_snippet_compiles() => await Snippets.AssertMutatedCompiles(R.Value);

    [Test]
    [Arguments("Logging")]
    [Arguments("LoggingSpellings")]
    [Arguments("TraceCalls")]
    [Arguments("DebugWrites")]
    [Arguments("Dispose")]
    public async Task A_carved_call_gets_neither_a_String_nor_a_BlockRemoval_mutant(string method)
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == method).ToList();
        await Assert.That(rows.Where(m => m.Category is "String" or "BlockRemoval")).IsEmpty().Because(R.Value.Dump());
    }

    [Test]
    public async Task A_carved_call_with_side_effecting_operands_keeps_its_removal()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "CarvedCallsWithEffects").ToList();
        await Assert.That(rows.Where(m => m.Category == "String")).IsEmpty().Because(R.Value.Dump());
        var removed = rows.Where(m => m.Category == "BlockRemoval").Select(m => m.Symbol).ToList();
        await Assert.That(removed).IsEquivalentTo([
                "remove LogInformation()",
                "remove LogWarning()",
                "remove WriteIf()"
            ])
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task Assert_and_ThrowIf_removals_stay_but_their_messages_are_carved()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "Asserts").ToList();
        await Assert.That(rows.Where(m => m.Category == "String")).IsEmpty().Because(R.Value.Dump());
        var removed = rows.Where(m => m.Category == "BlockRemoval").Select(m => m.Symbol).ToList();
        await Assert.That(removed.Count(s => s == "remove Assert()")).IsEqualTo(2).Because(R.Value.Dump());
        await Assert.That(removed).Contains("remove ThrowIfNull()").Because(R.Value.Dump());
        await Assert.That(removed).Contains("remove Fail()").Because(R.Value.Dump());
    }

    [Test]
    [Arguments("UserTrace")]
    [Arguments("UserWrite")]
    public async Task A_look_alike_user_call_keeps_both_mutants(string method)
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == method).ToList();
        await Assert.That(rows).Contains(m => m.Category == "String").Because(R.Value.Dump());
        await Assert.That(rows).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }

    [Test]
    public async Task A_user_Log_method_keeps_its_removal()
    {
        // Logging is matched by NAME for its message (the rule the String carve-out has
        // always used), but the call is only unobservable when the receiver is an ILogger.
        var rows = R.Value.Catalog.Where(m => m.MethodName == "UserLog").ToList();
        await Assert.That(rows).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }

    [Test]
    public async Task A_look_alike_Debug_Assert_keeps_its_message_mutant()
    {
        await Assert.That(R.Value.Catalog).Contains(m => m.MethodName == "UserAssert" && m.Category == "String")
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_look_alike_SuppressFinalize_is_still_removed()
    {
        await Assert.That(R.Value.Catalog).Contains(m => m.MethodName == "UserGc" && m.Category == "BlockRemoval")
            .Because(R.Value.Dump());
    }
}
