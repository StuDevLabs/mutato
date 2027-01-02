using Mutato.Gui.Model;

using TimeProvider = System.TimeProvider;

namespace Mutato.Gui.Tests;

public sealed class OptionsTests
{
    private static Options Parse(params string[] args) => Options.Parse(args, static _ =>
    {
    });

    [Test]
    public async Task Without_a_replay_or_a_demo_the_feed_is_live()
    {
        await Assert.That(Parse().IsLive).IsTrue();
        await Assert.That(Parse("--replay", "a.jsonl").IsLive).IsFalse();
        await Assert.That(Parse("--demo", "20").IsLive).IsFalse();
    }

    [Test]
    public async Task A_replay_loads_at_once_at_speed_0_or_up_to_a_time()
    {
        await Assert.That(Parse("--demo", "20").IsInstant).IsFalse();
        await Assert.That(Parse("--demo", "20", "--speed", "0").IsInstant).IsTrue();
        await Assert.That(Parse("--demo", "20", "--until", "1.5").IsInstant).IsTrue();
        await Assert.That(Parse("--demo", "20", "--until", "1.5").UntilMs).IsEqualTo(1_500);
        await Assert.That(Parse("--speed", "0").IsInstant).IsFalse().Because("a live feed comes when it comes");
    }

    [Test]
    public async Task An_argument_of_a_newer_mutato_is_reported_and_skipped()
    {
        var ignored = new List<string>();

        var options = Options.Parse(["--title", "mine", "--sparkle", "--show", "A.cs"], ignored.Add);

        await Assert.That(ignored).IsEquivalentTo(["--sparkle"]);
        await Assert.That(options.Show).IsEqualTo("A.cs");
    }

    [Test]
    public async Task A_replay_that_cant_be_read_says_so_in_the_log()
    {
        var inbox = new Inbox(static () =>
        {
        });

        FeedSource.Start(Parse("--replay", "/no/such.feed.jsonl", "--speed", "0"), inbox, TimeProvider.System);

        var (lines, _, isEnd) = inbox.TakeAll();
        await Assert.That(lines.Single().Event).IsTypeOf<NoteEvent>();
        await Assert.That(isEnd).IsTrue();
    }
}
