using Mutato.Gui.Model;

using Tint.Grammars;

using XenoAtom.UI.Controls;
using XenoAtom.UI.Text;
using XenoAtom.UI.Tint;

namespace Mutato.Gui;

/// <summary>Finds the keywords, strings and the rest of a source file's text.</summary>
internal static class Highlighter
{
    // Made on first use: a run of one language never loads the other's grammar.
    private static readonly Lazy<TintColorizer> s_csharp = new(static () => new TintColorizer(TintGrammars.CSharp));
    private static readonly Lazy<TintColorizer> s_fsharp = new(static () => new TintColorizer(TintGrammars.FSharp));

    /// <summary>The coloured parts of each of <paramref name="file"/>'s lines. A whole file is read, since a comment or
    /// a raw string can open on any line above; callers run it off the UI thread.</summary>
    public static IReadOnlyList<TextColorSpan>[] Read(SourceFile file)
    {
        var colorizer = (file.Lang == "fsharp" ? s_fsharp : s_csharp).Value;
        var lines = new IReadOnlyList<TextColorSpan>[file.LineCount];
        TextColorState state = default;
        for (var i = 0; i < lines.Length; i++)
        {
            List<TextColorSpan> parts = [];
            state = colorizer.ColorLine(file.Line(i + 1), state, new TextColorSpans(parts));
            lines[i] = parts;
        }
        return lines;
    }
}
