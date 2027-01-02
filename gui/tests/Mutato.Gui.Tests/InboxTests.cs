using Microsoft.Extensions.Time.Testing;

using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class InboxTests
{
    [Test]
    public async Task Reading_takes_the_lines_counts_the_garbage_and_closes()
    {
        var arrivals = 0;
        var inbox = new Inbox(() => arrivals++);
        inbox.Fill(new StringReader(
            """
            {"ev":"note","ms":1,"text":"a"}

            nope
            {"ev":"\ud800","ms":1}
            {"ev":"end","ms":2,"exit_code":0}
            """));
        var (lines, badLines, isEnd) = inbox.TakeAll();
        await Assert.That((lines.Count, badLines, isEnd, arrivals)).IsEqualTo((2, 2, true, 5));
        await Assert.That(inbox.TakeAll().Lines).IsEmpty();
    }

    [Test]
    public async Task A_paced_replay_waits_for_each_lines_time_and_ignores_one_that_is_no_time()
    {
        var clock = new FakeTimeProvider();
        var waits = new List<double>();
        var pace = new Pace(2, clock, wait =>
        {
            waits.Add(wait.TotalMilliseconds);
            clock.Advance(wait);
        });
        var inbox = new Inbox(static () =>
        {
        });
        inbox.Fill(
            new StringReader(
                """
                {"ev":"note","ms":100,"text":"a"}
                {"ev":"note","ms":-5,"text":"b"}
                {"ev":"note","ms":1e300,"text":"c"}
                {"ev":"note","ms":180,"text":"d"}
                """),
            pace);
        await Assert.That(inbox.TakeAll().Lines.Count).IsEqualTo(4);
        await Assert.That(waits).IsEquivalentTo([50.0, 40.0]);
    }
}
