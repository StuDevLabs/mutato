using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>The run's frame: its title and clock, a chip per phase, and the progress bar split by outcome.</summary>
internal static class Header
{
    public static TitleBar CreateTitleBar(RunView run) =>
        new TitleBar
        {
            Content = new HStack(
                Ui.Line(
                    () => run.Model switch
                    {
                        { ExitCode: { } code } => $"finished · exit {code}",
                        { IsCutOff: true } => "feed ended early",
                        _ => "",
                    },
                    TextKind.BodySmall, p => run.Model.IsCutOff ? p.Timeout : p.Dim),
                Ui.Line(() => Show.Duration(run.NowMs), TextKind.Caption, static p => p.Dim).Id("clock"),
                CreateAppearanceSwitch(run),
                new If(() => run.CanAbort, () => new Button(new TextBlock(
                    () => run.Aborts.Value == 0 ? "Abort run" : "Kill now"))
                    .Kind(() => run.Aborts.Value == 0 ? ButtonKind.Normal : ButtonKind.Danger)
                    .Click(run.Abort)))
            {
                Spacing = 10,
            },
        }
            .Subtitle(() => run.Model.Title.Length == 0 ? "waiting for mutato…" : run.Model.Title)
            .Use(new TitleBarLook());

    /// <summary>Shows the appearance in force and steps to the next on a click.</summary>
    private static Visual CreateAppearanceSwitch(RunView run) =>
        new Button(new Icon().Data(() => run.Appearance.Value switch
        {
            Appearance.Light => Icons.Sun,
            Appearance.Dark => Icons.Moon,
            _ => Icons.Contrast,
        }))
        {
            Kind = ButtonKind.Quiet,
        }
            .Name(() => $"Appearance: {run.Appearance.Value.ToString().ToLowerInvariant()}")
            .Tooltip(() => $"Appearance: {run.Appearance.Value.ToString().ToLowerInvariant()} (click to change)")
            .Click(run.NextAppearance);

    public static Visual Create(RunView run) =>
        new VStack(
            new ForEach<Phase, string>(
                () => run.Model.Phases, static p => p.Name, phase => CreateChip(run, phase),
                new WrapStack { Spacing = 6, LineSpacing = 6 }),
            new HStack(
                Ui.Line(() => Progress(run).Done, TextKind.Caption, static p => p.Dim),
                Ui.Space(),
                Ui.Line(() => Progress(run).Left, TextKind.Caption, static p => p.Dim))
                .Margin(new InsetsF64(0, 8, 0, 4)),
            new OutcomeBar(run))
        {
            Padding = new InsetsF64(14, 10),
        }.Stretching();

    private static VStack Stretching(this VStack stack)
    {
        foreach (var child in stack.Children)
        {
            child.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        return stack;
    }

    private static Visual CreateChip(RunView run, State<Phase> phase)
    {
        var look = new GroundLook(
            p => IsRunning(phase.Value) ? p.Raised : p.Panel,
            p => phase.Value.State switch
            {
                PhaseState.Done => p.Line,
                PhaseState.Failed => p.Survived,
                _ => p.Running,
            })
        {
            Radius = 12,
        };
        return Ui.Ground(
            new HStack(
                new If(
                    () => IsRunning(phase.Value),
                    () => new Mark(8, static p => p.Running, static () => true),
                    () => new Icon { Width = 12, Height = 12 }
                        .Data(() => phase.Value.State == PhaseState.Failed ? Icons.Close : Icons.Check)
                        .Color(() => phase.Value.State == PhaseState.Failed
                            ? Palette.Now.Survived
                            : Palette.Now.Killed)),
                Ui.Line(() => phase.Value.Name, TextKind.BodySmall, static p => p.Text),
                new If(
                    () => Detail(run, phase.Value) is { Length: > 0 },
                    () => Ui.Line(() => Detail(run, phase.Value), TextKind.Caption, static p => p.Dim)))
            {
                Spacing = 6,
            },
            look, new InsetsF64(10, 3));
    }

    private static bool IsRunning(Phase phase) => phase.State is not (PhaseState.Done or PhaseState.Failed);

    /// <summary>What a phase's chip says after its name: the count so far while the build or the coverage pass runs.
    /// </summary>
    private static string? Detail(RunView run, Phase phase) => (phase, run.Model) switch
    {
        ({ Name: "build", State: PhaseState.Start }, { Build: { } build }) =>
            (build.Total > 0 ? $"{build.Done}/{build.Total}" : $"{build.Done}")
            + (build.Project is { } project ? $" · {project}" : ""),
        ({ Name: "coverage", State: PhaseState.Start }, { Coverage: { } coverage }) => coverage.Total > 0
            ? $"{Show.Count(coverage.Done)}/{Show.Count(coverage.Total)}"
            : Show.Plural(coverage.Done, "test"),
        _ => phase.Detail,
    };

    private static (string Done, string Left) Progress(RunView run)
    {
        var model = run.Model;
        if (!model.IsCatalogKnown)
        {
            return model.Build is { Total: > 0 } build
                ? ("building…", $"{build.Done}/{build.Total} projects")
                : ("starting…", "");
        }
        var tally = model.Tally;
        return (
            $"{Show.Count(tally.Decided)} / {Show.Count(tally.Total)} mutants scored",
            model is { Eta: { } eta, IsFinished: false }
                ? $"~{Show.Duration(eta.LeftMs - (run.NowMs - eta.AtMs))} left"
                : "");
    }
}

/// <summary>The title bar with the wordmark in the brand green and the run's own title after it.</summary>
internal sealed class TitleBarLook : TimbreTitleBar
{
    protected override TextKind SubtitleKind => TextKind.BodySmall;

    public override void Render(TitleBar control, DrawContext context)
    {
        var palette = Palette.Of(context.Theme);
        DrawFace(control, context);
        context.Draw(control.IconPart, palette.Text);
        context.Draw(control.TitlePart, palette.Brand);
        context.Draw(control.SubtitlePart, palette.Dim);
        if (control.Content is { } content)
        {
            context.Draw(content, palette.Text);
        }
        foreach (var button in control.Buttons)
        {
            context.Draw(button);
        }
    }

    protected override void DrawFace(TitleBar control, DrawContext context)
    {
        var palette = Palette.Of(context.Theme);
        var bounds = context.Bounds;
        context.Fill(bounds, palette.Chrome);
        context.Fill(new RectF64(0, bounds.Bottom - 1, bounds.Right, bounds.Bottom), palette.Line);
    }
}

/// <summary>The run so far as one bar, each outcome as wide as its share of the mutants.</summary>
internal sealed class OutcomeBar(RunView run) : Visual
{
    private const double Thickness = 8;

    protected override SizeHints OnMeasure(MeasureContext context) =>
        new(context.RoundUp(new SizeF64(100, Thickness))) { GrowX = 1, ShrinkX = 1 };

    protected override void OnRender(DrawContext context)
    {
        var palette = Palette.Of(context.Theme);
        var bounds = context.Bounds;
        var tally = run.Model.Tally;
        using (context.ClippingRound(bounds, Thickness / 2))
        {
            context.Fill(bounds, palette.Pending);
            if (tally.Total == 0)
            {
                return;
            }
            var (left, scale) = (0.0, bounds.Width / tally.Total);
            foreach (var (count, color) in (ReadOnlySpan<(int, ThemeColor)>)[
                         (tally.Killed, palette.Killed), (tally.Timeout, palette.Timeout),
                         (tally.Survived, palette.Survived), (tally.NoCoverage, palette.NoCoverage),
                         (tally.CompileError, palette.CompileError), (tally.Running, palette.Running),
                     ])
            {
                context.Fill(RectF64.FromSize(left, 0, count * scale, bounds.Height), color);
                left += count * scale;
            }
        }
    }

    protected override void Describe(ref XenoAtom.UI.Accessibility.Semantics semantics)
    {
        var tally = run.Model.Tally;
        semantics.Role = XenoAtom.UI.Accessibility.Role.ProgressBar;
        semantics.Name = "Mutants scored";
        semantics.Value = $"{tally.Decided} of {tally.Total}";
    }
}
