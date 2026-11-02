// The behaviours where the in-process xUnit 4 driver has to do what MTP's adapter does, or a verdict
// moves. XunitV3FourFidelityTests runs this on both hosts and compares.
namespace XunitV3FourFidelity;

public static class Rules
{
    // Killed only by a theory row. A host that treats the theory as one case still kills it, but
    // reports a different number of passes against the covering set.
    public static int Twice(int x) => x * 2;

    // Only a test class's Dispose checks this one: every test body passes under the mutant.
    public static int TestCleanupBalance() => 2 + 3;

    // Only a class fixture's Dispose checks this one, after every test has reported.
    public static int ClassCleanupBalance() => 4 + 3;

    // Only the pipeline startup calls this, and a test checks what it got.
    public static int StartupValue() => 6 + 5;

    // Nothing checks this: the survivor that shows a host isn't simply killing everything.
    public static int Unchecked(int x) => x + 1;
}
