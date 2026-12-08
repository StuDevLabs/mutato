namespace Mutato.Cli.Setup;

// Orders .NET SDK folder names (e.g. "11.0.100-preview.5.26302.115") newest-last, treating a
// missing prerelease tag as the highest (GA > any preview) and comparing prerelease segments
// SemVer-style so preview.10 sorts after preview.5 (unlike an ordinal string compare) and rc
// sorts after preview.
sealed class SdkVersionComparer : IComparer<string>
{
    public static readonly SdkVersionComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        var (av, ap) = Split(a);
        var (bv, bp) = Split(b);
        var byBase = av.CompareTo(bv);
        if (byBase != 0)
        {
            return byBase;
        }

        // No prerelease (GA) outranks any prerelease of the same base version.
        if (ap.Count == 0 || bp.Count == 0)
        {
            return bp.Count.CompareTo(ap.Count);
        }

        for (var i = 0; i < Math.Max(ap.Count, bp.Count); i++)
        {
            if (i >= ap.Count)
            {
                return -1;
            }

            if (i >= bp.Count)
            {
                return 1;
            }

            var byPart = ComparePart(ap[i], bp[i]);
            if (byPart != 0)
            {
                return byPart;
            }
        }

        return 0;
    }

    // SemVer segment precedence: numeric segments compare by value and lose to alphanumeric ones;
    // labels compare alphabetically, which is the order the SDK's own bands run in
    // (alpha < beta < preview < rc).
    static int ComparePart((long? Number, string Text) a, (long? Number, string Text) b) =>
        (a.Number, b.Number) switch
        {
            (not null, not null) => a.Number.Value.CompareTo(b.Number.Value),
            (not null, null) => -1,
            (null, not null) => 1,
            _ => string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase),
        };

    static (Version, List<(long? Number, string Text)>) Split(string? name)
    {
        name ??= "";
        var dash = name.IndexOf('-');
        var basePart = dash < 0 ? name : name[..dash];
        var pre = dash < 0 ? "" : name[(dash + 1)..];
        var ver = Version.TryParse(basePart, out var v) ? v : new Version(0, 0);
        List<(long? Number, string Text)> parts = pre.Length == 0
            ? []
            : [.. pre.Split('.').Select(s => (long.TryParse(s, out var n) ? n : (long?)null, s))];
        return (ver, parts);
    }
}
