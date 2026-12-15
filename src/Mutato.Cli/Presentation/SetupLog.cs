using System.Reflection;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using static Mutato.Cli.Presentation.RunCards;

namespace Mutato.Cli.Presentation;

/// <summary>What the "prepare" card shows as a row of its own, rather than as a note.</summary>
internal enum SetupFact
{
    Config,
    Discovered,
    Configuration,
    Build,
    Precompile,
    Host,
    Scope,
}

/// <summary>What the run is about to mutate, for the identity card at the top of an interactive run.</summary>
internal sealed record SetupIdentity(
    string Target,
    string TargetTf,
    string Tests,
    string TestsTf,
    string Scope,
    int Workers,
    int ColdSlots,
    bool History,
    bool Reuse);

/// <summary>
/// The setup half of a run's output: config, discovery, the build and the host, everything printed before
/// <see cref="RunUi"/> exists. One call per line, two renderings. Plain (piped, CI, NO_COLOR, --plain; and the
/// default for anything that never configures it, such as <c>init</c>) prints the line it is given, exactly as
/// before. Interactive keeps it: the identity card is drawn when the build starts, and the rest waits for
/// <see cref="LiveRunUi"/> to claim it into the "prepare" card, so the run opens as two cards instead of a column
/// of prose.
/// <para>
/// Nothing kept is lost. A run that stops before the card is drawn (a failed build, a refused host) prints
/// what was kept as the plain lines it would have been (<see cref="FlushUnclaimed"/>).
/// </para>
/// </summary>
internal static class SetupLog
{
    private static bool _live;
    private static bool _claimed;
    private static readonly List<(SetupFact? Fact, string Plain, string Live)> Kept = [];

    /// <summary>Called once, as the run resolves its plan, with the same plainness rule every live region
    /// uses (<see cref="RunUi.IsPlain"/>).</summary>
    public static void Configure(bool plain)
    {
        _live = !plain;
        _claimed = false;
        Kept.Clear();
    }

    /// <summary>A line the prepare card shows as its own row: <paramref name="live"/> is the row's value.</summary>
    public static void Fact(SetupFact fact, string plainLine, string live)
    {
        GuiSession.Current?.Note(plainLine);
        if (!_live)
        {
            Console.WriteLine(plainLine);
            return;
        }

        Kept.Add((fact, plainLine, live));
    }

    /// <summary>A <c>"  host: name — why"</c> line: the prepare card's host row reads "name · why".</summary>
    public static void Host(string plainLine)
    {
        var text = plainLine.Trim();
        text = text.StartsWith("host:", StringComparison.Ordinal) ? text["host:".Length..].Trim() : text;
        var dash = text.IndexOf(" — ", StringComparison.Ordinal);
        Fact(SetupFact.Host, plainLine,
            dash < 0 ? Esc(text) : $"{Esc(text[..dash])} {Dim("· " + Esc(text[(dash + 3)..]))}");
    }

    /// <summary>A row the prepare card shows that plain output never printed (the host the run settled on when
    /// nothing about it was worth a line). Kept only when no line has given the fact already.</summary>
    public static void Default(SetupFact fact, string live)
    {
        if (_live && !Kept.Any(k => k.Fact == fact))
        {
            Kept.Add((fact, "", live));
        }
    }

    /// <summary>Any other setup line: a warning (<c>"  ! …"</c>) or a note. Interactive runs show it in the
    /// prepare card, parsed the way <see cref="CardNote"/> reads the engine's notes.</summary>
    public static void Line(string plainLine)
    {
        GuiSession.Current?.Note(plainLine);
        if (!_live)
        {
            Console.WriteLine(plainLine);
            return;
        }

        Kept.Add((null, plainLine, plainLine));
    }

    /// <summary>A warning about something the build is about to do (write mutants into a real output tree), so
    /// it can't wait for a card: printed now in both modes, gold when interactive.</summary>
    public static void Urgent(string plainLine)
    {
        GuiSession.Current?.Note(plainLine, warn: true);
        if (!_live)
        {
            Console.WriteLine(plainLine);
            return;
        }

        try
        {
            Terminal.WriteMarkupLine($"[{Gold}]{Esc(plainLine)}[/]");
        }
        catch
        {
            Console.WriteLine(plainLine);
        }
    }

    /// <summary>The identity card alone, for a run with no build-start line to replace (a prebuilt --tests dll).
    /// Plain prints nothing: that path never printed one.</summary>
    public static void Identity(SetupIdentity id)
    {
        if (!_live)
        {
            return;
        }

        try
        {
            Terminal.Write(IdentityCard(id));
        }
        catch
        {
            // Decoration only: the prepare card still says what was built.
        }
    }

    /// <summary>The build is about to start. Plain prints <paramref name="plainLine"/>; interactive draws the
    /// identity card, which says the same thing (what is built, for which framework) and what the run will
    /// do with it.</summary>
    public static void BuildStarting(string plainLine, SetupIdentity id)
    {
        if (!_live)
        {
            Console.WriteLine(plainLine);
            return;
        }

        try
        {
            Terminal.Write(IdentityCard(id));
        }
        catch
        {
            // A terminal that refuses the card still gets the line.
            Console.WriteLine(plainLine);
        }
    }

    /// <summary>The kept facts and lines, handed to the prepare card. Whatever is kept after this (nothing,
    /// normally) goes the same way at the next claim, or is flushed.</summary>
    public static (IReadOnlyDictionary<SetupFact, string> Facts, IReadOnlyList<string> Lines, IReadOnlyList<string> Plain) Claim()
    {
        _claimed = true;
        var facts = new Dictionary<SetupFact, string>();
        var lines = new List<string>();
        var plain = Kept.Where(k => k.Plain.Length > 0).Select(k => k.Plain).ToList();
        foreach (var (fact, _, live) in Kept)
        {
            if (fact is { } f)
            {
                facts[f] = facts.TryGetValue(f, out var had) ? $"{had} · {live}" : live;
            }
            else
            {
                lines.Add(live);
            }
        }

        Kept.Clear();
        return (facts, lines, plain);
    }

    /// <summary>The run is over and no card claimed what was kept: print it as the plain lines it was.</summary>
    public static void FlushUnclaimed()
    {
        if (_claimed && Kept.Count == 0)
        {
            return;
        }

        foreach (var (_, plain, _) in Kept.Where(k => k.Plain.Length > 0))
        {
            Console.WriteLine(plain);
        }

        Kept.Clear();
    }

    /// <summary>The run can't go on: print what was kept first, as the plain lines it was, so the reason lands
    /// under the setup it refers to (the config that set a bad threshold, say) rather than above it.</summary>
    public static void Refuse(string message)
    {
        GuiSession.Current?.Note(message, warn: true);
        FlushUnclaimed();
        Console.Error.WriteLine(message);
    }

    /// <summary>The kept value of one fact, without claiming anything — the identity card reads config and
    /// discovery this way.</summary>
    private static string? Peek(SetupFact fact) =>
        Kept.LastOrDefault(k => k.Fact == fact) is { Fact: not null } k ? k.Live : null;

    private static Visual IdentityCard(SetupIdentity id)
    {
        var w = Width();
        var config = Peek(SetupFact.Config) is { } c ? Esc(c)
            : Peek(SetupFact.Discovered) is { } d ? Dim($"none · {Esc(d)}")
                : Dim("none · flags only");
        var left = new VStack(
            Mk(Row("target", $"[bold]{Esc(id.Target)}[/] {Dim(Esc(id.TargetTf))}")),
            Mk(Row("tests", $"{Esc(id.Tests)} {Dim(Esc(id.TestsTf))}")),
            Mk(Row("config", config)));
        if (Peek(SetupFact.Configuration) is { } configuration)
        {
            left.Children.Add(Mk(Row("build", Esc(configuration))));
        }

        var history = !id.History
            ? Dim("off")
            : id.Reuse ? $"on {Dim("· steady verdicts reused")}" : $"on {Dim("· verdicts re-run")}";
        var right = new VStack(
            Mk(Row("scope", Esc(id.Scope))),
            Mk(Row("workers", $"{id.Workers} warm lanes {Dim($"· ≤{id.ColdSlots} cold")}")),
            Mk(Row("history", history)));
        // Two columns while each keeps room for a project name and its framework; one under the other below that.
        Visual columns = w < 84
            ? new VStack(left, right)
            : new HStack(left.MinWidth(Math.Min(52, (w - 4) / 2)), right) { Spacing = 2 };
        return Card(columns, Title("◆ mutato"), Mk($" {Dim(Esc(Version))} "), width: w);
    }

    private static string Version
    {
        get
        {
            var v = typeof(SetupLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            return v.Split('+')[0] is { Length: > 0 } clean ? $"v{clean}" : "";
        }
    }
}
