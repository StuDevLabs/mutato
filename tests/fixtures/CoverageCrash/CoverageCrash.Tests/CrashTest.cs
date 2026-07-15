using System.Runtime.CompilerServices;
using CoverageCrash;

namespace CoverageCrash.Tests;

public class CrashTest
{
    // A distinctively-named, non-inlined method so it shows up by name in the overflow's
    // stack frames (like FastEndpoints' ReflectionExtensions.IsComplexType did).
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RecurseForeverMarker(int n) => RecurseForeverMarker(n + 1) + 1;

    // Models a target whose baseline aborts the whole worker process mid-suite: FastEndpoints'
    // Debug build stack-overflows uncatchably in recursive request validation (Release is
    // green). Crucially, the runtime's "Stack overflow." banner lands in the MIDDLE of stderr —
    // after ~9 KB of the suite's own logging — so a fixed head/tail window elides it. mutato's
    // crash digest must anchor on the runtime banner and surface it wherever it is.
    [Fact]
    public void Baseline_stack_overflows_after_a_log_preamble_and_the_banner_must_be_surfaced()
    {
        // Stand in for the suite's pre-crash logging: shove the banner far from both ends.
        // Newline-terminated, like real log output — so the runtime's "Stack overflow." banner
        // lands on its own line (as it does after FastEndpoints' ASP.NET request logs).
        Console.Error.WriteLine(new string('x', 9000));
        Console.Error.Flush();
        var sink = RecurseForeverMarker(0);   // uncatchable StackOverflowException -> aborts the worker
        Assert.Equal(2, Calc.Add(1, sink));   // never reached
    }
}
