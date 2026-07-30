using NonIdempotentSuite;

namespace NonIdempotentSuite.Tests;

// ===========================================================================================
// NON-IDEMPOTENT SUITE fixture.
//
// This suite PASSES the first time it runs in a process and FAILS the second time it runs in
// the SAME process. Nothing about a mutant is required to trigger it: the UNMUTATED suite is
// already non-idempotent.
//
// Why: two of the tests below write to `static` fields of this test class and never reset
// them. A `static` lives for the life of the PROCESS, not the life of a test run, so a warm
// worker that drains many mutants through one process replays the suite against whatever the
// previous replay left behind. The first replay observes 1 registered transform / 1 delivery;
// the second observes 2, and the exact-value asserts fail.
//
// This is a faithful reduction of Brighter's real behaviour, which is where the signal came
// from: `MessageWrapCleanupTests` asserts the transform-pipeline description equals
// "|MySimpleTransform" but on a second in-process run gets "|MySimpleTransform|MySimpleTransform",
// and its "OnceOnly" test asserts a delivery count of 1 but gets 2.
//
// The counterpart fixture, tests/fixtures/FirstTouchCache, is deliberately IDEMPOTENT, so the
// two signals can be tested independently.
//
// All tests live in ONE class on purpose: an xUnit class is a single test collection, so they
// run serially and the shared static state below is never touched concurrently. The failure is
// TEMPORAL (run 1 vs run 2), not a concurrency race.
// ===========================================================================================
public class WrapPipelineTests
{
    // ---- The accumulating state. This is the whole point of the fixture. ----

    // Brighter's transform registry is process-wide and its test registers into it without
    // ever unregistering. Run 1 leaves one entry behind; run 2 appends a second.
    static readonly List<string> RegisteredTransforms = [];

    // Brighter's "OnceOnly" delivery counter, likewise never reset between runs.
    static int s_deliveries;

    // NON-IDEMPOTENT #1. Registers a transform into PROCESS-WIDE state and never unregisters
    // it, then asserts the pipeline description EXACTLY.
    //   run 1: RegisteredTransforms == ["MySimpleTransform"]                    -> "|MySimpleTransform"                   PASS
    //   run 2: RegisteredTransforms == ["MySimpleTransform","MySimpleTransform"] -> "|MySimpleTransform|MySimpleTransform" FAIL
    [Fact]
    public void Wrap_pipeline_describes_exactly_one_transform()
    {
        RegisteredTransforms.Add("MySimpleTransform");

        Assert.Equal("|MySimpleTransform", WrapPipeline.Describe(RegisteredTransforms));
    }

    // NON-IDEMPOTENT #2. Advances a PROCESS-WIDE delivery counter and asserts it is 1.
    //   run 1: 0 -> 1  PASS
    //   run 2: 1 -> 2  FAIL
    [Fact]
    public void OnceOnly_delivers_the_message_exactly_once()
    {
        s_deliveries = WrapPipeline.NextDelivery(s_deliveries);

        Assert.Equal(1, s_deliveries);
        Assert.True(WrapPipeline.IsOnceOnly(s_deliveries));
    }

    // ---- Idempotent controls. These keep the mutant catalog honest (they cover the
    // ---- comparison/arithmetic/string mutation points) and pass on every run.

    [Fact]
    public void Describe_of_an_empty_pipeline_is_empty()
    {
        Assert.Equal("", WrapPipeline.Describe([]));
    }

    [Fact]
    public void Describe_pins_the_separator()
    {
        Assert.Equal("|a|b", WrapPipeline.Describe(["a", "b"]));
    }

    [Fact]
    public void IsOnceOnly_pins_the_boundary()
    {
        Assert.False(WrapPipeline.IsOnceOnly(0));
        Assert.True(WrapPipeline.IsOnceOnly(1));
    }

    [Fact]
    public void NextDelivery_pins_the_increment()
    {
        Assert.Equal(4, WrapPipeline.NextDelivery(3));
    }
}
