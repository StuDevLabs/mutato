namespace Probe;
public static class Tricky
{
    // THE IL bug: C# emits cgt.un for a reference !=. The Cecil path mutated it to
    // signed clt -> InvalidProgramException. At source it can only become ==.
    public static bool RefNotNull(object? a) => a != null;

    // String + is a call to String.Concat, not an arithmetic add. Must NOT be
    // mutated as +/- arithmetic.
    public static string Concat(string a, string b) => a + b;

    // Unsigned comparison: C# emits unordered IL; signed IL mutation is invalid.
    // At source, > -> <= is trivially valid for uint.
    public static bool UGreater(uint a, uint b) => a > b;

    // Enum equality (== lowered to numeric ceq on the underlying type).
    public static bool IsRed(System.ConsoleColor c) => c == System.ConsoleColor.Red;

    // Real numeric arithmetic — SHOULD be mutated.
    public static int Add(int a, int b) => a + b;
}
