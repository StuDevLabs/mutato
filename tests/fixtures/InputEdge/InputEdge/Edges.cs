using System.Text.RegularExpressions;

namespace InputEdge;

// The #101 audit named three C#-14 shapes that killed peer source-rewrite engines outright.
// mutato is not-applicable to each BY CONSTRUCTION:
//   * `(out v) =>` (modifier-only lambda param -> param.Type null NRE): mutato never reads a
//     lambda/parameter's declared .Type.
//   * a local named `field` in an accessor (CS9273): that shape is a compile error for ANY
//     author under C#-14, and mutato has no rename operator, so it never introduces `field`.
//   * an interpolated string in a literal slot -> `(LiteralExpressionSyntax)` hard cast throws:
//     embodied below. mutato has no such cast, so it flows through untouched.
// This file is ALSO the fault-injection target for the boundary regression
// (CSC_MUT_FAULT_FILE=Edges.cs): a forced throw here must be contained, leaving Ordinary.cs
// fully mutated and the run reporting normally.
public static class Edges
{
    // Interpolated string in a literal-shaped slot: an engine that hard-casts the argument to
    // LiteralExpressionSyntax throws InvalidCastException. mutato never casts, so it flows through.
    public static Regex Matcher(string suffix) => new Regex($"^a{suffix}$");
}
