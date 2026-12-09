using Mutato.Cli;

namespace Cli.Tests;

/// <summary>A worker's reply is waited for within a silence limit: a line in time is read, silence past it gives up.
/// </summary>
public class WorkerReadTimeoutTests
{
    /// <summary>A worker that has gone quiet: its next line never comes.</summary>
    sealed class Silent : TextReader
    {
        public override Task<string?> ReadLineAsync() => new TaskCompletionSource<string?>().Task;
    }

    [Test]
    public async Task A_read_that_completes_in_time_wins()
    {
        await Assert.That(await Worker.CompletesWithin(Task.FromResult<string?>("RES 1"), 10_000, TimeProvider.System)).IsTrue();
        await Assert.That(await Worker.ReadUntil(new StringReader("PRG 1\nRES 1 0"), "RES ", 10_000, TimeProvider.System))
            .IsEqualTo("RES 1 0");
    }

    [Test]
    public async Task Silence_past_the_limit_gives_up()
    {
        await Assert.That(await Worker.CompletesWithin(new Silent().ReadLineAsync(), 50, TimeProvider.System)).IsFalse();
        await Assert.That(await Worker.ReadUntil(new Silent(), "RES ", 50, TimeProvider.System)).IsNull();
    }
}
