namespace Mutato.Cli.Infra;

internal static class PathCanon
{
    /// <summary>How this platform compares paths: case-insensitively on Windows and macOS, exactly elsewhere, where
    /// <c>src/Core/Lib.csproj</c> and <c>src/core/lib.csproj</c> are two files.</summary>
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // NuGet keys the restore graph by project full path. Hand `dotnet build` an entry
    // project whose path still contains a symlinked directory (macOS: /tmp -> /private/tmp,
    // TMPDIR under /var -> /private/var) and the graph splits identity: the entry project
    // keeps the symlinked path while the ProjectReference walk registers the referenced
    // projects under their RESOLVED paths. The closure join then misses, and the referenced
    // projects' PackageReferences silently stop flowing transitively — the compile fails with
    // a phantom CS0234/CS0246 on types that only arrive through the reference (or worse,
    // builds without them). MSBuild's own P2P build is identity-insensitive, so the direct
    // assembly reference still works and the failure looks impossible. Resolve every
    // symlinked component up front so each path handed to MSBuild is the real one.
    public static string Full(string path)
    {
        path = Path.GetFullPath(path);
        try
        {
            var root = Path.GetPathRoot(path)!;
            var cur = root;
            foreach (var part in path[root.Length..].Split(
                Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, part);
                var resolved = Directory.Exists(cur)
                    ? Directory.ResolveLinkTarget(cur, returnFinalTarget: true)
                    : File.Exists(cur) ? File.ResolveLinkTarget(cur, returnFinalTarget: true) : null;
                if (resolved is not null)
                {
                    // The target's own folders can be links too: a link into macOS's /var resolves to /var/..., not
                    // /private/var/....
                    cur = Full(resolved.FullName);
                }
            }

            return cur;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return path; // best-effort: an unresolvable link is the caller's not-found error
        }
    }
}
