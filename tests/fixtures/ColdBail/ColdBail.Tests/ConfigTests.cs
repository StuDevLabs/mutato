using ColdBail;

namespace ColdBail.Tests;

public class ConfigTests
{
    // Fails within milliseconds under the Config.Threshold cctor mutant. That failure IS the
    // verdict, and how fast the cold run acts on it is what this fixture measures.
    [Fact]
    public void Threshold_pins_the_cctor()
    {
        Assert.Equal(15, Config.Threshold);
    }
}

// The reason the cold tail was unbounded on Polly, reproduced in miniature. `ObjectPool.Get()`
// mutants there made a pooled object come back null, which NREd inside a Task.Run, so a
// ManualResetEvent the test was waiting on was never Set — and the test sat on
// WaitHandle.WaitOneNoCheck forever.
//
// Why nothing else can catch it: the waiting thread executes NO IL, so not one of the woven
// checkpoints can fire (the cooperative deadline is structurally blind to it), and the process still
// burns steady background CPU from the runner's own threads, so process idleness is not a signal
// either. Leaving the process is the only way out, which is why both guards exit rather than cancel.
//
// Cold-only: MUTANT_ACTIVE_ID is set by the cold recipe alone (warm lanes activate mutants through
// the host protocol), so the baseline and the warm sweep never pay for this and stay green.
public class HangTests
{
    [Fact]
    public void Blocks_forever_during_a_cold_one_shot()
    {
        if (Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null)
        {
            using var neverSet = new ManualResetEvent(false);
            neverSet.WaitOne();
        }
    }
}
