using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

/// <summary>Replays feeds recorded from real runs and checks the model's tally against the run's own summary. A change
/// to the writer that the reader misreads shows here first.</summary>
public sealed class RecordedFeedTests
{
    [Test]
    [Arguments("sample.feed.jsonl")]
    [Arguments("html2markdown.feed.jsonl")]
    public async Task A_recorded_feed_matches_its_summary(string name)
    {
        var inbox = new Inbox(static () =>
        {
        });
        using var reader = File.OpenText(Path.Combine(AppContext.BaseDirectory, "feeds", name));
        inbox.Fill(reader);
        var (lines, badLines, isEnd) = inbox.TakeAll();
        var model = new RunModel();
        foreach (var line in lines)
        {
            model.Apply(line);
        }

        await Assert.That((badLines, isEnd, model.IsFinished)).IsEqualTo((0, true, true));
        var tally = model.Tally;
        var summary = model.Summary!;
        await Assert.That((tally.Pending, tally.Running)).IsEqualTo((0, 0));
        // The summary's `killed` counts timeouts in, as the score does.
        await Assert.That((long)tally.Killed + tally.Timeout).IsEqualTo(summary.Killed);
        await Assert.That((long)tally.Survived).IsEqualTo(summary.Survived);
        await Assert.That((long)tally.NoCoverage).IsEqualTo(summary.NoCoverage);
        await Assert.That((long)tally.CompileError).IsEqualTo(summary.CompileError);
        var planned = ((HelloEvent)lines[0].Event).Lanes;
        await Assert.That((uint)model.Lanes.Count).IsLessThanOrEqualTo(planned);
        await Assert.That(model.Files.Where(static f => !f.IsUnmapped).All(static f => f.LineCount > 1)).IsTrue();
    }

    [Test]
    public async Task A_demo_run_ends_with_every_mutant_decided()
    {
        var model = new RunModel();
        foreach (var line in DemoRun.Lines(500))
        {
            model.Apply(line);
        }
        var tally = model.Tally;
        await Assert.That((tally.Total, tally.Pending + tally.Running, model.ExitCode)).IsEqualTo((500, 0, 0));
        await Assert.That(model.Files.Count).IsGreaterThan(5);
    }
}
