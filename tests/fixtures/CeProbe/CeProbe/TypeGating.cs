namespace CeProbe;

// The ticket hypothesises ROR/AOR firing on string/reference operands (CS0019).
// mutato's BinaryCandidates() asks the semantic model and returns no relational/
// arithmetic candidates unless BOTH operands are numeric — so `name == null` should
// yield ONLY the equality negation `!=`, never four `<`/`>=` mutants.
public static class TypeGating
{
    public static bool NullCheck(string? name) => name == null;      // expect: only == -> !=

    public static bool RefEquals(object a, object b) => a == b;      // expect: only == -> !=

    public static bool StrEquals(string a, string b) => a != b;     // expect: only != -> ==

    public static bool NumCompare(int a, int b) => a < b;           // control: < -> <=, >=

    public static string Concat(string a, string b) => a + b;      // '+' on string: expect no '-' mutant
}
