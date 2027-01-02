using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Controls;

namespace Mutato.Gui.Views;

/// <summary>The score and outcome counts (or, with a file open, the selected mutant), what each warm lane and cold
/// slot is running, and the legend.</summary>
internal static class Sidebar
{
    /// <summary>How long after its worker died a lane says it's respawning, when nothing else says it's back.</summary>
    private const double RespawnMs = 900;

    public static Visual Create(RunView run) =>
        Ui.Ground(
            new ScrollViewer(Column(
                16,
                new ComputedVisual(() => run.File is not null && run.Selected is { } mutant
                    ? CreateDetail(run, mutant)
                    : CreateScore(run)),
                CreateLanes(run),
                CreateCold(run),
                CreateLegend()).Padding(new InsetsF64(14, 12)))
            { Name = "Run details" },
            new GroundLook(static p => p.Panel) { Sides = new InsetsF64(1, 1, 0, 0) })
            // Larger text gets a wider sidebar, up to where it would crowd out the code.
            .Width(static () => 270 * Math.Clamp(Ui.TextScale, 1, 1.5));

    /// <summary>A column whose rows take its whole width.</summary>
    private static VStack Column(double spacing, params ReadOnlySpan<Visual> rows)
    {
        foreach (var row in rows)
        {
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        return new VStack(rows) { Spacing = spacing, HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    private static HStack Heading(string label, Func<string>? right = null) =>
        new(
            Ui.Line(label, TextKind.Overline, static p => p.Dim), Ui.Space(),
            Ui.Line(() => right?.Invoke() ?? "", TextKind.Overline, static p => p.Dim));

    private static VStack CreateScore(RunView run) =>
        Column(
            8,
            Heading("Score"),
            new HStack(
                Ui.Line(
                    () => (run.Model.Summary?.Score ?? run.Model.Tally.Score) is { } score ? $"{score:0.0}%" : "—",
                    TextKind.Display, static p => p.Text).Shrink(0).Id("score"),
                Ui.Line(
                    () => run.Model switch
                    {
                        { Summary: not null } => "final",
                        { IsSweeping: true } => "so far",
                        { IsCatalogKnown: true, IsFinished: false } => "waiting for the sweep",
                        _ => "",
                    },
                    TextKind.BodySmall, static p => p.Dim))
            { Spacing = 8 },
            new Grid { ColumnSpacing = 6, RowSpacing = 6 }
                .Columns(Track.Share(1), Track.Share(1))
                .Cell(0, 0, Count(run, static t => t.Killed, "killed", static p => p.Killed))
                .Cell(0, 1, Count(run, static t => t.Survived, "survived", static p => p.Survived))
                .Cell(1, 0, Count(run, static t => t.Timeout, "timeout", static p => p.Timeout))
                .Cell(1, 1, Count(run, static t => t.NoCoverage, "no coverage", static p => p.NoCoverage)));

    private static Visual Count(
        RunView run, Func<Tally, int> count, string label, Func<Palette, ThemeColor> color) =>
        Ui.Ground(
            new VStack(
                Ui.Line(() => Show.Count(count(run.Model.Tally)), TextKind.Readout, static p => p.Text),
                Key(color, label)),
            new GroundLook(static p => p.Raised) { Radius = 6 }, new InsetsF64(8, 5))
            .HorizontalAlignment(HorizontalAlignment.Stretch);

    private static HStack Key(Func<Palette, ThemeColor> color, string label) =>
        new(
            new Mark(8, color).VerticalAlignment(VerticalAlignment.Center),
            Ui.Line(label, TextKind.BodySmall, static p => p.Dim))
        { Spacing = 5 };

    private static VStack CreateDetail(RunView run, Mutant mutant)
    {
        // Everything that can change while the mutant is open reads it through this.
        Mutant Now()
        {
            run.Follow(mutant.File);
            return mutant;
        }

        var file = mutant.File;
        return Column(
            8,
            Heading("Mutant", () => $"#{mutant.Id}"),
            new HStack(CreatePill(Now)),
            Fact("operator", () => mutant.Op),
            Fact("change", () => mutant.Replacement switch
            {
                "" => "removed",
                { } replacement => $"→ {replacement.ReplaceLineEndings(" ")}",
                null => mutant.Symbol,
            }),
            file.IsUnmapped
                ? Fact("where", () => mutant.Location ?? "")
                : Fact("where", () => file.Name, $":{mutant.FirstLine}"),
            Fact("route", () => mutant.Route == Route.Cold ? "cold one-shot" : "warm"),
            new If(
                () => run.Model is not null && mutant.Covering is not null,
                () => Fact("covering tests", () => $"{run.Model.Find(mutant.Id)?.Covering}")),
            Ui.Prose(() => Why(Now()), static p => p.Dim),
            new If(
                () => Now().Detail is { Length: > 0 },
                () => Ui.Ground(
                    new TextBlock(() => string.Join('\n', Now().Detail!.Split('\n').Take(4)))
                    {
                        Kind = TextKind.Caption,
                    }.Color(static () => Palette.Now.Dim),
                    new GroundLook(static p => p.CodeBackground) { Radius = 5 }, new InsetsF64(8, 6))
                    .HorizontalAlignment(HorizontalAlignment.Stretch)));
    }

    private static Visual CreatePill(Func<Mutant> mutant)
    {
        ThemeColor Color(Palette palette) => palette.Of(mutant());

        return Ui.Ground(
            new HStack(
                new Mark(8, Color, () => mutant().Running is not null).VerticalAlignment(VerticalAlignment.Center),
                Ui.Line(
                    () => mutant() switch
                    {
                        { Running: { Lane: { } lane } } => $"running · lane {lane + 1}",
                        { Running: not null } => "running cold",
                        var settled => settled.Status.Label,
                    },
                    TextKind.BodySmall, static p => p.Text).Id("status"))
            { Spacing = 6 },
            new GroundLook(static p => p.Raised, Color) { Radius = 11 }, new InsetsF64(9, 3));
    }

    /// <param name="end">The end of the value, which is never cut.</param>
    private static HStack Fact(string name, Func<string> value, string end = "") =>
        new(
            Ui.Line(name, TextKind.BodySmall, static p => p.Dim).Shrink(0), Ui.Space(),
            new HStack(
                Ui.Line(value, TextKind.Caption, static p => p.Text).Shrink(1),
                Ui.Line(end, TextKind.Caption, static p => p.Text).Shrink(0))
            { Shrink = 1 })
        { Spacing = 8 };

    /// <summary>What the status means for this mutant, in a sentence.</summary>
    internal static string Why(Mutant mutant)
    {
        var tests = mutant.Covering is { } covering ? Show.Plural(covering, "covering test") : null;
        return mutant switch
        {
            { Running: not null } => $"Running its {tests ?? "covering tests"} now.",
            { Status: MutantStatus.Killed, KilledBy: { } test } when TestNames.IsReadable(test) =>
                $"Killed by {TestNames.Short(test)}",
            { Status: MutantStatus.Killed, IsSettled: true } => "Killed.",
            { Status: MutantStatus.Killed } => "Killed. The test that failed arrives with the final verdicts.",
            { Status: MutantStatus.Survived } => (mutant.Covering is 1 ? "Its one covering test"
                    : tests is null ? "Every covering test"
                        : $"All {tests}") + " passed with this mutant active: nothing asserts on it.",
            { Status: MutantStatus.Timeout, WasHardKilled: true } =>
                "Overran its budget and the worker was hard-killed. Scored as a kill.",
            { Status: MutantStatus.Timeout } =>
                "Overran its budget; the await guard stopped it. Scored as a kill.",
            { Status: MutantStatus.NoCoverage } => "No test reached this code in the coverage pass.",
            { Status: MutantStatus.CompileError } => "This mutant doesn't compile; it's left out of the score.",
            _ => "Queued.",
        };
    }

    private static VStack CreateLanes(RunView run) =>
        Column(
            4,
            Heading("Warm workers", () =>
            {
                var lanes = run.Model.Lanes;
                return $"{lanes.Count(static l => l.Mutant is not null)}/{lanes.Count} busy";
            }),
            Rows(() => Enumerable.Range(0, run.Model.Lanes.Count), static lane => lane, lane => CreateLane(run, lane)));

    private static ForEach<T, TKey> Rows<T, TKey>(
        Func<IEnumerable<T>> items,
        Func<T, TKey> key,
        Func<T, Visual> create) where TKey : notnull =>
        new(items, key, item => create(item.Value).HorizontalAlignment(HorizontalAlignment.Stretch));

    private static Button CreateLane(RunView run, int index)
    {
        Lane Lane() => run.Model.Lanes[index];

        bool IsRespawning() =>
            Lane() is { Mutant: null, RespawnedMs: { } at } && run.NowMs - at < RespawnMs && !run.Model.IsFinished;

        return Ui.Bare(
            new HStack(
                new Mark(8, p => p.OfLane(index), () => Lane().Mutant is not null)
                    .VerticalAlignment(VerticalAlignment.Center),
                Ui.Line($"{index + 1}", TextKind.Caption, static p => p.Dim).MinWidth(16),
                Ui.Line(
                    () => Lane().Mutant is { } mutant ? $"{Place(mutant)} {mutant.Op}"
                        : IsRespawning() ? "respawning…"
                            : "idle",
                    TextKind.Caption,
                    p => Lane().Mutant is not null ? p.Text : IsRespawning() ? p.Timeout : p.Faint).Grow(1),
                Ui.Line(
                    () => Lane().Mutant is { } mutant ? Since(run, mutant) : "",
                    TextKind.Caption,
                    static p => p.Dim).Shrink(0))
            {
                Spacing = 6,
            },
            () =>
            {
                if (Lane().Mutant is { } mutant)
                {
                    run.Open(mutant);
                }
            }).IsEnabled(() => Lane().Mutant is not null);
    }

    private static VStack CreateCold(RunView run) =>
        Column(
            4,
            Heading("Cold one-shots", () => $"{Show.Count(run.Model.ColdQueued)} queued"),
            new If(
                () => run.Model.ColdRunning.Count == 0,
                () => Ui.Line("idle", TextKind.Caption, static p => p.Faint).Margin(new InsetsF64(4, 1))),
            Rows(() => run.Model.ColdRunning.ToArray(), static m => m.Id, mutant => Ui.Bare(
                new HStack(
                    new Mark(8, static p => p.Cold, static () => true).VerticalAlignment(VerticalAlignment.Center),
                    Ui.Line(
                        () => run.Model.Find(mutant.Id)?.IsColdSuite == true
                            ? $"{Place(mutant)} · suite"
                            : Place(mutant),
                        TextKind.Caption, static p => p.Text).Grow(1),
                    Ui.Line(() => Since(run, mutant), TextKind.Caption, static p => p.Dim).Shrink(0))
                { Spacing = 6 },
                () => run.Open(mutant))));

    private static string Place(Mutant mutant) =>
        mutant.File.IsUnmapped
            ? mutant.Location ?? $"#{mutant.Id}"
            : $"{Path.GetFileNameWithoutExtension(mutant.File.Name)}:{mutant.FirstLine}";

    private static string Since(RunView run, Mutant mutant) => Show.Duration(run.NowMs - mutant.SinceMs);

    private static VStack CreateLegend() =>
        Column(
            4,
            Heading("Legend"),
            new Grid { ColumnSpacing = 6, RowSpacing = 4 }
                .Columns(Track.Share(1), Track.Share(1))
                .Cell(0, 0, Key(static p => p.Pending, "pending"))
                .Cell(0, 1, Key(static p => p.OfLane(1), "running (lane)"))
                .Cell(1, 0, Key(static p => p.Killed, "killed"))
                .Cell(1, 1, Key(static p => p.Survived, "survived"))
                .Cell(2, 0, Key(static p => p.Timeout, "timeout"))
                .Cell(2, 1, Key(static p => p.NoCoverage, "no coverage"))
                .Cell(3, 0, Key(static p => p.Cold, "cold one-shot"))
                .Cell(3, 1, Key(static p => p.CompileError, "compile error")));
}
