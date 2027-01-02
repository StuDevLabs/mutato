using System.Text.Json;

using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class FeedTests
{
    [Test]
    public async Task Reads_a_warm_done_line()
    {
        var line = Feed.Parse(
            """{"ev":"warm","ms":52400.5,"lane":3,"id":2101,"state":"done","status":"killed","coop":false,"hard":true}""");
        await Assert.That(line).IsEqualTo(new FeedLine(
            52400.5, new WarmEvent(MutantStatus.Killed, Hard: true) { Lane = 3, Id = 2101, State = WarmState.Done }));
    }

    [Test]
    public async Task The_event_name_may_come_last()
    {
        var line = Feed.Parse("""{"left_ms":1200,"ms":3,"ev":"eta"}""");
        await Assert.That(line).IsEqualTo(new FeedLine(3, new EtaEvent { LeftMs = 1200 }));
    }

    [Test]
    public async Task Events_fields_and_statuses_it_does_not_know_are_let_through()
    {
        await Assert.That(Feed.Parse("""{"ev":"telepathy","ms":1,"x":2}""")!.Value.Event).IsTypeOf<UnknownEvent>();
        await Assert.That(Feed.Parse("""{"ev":"note","ms":1,"text":"hi","colour":"red"}""")!.Value.Event)
            .IsEqualTo(new NoteEvent("hi"));
        await Assert.That(Feed.Parse("""{"ev":"cold","ms":1,"id":4,"state":"done","status":"exploded"}""")!.Value.Event)
            .IsEqualTo(new ColdEvent(MutantStatus.Unknown) { Id = 4, State = ColdState.Done });
        await Assert.That(Feed.Parse("""{"ev":"warm","ms":1,"lane":0,"id":4,"state":"unknown"}""")!.Value.Event)
            .IsEqualTo(new WarmEvent { Lane = 0, Id = 4, State = WarmState.Unknown });
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public async Task A_blank_line_is_skipped(string line) => await Assert.That(Feed.Parse(line)).IsNull();

    [Test]
    [Arguments("{not json")]
    [Arguments("[1]")]
    [Arguments("""{"ms":1}""")]
    [Arguments("""{"ev":"eta","ms":1}""")]
    [Arguments("""{"ev":"warm","ms":1,"lane":-1,"id":4,"state":"start"}""")]
    [Arguments("""{"ev":"catalog","ms":1,"mutants":[{"id":1,"span":[1,2,3]}]}""")]
    public async Task A_line_that_is_not_an_event_is_an_error(string line) =>
        await Assert.That(() => Feed.Parse(line)).Throws<JsonException>();

    [Test]
    public async Task A_mutant_without_a_file_is_unmapped()
    {
        var line = Feed.Parse(
            """{"ev":"catalog","ms":0,"files":[],"mutants":[{"id":1,"op":"Arithmetic","route":"cold"}]}""");
        var mutant = ((CatalogEvent)line!.Value.Event).Mutants![0];
        await Assert.That(mutant).IsEqualTo(new MutantEntry(Op: "Arithmetic", Route: Route.Cold) { Id = 1 });
        await Assert.That(mutant.File).IsEqualTo(-1);
    }
}
