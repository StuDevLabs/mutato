using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class RunModelTests
{
    private const string Catalog =
        """
        {"ev":"hello","ms":0,"schema":1,"title":"T","lanes":2,"cold_slots":1}
        {"ev":"catalog","ms":1,"root":"/r","files":[{"path":"b/Z.cs","lang":"csharp","text":"class Z\n{\n    int x = 1 + 2;\n}\n"},{"path":"a/A.cs","lang":"csharp","text":"a\r\nb\r\n"}],"mutants":[{"id":10,"file":0,"span":[3,13,3,18],"op":"Arithmetic","symbol":"+ -> -","replacement":"1 - 2","route":"warm"},{"id":11,"file":1,"span":[1,1,1,2],"op":"X","route":"cold"},{"id":12,"file":-1,"op":"IL","route":"warm","location":"T.M"}]}
        """;

    private static RunModel Run(params string[] feeds)
    {
        var model = new RunModel();
        foreach (var feed in feeds)
        {
            Take(model, feed);
        }
        return model;
    }

    private static void Take(RunModel model, string feed)
    {
        foreach (var line in feed.Split('\n'))
        {
            model.Apply(Feed.Parse(line)!.Value);
        }
    }

    [Test]
    public async Task The_catalog_sorts_files_and_buckets_the_unmapped()
    {
        var model = Run(Catalog);
        await Assert.That(model.Files.Select(static f => f.Path)).IsEquivalentTo(["a/A.cs", "b/Z.cs", "(unmapped)"]);
        await Assert.That(model.Find(10)!.File.Path).IsEqualTo("b/Z.cs");
        await Assert.That(model.Find(11)!.File.Path).IsEqualTo("a/A.cs");
        await Assert.That(model.Find(12)!.File.IsUnmapped).IsTrue();
        await Assert.That(model.Files.Select(static f => f.Index)).IsEquivalentTo([0, 1, 2]);
        await Assert.That((model.Files[1].Dir, model.Files[1].Name)).IsEqualTo(("b/", "Z.cs"));
        await Assert.That(model.Lanes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_files_lines_lose_their_newlines_whichever_kind_they_are()
    {
        var model = Run(Catalog);
        await Assert.That((model.Files[0].LineCount, model.Files[0].Line(2))).IsEqualTo((2, "b"));
        await Assert.That((model.Files[1].LineCount, model.Files[1].Line(3))).IsEqualTo((4, "    int x = 1 + 2;"));
        await Assert.That(model.Files[1].Line(9)).IsEqualTo("");
    }

    [Test]
    [Arguments(new[] { "src/P/a/", "src/P/", "src/P/b/c/" }, "src/P/")]
    [Arguments(new[] { "src/Pa/", "src/Pb/" }, "src/")]
    [Arguments(new[] { "x/", "y/" }, "")]
    public async Task Folders_read_from_the_deepest_one_they_share(string[] dirs, string shared) =>
        await Assert.That(SourceFile.CommonDir(dirs)).IsEqualTo(shared);

    [Test]
    public async Task A_span_maps_to_the_characters_it_covers_on_each_of_its_lines()
    {
        var file = Run(Catalog).Files[1];
        await Assert.That(file.SpanOnLine(new(3, 13, 3, 18), 3)).IsEqualTo((12, 17));
        await Assert.That(file.Line(3)[12..17]).IsEqualTo("1 + 2");
        await Assert.That(file.SpanOnLine(new(2, 1, 3, 9), 3)).IsEqualTo((4, 8));
        await Assert.That(file.SpanOnLine(new(3, 13, 3, 99), 3)).IsEqualTo((12, 18));
        await Assert.That(file.SpanOnLine(new(3, 13, 3, 18), 2)).IsNull();
    }

    [Test]
    public async Task A_warm_mutant_runs_then_settles_and_a_requeue_undoes_it()
    {
        var model = Run(Catalog);
        var mutant = model.Find(10)!;
        var version = mutant.File.Version;
        Take(model, """{"ev":"warm","ms":5,"lane":1,"id":10,"state":"start"}""");
        await Assert.That(mutant.Running).IsEqualTo(new Runner(1));
        await Assert.That(model.Lanes[1].Mutant).IsEqualTo(mutant);
        await Assert.That(mutant.File.Version).IsGreaterThan(version);
        await Assert.That(model.Tally.Running).IsEqualTo(1);
        Take(model, """{"ev":"warm","ms":9,"lane":1,"id":10,"state":"done","status":"killed"}""");
        await Assert.That(mutant.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(model.Lanes[1].Mutant).IsNull();
        Take(model, """{"ev":"warm","ms":9,"lane":1,"id":10,"state":"requeue"}""");
        await Assert.That(mutant.Status).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task A_lane_that_starts_again_without_a_done_drops_the_old_run()
    {
        var model = Run(
            Catalog,
            """{"ev":"warm","ms":5,"lane":0,"id":10,"state":"start"}""",
            """{"ev":"warm","ms":6,"lane":0,"id":12,"state":"start"}""");
        await Assert.That(model.Find(10)!.Running).IsNull();
        await Assert.That(model.Tally.Running).IsEqualTo(1);
    }

    [Test]
    public async Task Cold_runs_track_their_slots_and_verdicts_have_the_last_word()
    {
        var model = Run(
            Catalog,
            """{"ev":"sweep","ms":3,"warm":1,"no_coverage":0,"cold":1}""",
            """{"ev":"cold","ms":4,"id":11,"state":"start"}""",
            """{"ev":"cold","ms":5,"id":11,"state":"suite"}""");
        var mutant = model.Find(11)!;
        await Assert.That(model.ColdRunning).IsEquivalentTo([mutant]);
        await Assert.That(model.ColdQueued).IsEqualTo(0);
        await Assert.That(mutant.IsColdSuite).IsTrue();
        Take(model, """{"ev":"cold","ms":8,"id":11,"state":"done","status":"survived"}""");
        Take(model, """{"ev":"verdicts","ms":9,"mutants":[{"id":11,"status":"killed","killed_by":"T.Kills"}]}""");
        Take(model, """{"ev":"cold","ms":10,"id":11,"state":"done","status":"survived"}""");
        await Assert.That(model.ColdRunning).IsEmpty();
        await Assert.That((mutant.Status, mutant.KilledBy)).IsEqualTo((MutantStatus.Killed, "T.Kills"));
    }

    [Test]
    public async Task Uncovered_mutants_show_until_a_later_suite_reaches_them()
    {
        var model = Run(Catalog, """{"ev":"covered","ms":3,"uncovered":[10],"covering":{"11":4}}""");
        await Assert.That(model.Find(10)!.Status).IsEqualTo(MutantStatus.NoCoverage);
        await Assert.That(model.Find(11)!.Covering).IsEqualTo(4);
        Take(model, """{"ev":"covered","ms":4,"uncovered":[],"covering":{"10":2}}""");
        await Assert.That(model.Find(10)!.Status).IsEqualTo(MutantStatus.Pending);
    }

    [Test]
    public async Task Lanes_grow_as_named_but_never_past_the_cap()
    {
        var model = Run("""{"ev":"hello","ms":0,"schema":1,"version":"x","lanes":0,"cold_slots":1}""");
        await Assert.That(model.Lanes).IsEmpty();
        Take(model, Catalog);
        Take(model, """{"ev":"warm","ms":5,"lane":2,"id":10,"state":"start"}""");
        Take(model, """{"ev":"warm","ms":6,"lane":4000000000,"id":12,"state":"start"}""");
        Take(model, """{"ev":"respawn","ms":7,"lane":4000000000}""");
        await Assert.That(model.Lanes.Count).IsEqualTo(3);
        await Assert.That(model.Find(12)!.Running).IsNull();
    }

    [Test]
    public async Task A_feed_cut_off_mid_run_leaves_nothing_running()
    {
        var model = Run(
            Catalog,
            """{"ev":"warm","ms":5,"lane":0,"id":10,"state":"start"}""",
            """{"ev":"sweep","ms":6,"warm":1,"no_coverage":0,"cold":2}""");
        model.End();
        await Assert.That(model.IsCutOff).IsTrue();
        await Assert.That(model.Tally.Running).IsEqualTo(0);
        await Assert.That((model.IsSweeping, model.ColdQueued)).IsEqualTo((false, 0L));
    }

    [Test]
    public async Task A_feed_that_says_it_ended_is_not_cut_off()
    {
        var model = Run(Catalog, """{"ev":"end","ms":9,"exit_code":3}""");
        model.End();
        await Assert.That((model.IsCutOff, model.ExitCode)).IsEqualTo((false, 3));
    }

    [Test]
    public async Task Phases_keep_first_seen_order_and_their_last_detail()
    {
        var model = Run(
            """{"ev":"phase","ms":1,"name":"build","state":"start","detail":"restoring"}""",
            """{"ev":"phase","ms":2,"name":"host","state":"done","detail":"MTP"}""",
            """{"ev":"phase","ms":3,"name":"build","state":"done"}""");
        await Assert.That(model.Phases[0]).IsEqualTo(new Phase("build", PhaseState.Done, "restoring"));
        await Assert.That(model.Phases[1]).IsEqualTo(new Phase("host", PhaseState.Done, "MTP"));
    }

    [Test]
    public async Task Notes_file_under_the_stage_they_came_from_and_continuations_join_them()
    {
        var model = Run(
            """{"ev":"note","ms":1,"text":"  build up-to-date in 1s"}""",
            """{"ev":"phase","ms":2,"name":"coverage","state":"start"}""",
            """{"ev":"note","ms":3,"text":"  ! --recheck: the suite is not idempotent","warn":true}""",
            """{"ev":"note","ms":3,"text":"    Fix the shared state"}""",
            """{"ev":"note","ms":3,"text":"  build up-to-date in 2s"}""",
            """{"ev":"note","ms":3,"text":"    but a warning under it","warn":true}""",
            """{"ev":"phase","ms":4,"name":"sweep","state":"start"}""",
            """{"ev":"note","ms":5,"text":"  replay    : 2 kill(s)"}""");
        model.AddBadLines(1);
        model.AddBadLines(2);
        await Assert.That(model.Notes.Select(static n => (n.Index, n.Stage, n.Topic, n.Warn, n.More.Count)))
            .IsEquivalentTo([
                (0, Stage.Setup, "build", false, 0), (1, Stage.Coverage, "recheck", true, 1),
                (2, Stage.Coverage, "build", true, 1), (3, Stage.Sweep, "replay", false, 0),
                (4, Stage.Sweep, "gui", true, 0),
            ]);
        await Assert.That(model.Notes[4].Head).IsEqualTo("3 feed lines couldn't be read");
    }

    [Test]
    public async Task The_score_counts_timeouts_as_kills()
    {
        await Assert.That(new Tally(Killed: 6, Timeout: 2, Survived: 1, NoCoverage: 1).Score).IsEqualTo(80);
        await Assert.That(default(Tally).Score).IsNull();
    }

    [Test]
    public async Task The_runs_tally_leaves_data_mutants_out_and_the_files_keeps_them()
    {
        var model = Run(
            """{"ev":"catalog","ms":1,"files":[{"path":"A.cs","text":"a"}],"mutants":[{"id":1,"file":0},{"id":2,"file":0,"data":true}]}""");
        await Assert.That(model.Tally.Total).IsEqualTo(1);
        await Assert.That(model.Files[0].Tally.Total).IsEqualTo(2);
    }
}
