// Declarative Hex1b widget tree for the mutation-testing cockpit.
// Rebuilt from a DashboardSnapshot on every frame (Hex1bApp.Invalidate).
using E31.Shared;
using Hex1b;
using Hex1b.Charts;
using Hex1b.Input;
using Hex1b.Theming;
using Hex1b.Widgets;

namespace Hex1bDemo;

public static class DashboardUi
{
    private static readonly Hex1bColor KilledColor = Hex1bColor.FromRgb(80, 220, 100);
    private static readonly Hex1bColor SurvivedColor = Hex1bColor.FromRgb(255, 85, 85);
    private static readonly Hex1bColor TimeoutColor = Hex1bColor.FromRgb(240, 200, 60);
    private static readonly Hex1bColor TimeoutHardColor = Hex1bColor.FromRgb(255, 150, 40);
    private static readonly Hex1bColor NoCoverColor = Hex1bColor.Gray;
    private static readonly Hex1bColor DimColor = Hex1bColor.DarkGray;
    private static readonly Hex1bColor AccentColor = Hex1bColor.FromRgb(120, 180, 255);

    public static Hex1bWidget Build(RootContext ctx, DashboardSnapshot s, Action quit)
    {
        return ctx.VStack(v =>
        [
            v.InfoBar(
                " dotnet-mutato · Acme.Resilience ",
                $" phase: {s.PhaseLabel} ",
                $" elapsed: {s.Elapsed.TotalSeconds,6:F1}s "),
            (s.Summary is null ? BuildLive(v, s) : BuildSurvivors(v, s)).Fill(),
            v.InfoBar(s.Summary is null
                ?
                [
                    " q quit ",
                    $" {s.Finished}/{s.Total} mutants ",
                    $" {SimRun.Workers} warm workers + cold lane ",
                ]
                :
                [
                    " run complete — q to quit ",
                    $" score {s.Summary.Score:F1}% ",
                    $" {s.Summary.Survived} survivors ",
                ]),
        ]).InputBindings(b =>
        {
            b.Key(Hex1bKey.Q).Global().Action(_ => quit(), "Quit");
            b.Key(Hex1bKey.Escape).Global().Action(_ => quit(), "Quit");
        });
    }

    // ── Live run view ──────────────────────────────────────────────────

    private static Hex1bWidget BuildLive(WidgetContext<VStackWidget> v, DashboardSnapshot s)
    {
        double pct = s.Total == 0 ? 0 : 100.0 * s.Finished / s.Total;
        return v.HStack(h =>
        [
            h.VStack(left =>
            [
                left.Border(b =>
                [
                    b.Progress(s.Finished, 0, s.Total),
                    b.HStack(t =>
                    [
                        t.Text($" {s.Finished,4}/{s.Total} ({pct,3:F0}%)   "),
                        Colored(t, KilledColor, $"✓ {s.Killed} killed   "),
                        Colored(t, TimeoutColor, $"⧖ {s.TimeoutCoop + s.TimeoutHard} timeout   "),
                        Colored(t, SurvivedColor, $"✗ {s.Survived} survived   "),
                        Colored(t, NoCoverColor, $"○ {s.NoCoverage} no-cover"),
                    ]),
                ]).Title(" progress "),
                left.Border(b => [.. s.Phases.Select(p => PhaseLine(b, p))]).Title(" pipeline "),
                left.Border(b => [.. WorkerLanes(b, s)]).Title(" workers "),
                left.Border(b => [.. OutcomeChart(b, s)]).Title(" outcomes ").Fill(),
            ]).FillWidth(3),
            h.Border(
                h.List(s.Recent)
                    .ItemTemplate(item =>
                    {
                        var m = item.Item;
                        var (color, tag) = OutcomeStyle(m.Outcome);
                        return item.HStack(r =>
                        [
                            Colored(r, color, $" {tag,-9}"),
                            r.Text($"#{m.Id,3} {m.File}:{m.Line}  {m.Operator}").Ellipsis().FillWidth(),
                            Colored(r, DimColor, $"{m.ElapsedMs,5}ms "),
                        ]);
                    })
                    .ItemKey(m => m.Id)
            ).Title($" results ({s.Finished}) ").FillWidth(2),
        ]);
    }

    private static Hex1bWidget PhaseLine(WidgetContext<VStackWidget> b, PhaseRow p)
    {
        return p.Status switch
        {
            PhaseStatus.Done => b.HStack(r =>
            [
                Colored(r, KilledColor, $" ✓ {p.Phase,-9}"),
                Colored(r, DimColor, $"{p.Elapsed.TotalSeconds,6:F1}s  {p.Detail}"),
            ]),
            PhaseStatus.Running => b.HStack(r =>
            [
                Colored(r, AccentColor, $" ▶ {p.Phase,-9}"),
                r.Text($"         {p.Detail}").Ellipsis(),
            ]),
            _ => Colored(b, DimColor, $" · {p.Phase,-9}"),
        };
    }

    private static IEnumerable<Hex1bWidget> WorkerLanes(WidgetContext<VStackWidget> b, DashboardSnapshot s)
    {
        // Lanes 1..7 are warm workers; lane 0 is the cold subprocess lane.
        for (int w = 1; w <= SimRun.Workers; w++)
        {
            yield return WorkerLane(b, $"w{w}", s.Lanes[w]);
        }
        yield return WorkerLane(b, "cold", s.Lanes[0]);
    }

    private static Hex1bWidget WorkerLane(WidgetContext<VStackWidget> b, string label, SimMutant? m)
    {
        if (m is null)
        {
            return Colored(b, DimColor, $" {label,-5} idle");
        }
        return b.HStack(r =>
        [
            Colored(r, AccentColor, $" {label,-5} "),
            r.Text($"#{m.Id,3} {m.File}:{m.Line}  {m.Operator}").Ellipsis(),
        ]);
    }

    private static IEnumerable<Hex1bWidget> OutcomeChart(WidgetContext<VStackWidget> b, DashboardSnapshot s)
    {
        var items = new List<ChartItem>();
        AddIfAny(items, "killed", s.Killed, KilledColor);
        AddIfAny(items, "t-coop", s.TimeoutCoop, TimeoutColor);
        AddIfAny(items, "t-hard", s.TimeoutHard, TimeoutHardColor);
        AddIfAny(items, "survived", s.Survived, SurvivedColor);
        AddIfAny(items, "no-cover", s.NoCoverage, NoCoverColor);
        if (items.Count == 0)
        {
            yield return Colored(b, DimColor, " waiting for first results…");
            yield break;
        }
        yield return b.BreakdownChart(items);
        yield return b.Legend(items).ShowValues().ShowPercentages();
    }

    private static void AddIfAny(List<ChartItem> items, string label, int count, Hex1bColor color)
    {
        if (count > 0)
        {
            items.Add(new ChartItem(label, count, color));
        }
    }

    // ── Completed run: survivors view ──────────────────────────────────

    private static Hex1bWidget BuildSurvivors(WidgetContext<VStackWidget> v, DashboardSnapshot s)
    {
        var sum = s.Summary!;
        return v.HStack(h =>
        [
            h.VStack(left =>
            [
                left.Text(""),
                left.FigletText($"{sum.Score:F1}%"),
                Colored(left, AccentColor, "   mutation score"),
                left.Text(""),
                Colored(left, KilledColor, $"   ✓ killed       {sum.Killed,4}  (+{sum.TimeoutCoop} coop, +{sum.TimeoutHard} hard timeouts)"),
                Colored(left, SurvivedColor, $"   ✗ survived     {sum.Survived,4}"),
                Colored(left, NoCoverColor, $"   ○ no coverage  {sum.NoCoverage,4}"),
                left.Text($"     total        {sum.Total,4}   wall {sum.Wall.TotalSeconds:F1}s"),
                left.Text(""),
                left.BreakdownChart(FinalChartItems(sum)),
                left.Legend(FinalChartItems(sum)).ShowValues().ShowPercentages(),
            ]).FillWidth(2),
            h.Border(
                h.List(s.Survivors)
                    .ItemTemplate(item =>
                    {
                        var m = item.Item;
                        return item.VStack(r =>
                        [
                            r.HStack(t =>
                            [
                                Colored(t, AccentColor, $" #{m.Id,3} "),
                                t.Text($"{m.File}:{m.Line}:{m.Column}  {m.Operator}{(m.Cold ? "  [cold]" : "")}").Ellipsis(),
                            ]),
                            Colored(r, SurvivedColor, $"      - {m.Original}"),
                            Colored(r, KilledColor, $"      + {m.Mutated}"),
                            r.Text(""),
                        ]);
                    })
                    .ItemHeight(4)
                    .ItemKey(m => m.Id)
            ).Title($" survivors ({s.Survivors.Count}) — the tests missed these ").FillWidth(3),
        ]);
    }

    private static List<ChartItem> FinalChartItems(RunSummary sum)
    {
        var items = new List<ChartItem>();
        AddIfAny(items, "killed", sum.Killed, KilledColor);
        AddIfAny(items, "t-coop", sum.TimeoutCoop, TimeoutColor);
        AddIfAny(items, "t-hard", sum.TimeoutHard, TimeoutHardColor);
        AddIfAny(items, "survived", sum.Survived, SurvivedColor);
        AddIfAny(items, "no-cover", sum.NoCoverage, NoCoverColor);
        return items;
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static (Hex1bColor Color, string Tag) OutcomeStyle(MutantOutcome outcome) => outcome switch
    {
        MutantOutcome.Killed => (KilledColor, "✓ killed"),
        MutantOutcome.TimeoutCoop => (TimeoutColor, "⧖ t-coop"),
        MutantOutcome.TimeoutHard => (TimeoutHardColor, "⧗ t-hard"),
        MutantOutcome.Survived => (SurvivedColor, "✗ SURVIVE"),
        _ => (NoCoverColor, "○ no-cov"),
    };

    private static Hex1bWidget Colored<TParent>(WidgetContext<TParent> ctx, Hex1bColor color, string text)
        where TParent : Hex1bWidget
        => ctx.ThemePanel(t => t.Set(GlobalTheme.ForegroundColor, color), ctx.Text(text));
}
