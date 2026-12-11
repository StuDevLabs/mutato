using System.Text.RegularExpressions;

namespace Mutato;

/// <summary>
/// The <c>--files</c> and <c>--exclude-files</c> glob rule, shared by the wrapper (which scopes the instrumented sources with it) and the CLI
/// (which filters a run's survivors with it), so a glob means the same thing to both: it matches a file's name,
/// or the end of its path at a folder boundary. <c>*</c> stays within a folder, <c>**</c> crosses them (<c>**/</c> matches
/// no folder too), <c>?</c> is one
/// character; case is ignored.
/// </summary>
internal static class FileGlob
{
    public static bool Matches(string glob, string path)
    {
        var norm = path.Replace('\\', '/');
        var name = norm[(norm.LastIndexOf('/') + 1)..];
        var body = Regex.Escape(glob.Replace('\\', '/'))
            // "**/" is any number of folders, none included: **/*.cs matches Calc.cs as well as src/Calc.cs.
            .Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", ".");
        return Regex.IsMatch(name, "^" + body + "$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(norm, "(^|/)" + body + "$", RegexOptions.IgnoreCase);
    }

    /// <summary>Is <paramref name="path"/> in a file scope: matched by one of <paramref name="include"/> (any file when
    /// there are none) and by none of <paramref name="exclude"/>? An exclusion wins over an inclusion.</summary>
    public static bool InScope(string path, string[] include, string[] exclude) =>
        (include.Length == 0 || include.Any(g => Matches(g, path))) && !exclude.Any(g => Matches(g, path));

    /// <summary>A comma-separated <c>--files</c> or <c>--exclude-files</c> value as its globs.</summary>
    public static string[] Split(string? globs) =>
        (globs ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
