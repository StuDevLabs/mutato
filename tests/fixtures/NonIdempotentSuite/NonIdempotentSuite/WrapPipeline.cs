namespace NonIdempotentSuite;

// Library under test for the NON-IDEMPOTENT SUITE fixture. Nothing here is stateful — the
// non-idempotence lives entirely in the TEST project (see ../NonIdempotentSuite.Tests/
// WrapPipelineTests.cs). This type exists only so the fixture has a real mutant catalog:
// the suite must be a genuine mutation target, not an empty shell.
//
// Shape modelled on Brighter's message-transform pipeline, the suite that produced the
// real-world signal: a list of transform names folded into a "|Name|Name" description,
// plus an "OnceOnly" delivery counter.
public static class WrapPipeline
{
    // Folds the transform names into Brighter's pipeline description, e.g.
    // "|MySimpleTransform". Two String mutants — the "" seed and the "|" separator — both
    // covered and killed by the suite.
    public static string Describe(IEnumerable<string> transforms)
    {
        var description = "";
        foreach (var transform in transforms)
        {
            description = description + "|" + transform;
        }

        return description;
    }

    // Comparison mutants '> -> >=' and '> -> <='; pinned at the boundary by the suite.
    public static bool IsOnceOnly(int deliveries) => deliveries > 0;

    // Arithmetic mutant '+ -> -'; pinned by the suite.
    public static int NextDelivery(int deliveries) => deliveries + 1;
}
