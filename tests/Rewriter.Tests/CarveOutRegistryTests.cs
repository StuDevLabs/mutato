namespace Rewriter.Tests;

/// <summary>
/// The carve-out registry (#409, roadmap F1 + F2): one list of never-asserted contexts,
/// consulted by the String literal operator (a carved call's string arguments get no
/// mutant) and by BlockRemoval (a carved void call is not removed). Each context is
/// checked from both sides, against a look-alike user type with the same member names
/// that must still be mutated. Declared invariants (<c>Debug.Assert</c>, <c>ThrowIf*</c>)
/// are carved whole: no mutant inside them, and no removal.
/// </summary>
public class CarveOutRegistryTests
{
    private const string Source = """
        using System;
        using System.Diagnostics;
        using System.Threading;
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

                // Declared invariants: nothing inside them is mutated, nor are they removed.
                // Only the `if` condition below is left to mutate.
                public void Asserts(string? s, int n)
                {
                    Debug.Assert(s is not null && n > 0, "assert message");
                    Trace.Assert(s is not null, "trace assert message");
                    ArgumentNullException.ThrowIfNull(s);
                    ArgumentOutOfRangeException.ThrowIfGreaterThan(n, 10 - 1);
                    ObjectDisposedException.ThrowIf(n == 5, this);
                    if (s.Length == 0)
                    {
                        Debug.Fail("fail message");
                    }
                }

                // A cancellation checkpoint is hygiene, not behaviour: never removed.
                public void Checkpoints(CancellationToken ct, CancellationTokenSource cts)
                {
                    ct.ThrowIfCancellationRequested();
                    cts.Token.ThrowIfCancellationRequested();
                    _n++;
                }
            }
        }

        // A library's own invariant helpers (#764): a method whose [Conditional] symbols are all
        // DEBUG or TRACE is a declared invariant, like Debug.Assert. Any other symbol is not.
        namespace Conditionals
        {
            public static class Checks
            {
                [Conditional("DEBUG")]
                public static void IsNotNull(object? o, string name)
                {
                    if (o is null) throw new ArgumentNullException(name);
                }

                [Conditional("TRACE")]
                public static void Traced(string message, int n) { }

                [Conditional("DEBUG"), Conditional("TRACE")]
                public static void DebugOrTrace(string message, int n) { }

                // Named like an ILogger method: the [Conditional] rule decides first.
                [Conditional("DEBUG")]
                public static void LogDebug(string message, int n) { }

                [Conditional("TRACE")]
                public static void Log(string message, int n) { }
            }

            public abstract class Checked
            {
                [Conditional("DEBUG")]
                public virtual void Validate(int n) { }

                [Conditional("LOGGING")]
                public virtual void Report(int n) { }
            }

            public sealed class Derived : Checked
            {
                public override void Validate(int n) { }
                public override void Report(int n) { }
            }

            public static class Hooks
            {
                [Conditional("LOGGING")]
                public static void Note(string message, int n) { }

                // Compiled in when ANY of its symbols is defined.
                [Conditional("DEBUG"), Conditional("LOGGING")]
                public static void Mixed(string message, int n) { }

                // Symbols are case-sensitive.
                [Conditional("debug")]
                public static void LowerCase(string message, int n) { }

                [Conditional("LOGGING")]
                public static void Log(string message, int n) { }
            }

            public static class Guards
            {
                public static void NotNull(object? o, string name)
                {
                    if (o is null) throw new ArgumentNullException(name);
                }
            }

            public sealed class Users
            {
                // Only the `_n++` line is left to mutate.
                public void DebugAndTraceConditionals(string? s, int n, Derived d)
                {
                    Checks.IsNotNull(s, "user debug check");
                    Checks.Traced("user trace " + s, n + 1);
                    Checks.DebugOrTrace("user either " + s, n + 1);
                    Checks.LogDebug("user log debug " + s, n + 1);
                    Checks.Log("user log " + s, n + 1);
                    d.Validate(n - 1);
                    Debug.Print("printed " + s);
                    Debug.Indent();
                    _n++;
                }

                public void LoggingConditional(string? s, int n)
                {
                    Hooks.Note("note " + s, n + 1);
                }

                public void MixedConditional(string? s, int n)
                {
                    Hooks.Mixed("mixed " + s, n + 1);
                }

                public void LowerCaseConditional(string? s, int n)
                {
                    Hooks.LowerCase("lower " + s, n + 1);
                }

                public void LoggingConditionalLog(string? s, int n)
                {
                    Hooks.Log("hook log", n + 1);
                }

                public void LoggingConditionalOverride(int n, Derived d)
                {
                    d.Report(n + 1);
                }

                // The same shape without [Conditional]: still mutated and removed.
                public void UserGuard(string? s)
                {
                    Guards.NotNull(s, "user guard");
                }

                private int _n;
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

                // The user's own checkpoint, named like CancellationToken's.
                public void ThrowIfCancellationRequested() => Out.Add("checked");

                public void UserCheckpoint()
                {
                    ThrowIfCancellationRequested();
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
    public async Task Asserts_and_ThrowIf_guards_get_no_mutant_at_all()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "Asserts").ToList();
        await Assert.That(rows).IsNotEmpty().Because(R.Value.Dump());
        await Assert.That(rows.All(m => m.LineText.Contains("if (s.Length == 0)"))).IsTrue().Because(R.Value.Dump());
    }

    [Test]
    public async Task A_DEBUG_or_TRACE_Conditional_method_is_carved_like_an_assert()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "DebugAndTraceConditionals").ToList();
        await Assert.That(rows).IsNotEmpty().Because(R.Value.Dump());
        await Assert.That(rows.All(m => m.LineText.Contains("_n++"))).IsTrue().Because(R.Value.Dump());
    }

    [Test]
    [Arguments("LoggingConditional")]
    [Arguments("MixedConditional")]
    [Arguments("LowerCaseConditional")]
    public async Task A_method_conditional_on_any_other_symbol_keeps_its_mutants(string method)
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == method).ToList();
        await Assert.That(rows.Select(m => m.Category).Distinct())
            .IsEquivalentTo(["String", "Arithmetic", "BlockRemoval"])
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_LOGGING_conditional_Log_helper_loses_only_its_message_mutant()
    {
        // The Log* name rule, as for any user `Log`: the message is never asserted, the call is.
        var rows = R.Value.Catalog.Where(m => m.MethodName == "LoggingConditionalLog").ToList();
        await Assert.That(rows.Select(m => m.Category).Distinct())
            .IsEquivalentTo(["Arithmetic", "BlockRemoval"])
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task An_override_of_a_LOGGING_conditional_method_keeps_its_mutants()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "LoggingConditionalOverride").ToList();
        await Assert.That(rows.Select(m => m.Category).Distinct())
            .IsEquivalentTo(["Arithmetic", "BlockRemoval"])
            .Because(R.Value.Dump());
    }

    [Test]
    public async Task A_user_guard_without_Conditional_keeps_its_mutants()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "UserGuard").ToList();
        await Assert.That(rows).Contains(m => m.Category == "String").Because(R.Value.Dump());
        await Assert.That(rows).Contains(m => m.Category == "BlockRemoval").Because(R.Value.Dump());
    }

    [Test]
    public async Task A_cancellation_checkpoint_is_not_removed()
    {
        var rows = R.Value.Catalog.Where(m => m.MethodName == "Checkpoints").ToList();
        await Assert.That(rows).IsNotEmpty().Because(R.Value.Dump());
        await Assert.That(rows.All(m => m.LineText.Contains("_n++"))).IsTrue().Because(R.Value.Dump());
    }

    [Test]
    public async Task A_look_alike_checkpoint_is_still_removed()
    {
        await Assert.That(R.Value.Catalog)
            .Contains(m => m.MethodName == "UserCheckpoint" && m.Category == "BlockRemoval")
            .Because(R.Value.Dump());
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
