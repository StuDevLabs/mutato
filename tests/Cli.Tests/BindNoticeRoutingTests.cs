using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// How an unsolicited <c>BIND</c> notice gets off the wire and into the run's tally. The
/// protocol's safety property is that a reader DISCARDS lines it wasn't waiting for — which is
/// exactly why the notice has to be claimed before that test runs, not after it.
/// </summary>
public class BindNoticeRoutingTests
{
    [Test]
    public async Task Bind_is_claimed_before_the_prefix_test_even_when_the_caller_wants_any_line()
    {
        // The coverage pass reads with prefix "" and hand-parses whatever comes back (it is
        // draining PRG heartbeats). Every line matches the empty prefix, so a BIND tested AFTER
        // the prefix would be returned as an ordinary reply and dropped by a caller that has no
        // idea what it is — losing every notice from the one worker that runs the whole suite.
        var seen = new List<BindNotice>();
        var stdout = new StringReader(string.Join('\n',
            "PRG 12",
            "BIND 1000 FSharp.Core, Version=11.0.0.0, Culture=neutral, PublicKeyToken=null",
            "COVERED 5 10 0"));

        var first = await Worker.ReadUntil(stdout, "", 5000, TimeProvider.System, seen.Add);

        await Assert.That(first).IsEqualTo("PRG 12");
        await Assert.That(seen).IsEmpty();

        var second = await Worker.ReadUntil(stdout, "", 5000, TimeProvider.System, seen.Add);

        // The notice is sidelined and read PAST: the caller gets the reply it was waiting for.
        await Assert.That(second).IsEqualTo("COVERED 5 10 0");
        await Assert.That(seen).Count().IsEqualTo(1);
        await Assert.That(seen[0].Count).IsEqualTo(1000);
        await Assert.That(seen[0].Assembly).Contains("Version=11.0.0.0");
    }

    [Test]
    public async Task A_worker_with_no_sink_still_discards_the_notice()
    {
        // For any reader the pool hasn't wired up, BIND is just another line nobody was waiting for.
        // It must never be mistaken for the reply.
        var stdout = new StringReader(string.Join('\n', "BIND 100 Some.Assembly, Version=1.0.0.0", "RES 7 3 0 0"));
        await Assert.That(await Worker.ReadUntil(stdout, "RES 7 ", 5000, TimeProvider.System)).IsEqualTo("RES 7 3 0 0");
    }

    [Test]
    public async Task A_malformed_bind_line_is_not_a_notice()
    {
        // WorkerProtocol's rule: a malformed line is never data. It falls through to the ordinary
        // discard path rather than being recorded as a zero-count miss on an empty name.
        await Assert.That(BindNotice.Parse("BIND notanumber Foo")).IsNull();
        await Assert.That(BindNotice.Parse("BIND 100")).IsNull();
        await Assert.That(BindNotice.Parse("BINDING 100 Foo")).IsNull();
        await Assert.That(BindNotice.Parse(null)).IsNull();
    }
}
