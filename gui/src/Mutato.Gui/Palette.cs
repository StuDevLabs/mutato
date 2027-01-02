using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;

namespace Mutato.Gui;

/// <summary>
/// The window's colours, after the docs site: its greys with the brand green in dark, its cream paper in light, and the
/// code colours its code blocks use. High contrast takes the library's own roles instead, but for the few that would
/// look like a verdict.
/// <para>Lane colours come from a blue, violet, cyan and pink family that stays clear of the verdict colours (green,
/// red, amber), so a running cell never reads as a result.</para>
/// </summary>
internal sealed class Palette
{
    public required ThemeColor Background
    {
        get; init;
    }
    public required ThemeColor Chrome
    {
        get; init;
    }
    public required ThemeColor Panel
    {
        get; init;
    }

    /// <summary>A button or a tile standing on a panel.</summary>
    public required ThemeColor Raised
    {
        get; init;
    }
    public required ThemeColor Line
    {
        get; init;
    }
    public required ThemeColor Text
    {
        get; init;
    }
    public required ThemeColor Dim
    {
        get; init;
    }
    public required ThemeColor Faint
    {
        get; init;
    }

    /// <summary>The wordmark: the docs' text accent.</summary>
    public required ThemeColor Brand
    {
        get; init;
    }
    public required ThemeColor CodeBackground
    {
        get; init;
    }
    public required ThemeColor CodeText
    {
        get; init;
    }
    public required ThemeColor Pending
    {
        get; init;
    }
    public required ThemeColor Killed
    {
        get; init;
    }
    public required ThemeColor Survived
    {
        get; init;
    }
    public required ThemeColor Timeout
    {
        get; init;
    }

    /// <summary>The outline of an uncovered mutant's cell, which is hollow.</summary>
    public required ThemeColor NoCoverage
    {
        get; init;
    }
    public required ThemeColor CompileError
    {
        get; init;
    }
    public required ThemeColor Cold
    {
        get; init;
    }

    /// <summary>What runs (the progress bar's running part, a running phase): a lane blue, never the brand green, which
    /// would read as killed.</summary>
    public required ThemeColor Running
    {
        get; init;
    }
    public required ThemeColor[] Lanes
    {
        get; init;
    }
    public required ThemeColor Keyword
    {
        get; init;
    }
    public required ThemeColor String
    {
        get; init;
    }
    public required ThemeColor Number
    {
        get; init;
    }
    public required ThemeColor Comment
    {
        get; init;
    }
    public required ThemeColor Type
    {
        get; init;
    }
    public required ThemeColor Name
    {
        get; init;
    }
    public required ThemeColor Removed
    {
        get; init;
    }
    public required ThemeColor Added
    {
        get; init;
    }
    public required ThemeColor RemovedBackground
    {
        get; init;
    }
    public required ThemeColor AddedBackground
    {
        get; init;
    }

    /// <summary>Washed over a fill to mark the selection, and a stronger one under the pointer. Colours blend in linear
    /// light, where white needs far less of itself than ink does to show as much.</summary>
    public required ThemeColor Selected
    {
        get; init;
    }
    public required ThemeColor Hovered
    {
        get; init;
    }

    private static ThemeColor Hex(string text) => Color.Parse(text);

    private static readonly Palette s_dark = new()
    {
        Background = Hex("#17181c"),
        Chrome = Hex("#23262f"),
        Panel = Hex("#1d1f25"),
        Raised = Hex("#23262f"),
        Line = Hex("#353841"),
        Text = Hex("#edeef3"),
        Dim = Hex("#888c96"),
        Faint = Hex("#5f636d"),
        Brand = Hex("#6fd07d"),
        CodeBackground = Hex("#1b1c21"),
        CodeText = Hex("#d6deeb"),
        Pending = Hex("#353841"),
        Killed = Hex("#3fa34d"),
        Survived = Hex("#ff5a3c"),
        Timeout = Hex("#e7a94e"),
        NoCoverage = Hex("#4a4e58"),
        CompileError = Hex("#7c6a9a"),
        Cold = Hex("#6d7da8"),
        Running = Hex("#82aaff"),
        Lanes =
        [
            Hex("#4b8bff"), Hex("#9a6bff"), Hex("#2cc6e8"), Hex("#ff5fcf"),
            Hex("#b2b8ff"), Hex("#7fdcff"), Hex("#d58bff"), Hex("#5ad1c9"),
        ],
        Keyword = Hex("#c792ea"),
        String = Hex("#ecc48d"),
        Number = Hex("#f78c6c"),
        Comment = Hex("#919f9f"),
        Type = Hex("#ffcb8b"),
        Name = Hex("#82aaff"),
        Removed = Hex("#ff8e7a"),
        Added = Hex("#7fe08e"),
        RemovedBackground = Hex("#862d2799"),
        AddedBackground = Hex("#1e571599"),
        Selected = Hex("#ffffff06"),
        Hovered = Hex("#ffffff0a"),
    };

    private static readonly Palette s_light = new()
    {
        Background = Hex("#fef9ec"),
        Chrome = Hex("#fef4dc"),
        Panel = Hex("#fbf3de"),
        Raised = Hex("#f0e7cf"),
        Line = Hex("#e2d9c4"),
        Text = Hex("#23201c"),
        Dim = Hex("#6a6154"),
        Faint = Hex("#9d937f"),
        Brand = Hex("#2f8c3c"),
        CodeBackground = Hex("#fffdf6"),
        CodeText = Hex("#403f53"),
        Pending = Hex("#e3d8bd"),
        Killed = Hex("#2f8c3c"),
        Survived = Hex("#e04a2f"),
        Timeout = Hex("#d08a1e"),
        NoCoverage = Hex("#c4b99f"),
        CompileError = Hex("#8a75b0"),
        Cold = Hex("#6d7da8"),
        Running = Hex("#3d63d9"),
        Lanes =
        [
            Hex("#3374f0"), Hex("#8455ec"), Hex("#119ec2"), Hex("#e046b8"),
            Hex("#7a82f0"), Hex("#38b0e0"), Hex("#b45fe6"), Hex("#22a39a"),
        ],
        Keyword = Hex("#8844ae"),
        String = Hex("#984e4d"),
        Number = Hex("#aa0982"),
        Comment = Hex("#5f636f"),
        Type = Hex("#3b61b0"),
        Name = Hex("#4876d6"),
        Removed = Hex("#b3261e"),
        Added = Hex("#1f7a2e"),
        RemovedBackground = Hex("#ff9c8e99"),
        AddedBackground = Hex("#8ec77d99"),
        Selected = Hex("#23201c24"),
        Hovered = Hex("#23201c38"),
    };

    private static readonly Palette s_contrast = new()
    {
        Background = ThemeColor.Chassis,
        Chrome = ThemeColor.PlateLow,
        Panel = ThemeColor.Plate,
        Raised = ThemeColor.Key,
        Line = ThemeColor.LineStrong,
        Text = ThemeColor.Ink,
        Dim = ThemeColor.InkSoft,
        Faint = ThemeColor.InkFaint,
        Brand = ThemeColor.OkInk,
        CodeBackground = ThemeColor.Well,
        CodeText = ThemeColor.Ink,
        Pending = ThemeColor.InkOff,
        Killed = ThemeColor.Ok,
        Survived = ThemeColor.Fault,
        Timeout = ThemeColor.Caution,
        NoCoverage = ThemeColor.InkSoft,
        CompileError = Hex("#a994d6"),
        Cold = Hex("#8fa6e8"),
        Running = ThemeColor.Accent,
        Lanes = s_dark.Lanes,
        Keyword = ThemeColor.AccentInk,
        String = ThemeColor.CautionInk,
        Number = ThemeColor.SignalInk,
        Comment = ThemeColor.InkSoft,
        Type = ThemeColor.CodeType,
        Name = ThemeColor.CodeName,
        Removed = ThemeColor.FaultInk,
        Added = ThemeColor.OkInk,
        RemovedBackground = ThemeColor.FaultSoft,
        AddedBackground = ThemeColor.OkSoft,
        Selected = ThemeColor.Hover,
        Hovered = ThemeColor.Hover,
    };

    /// <summary>The library's themes, for what it draws itself (buttons, scroll bars, focus rings). Their accents are
    /// the running blue and a lane violet, so nothing of theirs reads as a verdict.</summary>
    public static Theme LightTheme
    {
        get;
    } = Theme.FromSeed(Color.Parse("#3d63d9"), Color.Parse("#8455ec"), isDark: false);

    public static Theme DarkTheme
    {
        get;
    } = Theme.FromSeed(Color.Parse("#82aaff"), Color.Parse("#9a6bff"), isDark: true);

    public static Palette Of(Theme theme) => theme.Mode switch
    {
        ThemeMode.Dark => s_dark,
        ThemeMode.Light => s_light,
        _ => s_contrast,
    };

    /// <summary>The palette of the theme in force. A function that reads it runs again when the theme changes.</summary>
    public static Palette Now => Of(Application.Current.Theme);

    public ThemeColor Of(MutantStatus status) => status switch
    {
        MutantStatus.Killed => Killed,
        MutantStatus.Survived => Survived,
        MutantStatus.Timeout => Timeout,
        MutantStatus.NoCoverage => NoCoverage,
        MutantStatus.CompileError => CompileError,
        _ => Pending,
    };

    public ThemeColor OfLane(int lane) => Lanes[lane % Lanes.Length];

    /// <summary>What a mutant's mark shows: its runner's colour while it runs, else its status.</summary>
    public ThemeColor Of(Mutant mutant) => mutant.Running switch
    {
        { Lane: { } lane } => OfLane(lane),
        not null => Cold,
        _ => Of(mutant.Status),
    };
}
