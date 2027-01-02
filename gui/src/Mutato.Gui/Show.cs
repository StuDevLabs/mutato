using System.Globalization;

namespace Mutato.Gui;

/// <summary>Numbers as the window writes them.</summary>
internal static class Show
{
    /// <summary>Milliseconds as "12.4s" or "3m05s".</summary>
    public static string Duration(double ms)
    {
        var seconds = Math.Max(0, ms / 1000);
        return seconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{(long)(seconds / 60)}m{(long)(seconds % 60):00}s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0}s");
    }

    /// <summary>12345 as "12,345".</summary>
    public static string Count(long count) => count.ToString("N0", CultureInfo.InvariantCulture);

    public static string Plural(long count, string one) => $"{Count(count)} {one}{(count == 1 ? "" : "s")}";
}
