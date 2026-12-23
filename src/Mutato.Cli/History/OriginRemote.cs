using Mutato.Cli.Infra;

namespace Mutato.Cli.History;

/// <summary>
/// Which repository a clone is of, read from its <c>origin</c> remote: the same for every clone of it, wherever it is
/// checked out and whether it was cloned over HTTPS or SSH. A user name, password or token in the URL is dropped, since a
/// CI job's changes every run and it must not reach a file name.
/// </summary>
internal static class OriginRemote
{
    /// <summary>The repository a clone's git directory names as its origin, as <c>host/owner/name</c> or the full path
    /// of a local one; null when it has no origin, or one that can't be told apart from another's.</summary>
    public static string? IdentityOf(string commonDir)
    {
        try
        {
            var config = Path.Combine(commonDir, "config");
            return File.Exists(config) && UrlIn(File.ReadLines(config)) is { } url ? Normalize(url) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The first <c>url</c> of the <c>[remote "origin"]</c> section, which is the one git fetches from.
    /// </summary>
    internal static string? UrlIn(IEnumerable<string> config)
    {
        var inOrigin = false;
        foreach (var raw in config)
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inOrigin = line.StartsWith("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var eq = line.IndexOf('=');
            if (inOrigin && eq > 0 && line[..eq].Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                return line[(eq + 1)..].Trim().Trim('"');
            }
        }
        return null;
    }

    internal static string? Normalize(string url)
    {
        if (url.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return null;
            }
            return uri.IsFile ? Local(uri.LocalPath)
                : Hosted(
                    uri.IsDefaultPort || uri is { Scheme: "ssh", Port: 22 } ? uri.Host : $"{uri.Host}:{uri.Port}",
                    uri.AbsolutePath);
        }

        // git's short form, [user@]host:path. One letter before the colon is a Windows drive.
        var colon = url.IndexOf(':');
        if (colon > 1 && !url[..colon].Contains('/'))
        {
            return Hosted(url[(url.LastIndexOf('@', colon) + 1)..colon], url[(colon + 1)..]);
        }

        // A relative path means something else from another directory.
        return Path.IsPathFullyQualified(url) ? Local(url) : null;
    }

    // The path keeps its case and the host a port of its own, since either can tell two repositories apart. One repository
    // reached both ways only keeps two histories.
    private static string? Hosted(string host, string path) =>
        WithoutGit(path) is { Length: > 0 } repo ? $"{host.ToLowerInvariant()}/{repo}" : null;

    private static string Local(string path) => PathCanon.Full(path).Replace('\\', '/').TrimEnd('/');

    private static string WithoutGit(string path)
    {
        var trimmed = path.Trim('/');
        return trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
    }
}
