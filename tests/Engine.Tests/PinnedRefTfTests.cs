namespace Engine.Tests;

public class PinnedRefTfTests
{
    [Fact]
    public void Auto_tf_honours_the_tfm_the_tests_projectreference_pins()
    {
        // The lib multi-targets netstandard2.0;net10.0; the test's ProjectReference pins the
        // LOWER netstandard2.0 (AdditionalProperties="TargetFramework=netstandard2.0") — exactly
        // AesExtra's shape (#78). With NO --tf, auto-detect must resolve to netstandard2.0 (what
        // the test actually consumes), not the lib's max net10.0. Before the fix it picked the
        // max, derived a phantom obj/Debug/net10.0/ path, left the real netstandard2.0 obj
        // assembly up-to-date -> the target's Csc was skipped -> "single-pass build produced no
        // mutant catalog" (mutate exits 1, which Parity.Check's 0/2 contract rejects). So this
        // test failing on revert IS the regression signal.
        var (mutate, report) = Parity.Check("PinnedRefTf",
            "PinnedRefTf/PinnedRefTf.csproj",
            "PinnedRefTf.Tests/PinnedRefTf.Tests.csproj",
            baselineOnly: false,
            env: null);

        // A catalog was produced against the pinned (netstandard2.0) build — the whole point.
        Assert.NotNull(report);
        Assert.Contains(report!, m => m.File.EndsWith("Calc.cs") && m.Mutato == "Arithmetic");
        Assert.Contains(report!, m => m.File.EndsWith("Calc.cs") && m.Mutato == "Comparison");
        // And mutato announced it honoured the pinned TFM (no --tf steering needed).
        Assert.Contains("honouring the TFM the test pins on the target: netstandard2.0", mutate.StdOut);
    }
}
