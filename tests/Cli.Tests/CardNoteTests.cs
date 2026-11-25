using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The interactive run files the engine's notes into cards by reading their plain prose back into a topic, the
/// text and a warning mark (<see cref="CardNote"/>), so the plain output those notes print stays byte-identical.
/// These are the shapes the engine writes today.
/// </summary>
public class CardNoteTests
{
    [Test]
    [Arguments("  budget    : + 0.54 ms/test of dispatch", "budget", "+ 0.54 ms/test of dispatch", false)]
    [Arguments("  --recheck: unmutated suite ran twice clean", "recheck", "unmutated suite ran twice clean", false)]
    [Arguments("  ! lane 2: worker recycled — drifted", "lane 2", "worker recycled — drifted", true)]
    [Arguments("  cold probe: 3 cold mutant(s) killed", "cold probe", "3 cold mutant(s) killed", false)]
    [Arguments("  history   856 mutant(s) → ~/.cache/x.bin", "history", "856 mutant(s) → ~/.cache/x.bin", false)]
    [Arguments("  58 cold full-suite run(s), up to 16 at a time", "cold", "58 cold full-suite run(s), up to 16 at a time", false)]
    [Arguments("  ! a warm worker has asked for X.dll at least 40 times", "warm", "a warm worker has asked for X.dll at least 40 times", true)]
    public async Task Reads_topic_text_and_warning_from_a_note_line(string line, string topic, string text, bool warn)
    {
        var note = CardNote.Parse(line);

        await Assert.That(note.Topic).IsEqualTo(topic);
        await Assert.That(note.Text).IsEqualTo(text);
        await Assert.That(note.Warn).IsEqualTo(warn);
    }

    [Test]
    [Arguments("  note      : drift watch recycled 4 warm worker(s)", true)]
    [Arguments("  history   856 mutant(s) → ~/.cache/x.bin", true)]
    [Arguments("  3 surviving mutants (test gaps):", false)] // the survivor dump's header: printed, not filed
    public async Task Only_a_line_with_its_own_label_counts_as_a_report_note(string line, bool labelled)
    {
        await Assert.That(CardNote.Parse(line).Labelled).IsEqualTo(labelled);
    }

    [Test]
    public async Task A_comma_decimal_score_keeps_its_separator_in_block_digits()
    {
        // de-DE formats 87.5 as "87,5": the block font has no ',' and used to drop it, reading "875%".
        await Assert.That(RunCards.BigDigits("87,5%", "#fff")).IsEquivalentTo(RunCards.BigDigits("87.5%", "#fff"));
    }

    [Test]
    [Arguments("    State accumulates across runs, so every warm lane is drifting", true)] // FirstTouchScan's explanation
    [Arguments("      #130   CalendarHelper.cs:123:39   Killed → Survived", true)] // a list under a history note
    [Arguments("  replay    : 30 kill(s) replayed", false)]
    public async Task A_line_indented_past_a_note_continues_the_note_above(string line, bool continues)
    {
        await Assert.That(CardNote.IsContinuation(line)).IsEqualTo(continues);
    }
}
