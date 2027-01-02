using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class NoteTests
{
    private static Note Read(string line) => Note.Parse(0, Stage.Coverage, line, warn: false);

    [Test]
    [Arguments(
        "  replay    : 371 kill(s) replayed their failing test with no mutant active in the same worker (1.7s of lane time)",
        "replay", "371 kills replayed their failing test with no mutant active in the same worker", "1.7s of lane time")]
    [Arguments(
        "  host: vstest — in-process VSTest adapter (x.dll), serial execution",
        "host", "vstest", "in-process VSTest adapter (x.dll), serial execution")]
    [Arguments(
        "  --recheck: unmutated suite ran twice clean, no first-touch-only mutants. State a mutant leaves behind isn't covered",
        "recheck", "unmutated suite ran twice clean, no first-touch-only mutants", "State a mutant leaves behind isn't covered")]
    [Arguments(
        "  budget    : + 0.00 ms/test (coverage pass: 180 ms) — clamped: they sum past the wall (in parallel)",
        "budget", "+ 0.00 ms/test", "(coverage pass: 180 ms) — clamped: they sum past the wall (in parallel)")]
    public async Task A_labelled_note_gives_its_topic_first_clause_and_rest(
        string line, string topic, string head, string rest)
    {
        var note = Read(line);
        await Assert.That((note.Topic, note.Head, note.Rest)).IsEqualTo((topic, head, rest));
    }

    [Test]
    [Arguments("  build up-to-date in 1.3s — reused instrumented X.dll", "build", "up-to-date in 1.3s")]
    [Arguments("  built + instrumented in 6.4s -> X.dll", "build", "built + instrumented in 6.4s -> X.dll")]
    [Arguments("  1 cold full-suite run(s), up to 8 at a time", "cold", "1 cold full-suite run, up to 8 at a time")]
    [Arguments("  history   12 mutant(s) → .mutato/history.json", "history", "12 mutants → .mutato/history.json")]
    [Arguments(
        "  second unmutated pass (recheck; --no-recheck skips it): re-running the suite …",
        "recheck", "second unmutated pass")]
    [Arguments("  → 4", "note", "→ 4")]
    public async Task A_note_without_a_label_borrows_one(string line, string topic, string head)
    {
        var note = Read(line);
        await Assert.That((note.Topic, note.Head)).IsEqualTo((topic, head));
    }

    [Test]
    public async Task The_sweeps_plan_belongs_to_the_sweep()
    {
        await Assert.That(Read("  1 cold full-suite run(s), up to 8 at a time").Stage).IsEqualTo(Stage.Sweep);
        await Assert.That(Read("  host: vstest").Stage).IsEqualTo(Stage.Coverage);
    }

    [Test]
    public async Task A_bang_warns_and_a_lane_is_a_topic()
    {
        var note = Read("  ! lane 3: worker recycled — it held 2 GB");
        await Assert.That(note.Warn).IsTrue();
        await Assert.That((note.Topic, note.Head, note.Rest)).IsEqualTo(("lane 3", "worker recycled", "it held 2 GB"));
    }

    [Test]
    public async Task A_paths_colon_is_no_label() =>
        await Assert.That(Read(@"  tests load C:\x\y.dll").Topic).IsEqualTo("tests");
}
