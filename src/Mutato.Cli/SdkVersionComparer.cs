namespace Mutato.Cli;

// Orders .NET SDK folder names (e.g. "11.0.100-preview.5.26302.115") newest-last, treating a
// missing prerelease tag as the highest (GA > any preview) and comparing prerelease ordinals
// numerically so preview.5 sorts after preview.4 (and after preview.10 correctly, unlike an
// ordinal string compare).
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

            var byPart = ap[i].CompareTo(bp[i]);
            if (byPart != 0)
            {
                return byPart;
            }
        }

        return 0;
    }

    static (Version, List<long>) Split(string? name)
    {
        name ??= "";
        var dash = name.IndexOf('-');
        var basePart = dash < 0 ? name : name[..dash];
        var pre = dash < 0 ? "" : name[(dash + 1)..];
        var ver = Version.TryParse(basePart, out var v) ? v : new Version(0, 0);
        // Compare only the numeric prerelease segments (preview, rc, … are equal-length labels
        // across a band, so their trailing ordinals decide); non-numeric labels contribute 0.
        var ordinals = pre.Length == 0
            ? new List<long>()
            : pre.Split('.').Select(s => long.TryParse(s, out var n) ? n : 0L).ToList();
        return (ver, ordinals);
    }
}
