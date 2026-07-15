namespace CeProbe;

// Literals in constant-required contexts. If a literal/string mutator wraps the
// literal in a `Sel(id)==id ? mut : orig` ternary, that ternary is NON-constant,
// so any context that requires a compile-time constant fails:
//   - `case 5:` / `case "x":`  -> CS0150 "A constant value is expected"
//   - `const int C = 5;`       -> CS0133 "not a compile-time constant"
//   - `[Attr(5)]`              -> CS0182 "not a valid attribute argument"
//   - `void M(int p = 5)`      -> CS1736 default parameter must be a constant
//   - `goto case 5;`           -> CS0159/CS0150
public static class ConstContext
{
    public const int ConstField = 5;      // literal in a const initializer

    public static string Switch(int k)
    {
        switch (k)
        {
            case 5:            // literal in a case label
                return "five";
            case 10:
                goto case 5;   // literal in a goto case
            default:
                return "other";
        }
    }

    public static string SwitchStr(string k) => k switch
    {
        "a" => "A",            // string literal in a switch-expression arm pattern
        "b" => "B",
        _ => "?",
    };

    public static int WithDefault(int p = 7) => p;   // literal as default parameter

    [System.Obsolete("msg since 3")]                 // literal in an attribute argument
    public static int Attributed() => 42;
}
