using Mutato.Cli;

namespace Cli.Tests;

/// <summary>When the mascot may draw: the gates that keep escape bytes out of output nobody is
/// watching.</summary>
public class MascotTests
{
    [Test]
    [Arguments("never", false)]
    [Arguments("off", false)]
    [Arguments("0", false)]
    [Arguments("always", true)]
    [Arguments("on", true)]
    [Arguments(null, false)] // auto — the CI env var this suite runs under forces plain
    [Arguments("nonsense", false)] // unparseable degrades to auto, never to an error
    public async Task The_plain_gate_beats_every_mode(string? flag, bool _)
    {
        // Whatever the flag says, --plain wins: the mascot must never write escape bytes into
        // output nobody is watching. (`always` skips the capability heuristics, not this.)
        await Assert.That(Mascot.ShouldShow(Mascot.ParseMode(flag), plain: true)).IsFalse();
    }

    [Test]
    public async Task Never_beats_an_otherwise_capable_terminal()
    {
        await Assert.That(Mascot.ShouldShow(Mascot.Mode.Never, plain: false)).IsFalse();
    }

    // Exclusive: this sets the process-global TERM_PROGRAM. What Write emits is read back from
    // TUnit's per-test capture of Console.Out rather than by swapping the writer, which would
    // break TUnit's own logging (TUnit0055).
    [Test, NotInParallel]
    public async Task Drawing_into_redirected_output_writes_nothing()
    {
        // The byte-stability guarantee, enforced rather than trusted: Write is reachable even when
        // the gate says no (a caller could skip ShouldShow), and under a redirected stdout it must
        // emit nothing rather than a stream of escape bytes.
        //
        // TERM_PROGRAM is forced so protocol detection SUCCEEDS — otherwise this passes merely
        // because the test host looks like a dumb terminal, which is the same green tick an
        // entirely unguarded implementation would get.
        var priorTerm = Environment.GetEnvironmentVariable("TERM_PROGRAM");
        try
        {
            Environment.SetEnvironmentVariable("TERM_PROGRAM", "ghostty");
            var drew = Mascot.Write(captionMarkup: "[bold]x[/]");

            await Assert.That(drew).IsEqualTo(Mascot.WriteResult.NotDrawn);
            await Assert.That(TestContext.Current!.GetStandardOutput()).IsEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERM_PROGRAM", priorTerm);
        }
    }

    [Test]
    public async Task The_flag_overrides_the_environment_variable()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_MASCOT");
        try
        {
            Environment.SetEnvironmentVariable("MUTATO_MASCOT", "always");
            await Assert.That(Mascot.ParseMode("never")).IsEqualTo(Mascot.Mode.Never);
            await Assert.That(Mascot.ParseMode(null)).IsEqualTo(Mascot.Mode.Always);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_MASCOT", prior);
        }
    }
}
