namespace Mutato.Gui.Model;

/// <summary>Test ids as a reader wants them.</summary>
public static class TestNames
{
    /// <summary>
    /// <paramref name="id"/> as <c>Class.Method(args)</c>: no namespace, none of TUnit's numeric id segments
    /// (<c>Ns.MathsTests.1.1.InRange(System.Int32).4.1.0</c>), and argument types without theirs. A full id has no
    /// spaces to wrap at until its arguments, so a narrow column would cut it.
    /// </summary>
    public static string Short(string id)
    {
        var open = id.IndexOf('(');
        var head = open < 0 ? id : id[..open];
        string[] parts = [.. head.Split('.').Where(static p => p.Length > 0 && !p.All(char.IsAsciiDigit))];
        if (parts.Length == 0)
        {
            return id;
        }
        var name = string.Join('.', parts.TakeLast(2));
        if (open < 0)
        {
            return name;
        }
        var close = id.LastIndexOf(')');
        var args = id[(open + 1)..(close > open ? close : id.Length)];
        return $"{name}({string.Join(", ", args.Split(", ").Select(static a => IsType(a) ? a[(a.LastIndexOf('.') + 1)..] : a))})";
    }

    /// <summary>Whether a verdict's <c>killed_by</c> reads as a test name. Under vstest it's an opaque hash, and the
    /// name is in the verdict's detail instead.</summary>
    public static bool IsReadable(string id) => id.Length < 16 || !id.All(char.IsAsciiHexDigit);

    /// <summary>Whether it's a plain dotted name (<c>System.Int32</c>), not a value (<c>1.5</c>, <c>"a.b"</c>) or a
    /// generic.</summary>
    private static bool IsType(string argument) =>
        argument.Contains('.')
        && argument.Split('.').All(static p =>
            p.Length > 0 && char.IsLetter(p[0]) && p.All(static c => char.IsLetterOrDigit(c) || c == '_'));
}
