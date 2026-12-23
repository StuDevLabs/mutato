using GitReader;
using GitReader.Collections; // TryGetValue on GitReader's ReadOnlyDictionary
using GitReader.Structures;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Scope;

// The --since <git-ref> scope: which source files (.cs, .fs) changed relative to merge-base(<ref>, HEAD),
// and which NEW-side line ranges within them. The diff is base → WORKTREE, so uncommitted
// and staged edits are in scope — we mutate exactly what we build.
//
// This is pure scoping, NOT verdict caching: a --since run says nothing about mutants
// outside the scope, and there is no invalidation logic (a changed test file re-triggers
// nothing). The score and the survivors gate are "of the diff" — what a PR gate wants.
//
// Git access is GitReader (100% managed, read-only) — no native interop, no git binary
// needed. The two things it doesn't do are hand-rolled here: merge-base (a paint-down
// walk over the commit graph) and the content diff (LineDiff). Known trade-offs vs
// `git diff`: no rename detection (a renamed file comes back as all-new → whole file in
// scope, over-inclusive but safe), and refs are limited to branch/tag/commit hash (full or
// abbreviated) plus ~N/^N suffixes (no reflog/@{u}/date expressions).
internal sealed class GitScope
{
    /// <summary>The ref the changes are counted from, as <c>--since</c> takes it: under <c>--since auto</c>, the one it
    /// settled on.</summary>
    public string SinceRef
    {
        get;
    }
    public string BaseSha
    {
        get;
    }
    public string RepoRoot
    {
        get;
    }
    // canonical absolute path -> ascending new-side ranges; whole-file = [(1, int.MaxValue)]
    public IReadOnlyDictionary<string, IReadOnlyList<LineRange>> Changed
    {
        get;
    }
    public bool IsEmpty => Changed.Count == 0;

    /// <summary>The changed-file SET for the instrumentation request: exact canonical
    /// absolute paths (not globs — a git diff yields exact paths, and suffix-glob matching
    /// would over-match same-named files elsewhere). The request derives both the wrapper
    /// env payload and the instrument-cache digest from this one list; only the set matters
    /// to both — the wrapper consumes files, and the line filter is applied CLI-side on
    /// every run.</summary>
    public IReadOnlyList<string> ChangedFiles => Changed.Keys.ToList();

    // Mutant Source.File values are NOT symlink-resolved (only project paths are, see
    // PathCanon.Full) — canonicalize lazily on lookup so /tmp vs /private/tmp never
    // splits identity. One cache entry per distinct file, not per mutant.
    readonly Dictionary<string, string> canon = new(StringComparer.OrdinalIgnoreCase);

    GitScope(string sinceRef, string baseSha, string repoRoot,
        IReadOnlyDictionary<string, IReadOnlyList<LineRange>> changed)
    {
        SinceRef = sinceRef;
        BaseSha = baseSha;
        RepoRoot = repoRoot;
        Changed = changed;
    }

    /// <summary>The changes since <paramref name="sinceRef"/>. Refuses the run (<see cref="ExitException"/>) with an
    /// actionable error when it can't say (no repo, unknown ref, no merge base), before anything is built.</summary>
    public static GitScope Compute(string sinceRef, string anchorDir) =>
        Compute(sinceRef, anchorDir, async checkout =>
        {
            var target = await ResolveCommitAsync(checkout.Repo, GitDirs.GitDirOf(checkout.Root), sinceRef);
            var mergeBase = await FindMergeBaseAsync(checkout.Repo, target, checkout.Head)
                ?? throw ExitException.Refused(
                    $"--since {sinceRef}: no common ancestor with HEAD — shallow clone? "
                  + "(git fetch --unshallow, or actions/checkout with fetch-depth: 0)");
            return new SinceBase(sinceRef, mergeBase);
        });

    /// <summary>The changes since the commit <paramref name="pickBase"/> settles on, refused as
    /// <see cref="Compute(string, string)"/> refuses. <paramref name="since"/> is what <c>--since</c> was given.</summary>
    internal static GitScope Compute(string since, string anchorDir, Func<Checkout, Task<SinceBase>> pickBase)
    {
        try
        {
            return ComputeAsync(anchorDir, pickBase).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not ExitException)
        {
            throw ExitException.Refused($"--since {since}: {e.Message}{LayoutHint(anchorDir)}");
        }
    }

    /// <summary>Two repository layouts GitReader can't read fail whatever the ref, usually while resolving HEAD and
    /// with a message that doesn't say why: objects borrowed through <c>objects/info/alternates</c> (it reads only
    /// the repository's own store) and a version 1 pack index. A shallow clone fails the same way once the history
    /// walked runs past where it was cut. Names whichever applies, and the fix.</summary>
    internal static string LayoutHint(string anchorDir)
    {
        try
        {
            var root = GitDirs.FindRoot(PathCanon.Full(anchorDir));
            var gitDir = root is null ? null : GitDirs.GitDirOf(root);
            if (gitDir is null)
            {
                return "";
            }

            if (AbbreviatedHash.OldPackIndexes(gitDir) is [var idx, .. var more])
            {
                return $" — pack index {idx} isn't version 2, which mutato can't read; "
                    + "`git index-pack --index-version=2` on its pack rewrites it as version 2"
                    + (more.Count > 0 ? $" (and {more.Count} more pack index(es) need the same)" : "");
            }

            return AbbreviatedHash.BorrowsObjects(gitDir)
                ? " — this repository borrows objects from another store through objects/info/alternates "
                + "(git clone --shared or --reference), which mutato can't read; "
                + "`git repack -a -d` copies them into this repository"
                : IsShallow(gitDir)
                    ? " — this clone is shallow, so its history may stop short of the commit to compare with; "
                    + "`git fetch --unshallow`, or fetch-depth: 0 on actions/checkout, gets the rest"
                    : "";
        }
        catch (Exception)
        {
            return ""; // only a hint on an error path: it must never replace the error it explains
        }
    }

    /// <summary>Whether the clone holds only part of its history.</summary>
    internal static bool IsShallow(string gitDir) => File.Exists(Path.Combine(GitDirs.CommonDirOf(gitDir), "shallow"));

    /// <summary>A file mutants can come from: C# or F# source. Not an F# signature (.fsi) or script (.fsx), which
    /// no build mutates.</summary>
    internal static bool IsSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".fs", StringComparison.OrdinalIgnoreCase);

    public bool ContainsFile(string absPath) =>
        Changed.ContainsKey(absPath) || Changed.ContainsKey(Canon(absPath));

    public bool IntersectsChangedLines(string file, int startLine, int endLine)
    {
        if (!Changed.TryGetValue(file, out var ranges) && !Changed.TryGetValue(Canon(file), out ranges))
        {
            return false;
        }

        foreach (var r in ranges)
        {
            if (startLine <= r.End && endLine >= r.Start)
            {
                return true;
            }
        }

        return false;
    }

    string Canon(string path)
    {
        if (!canon.TryGetValue(path, out var c))
        {
            canon[path] = c = PathCanon.Full(path);
        }

        return c;
    }

    static async Task<GitScope> ComputeAsync(string anchorDir, Func<Checkout, Task<SinceBase>> pickBase)
    {
        var repoRoot = GitDirs.FindRoot(PathCanon.Full(anchorDir));
        if (repoRoot is null)
        {
            throw ExitException.Refused($"--since: no git repository found walking up from {anchorDir}");
        }

        using var repo = await Repository.Factory.OpenStructureAsync(repoRoot);
        var head = await GetHeadCommitAsync(repo, repoRoot);
        if (head is null)
        {
            throw ExitException.Refused("--since: repository has no commits yet (unborn HEAD)");
        }

        var (sinceRef, mergeBase) = await pickBase(new Checkout(repo, repoRoot, head));

        // Candidate changed paths (repo-relative, git-style '/'): worktree-vs-HEAD deltas
        // from a disk scan, plus base-vs-HEAD committed deltas from a hash-only tree
        // compare. NOT GetWorkingDirectoryStatusAsync: opened at a linked worktree
        // (`git worktree add` — Conductor workspaces, CI layouts) GitReader resolves refs
        // and this worktree's HEAD through the main gitdir correctly, but scans the MAIN
        // repo's working directory for status, returning nothing for this tree. The
        // base→worktree semantics never need the index anyway — disk content and trees
        // are the whole story — so one manual scan serves both layouts.
        var baseBlobs = await CollectBlobsAsync(mergeBase);
        var sameCommit = mergeBase.Hash.Equals(head.Hash);
        var headBlobs = sameCommit ? baseBlobs : await CollectBlobsAsync(head);

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var untracked = new List<string>();
        await ScanWorktreeAsync(repoRoot, headBlobs, candidates, untracked);

        if (!sameCommit)
        {
            foreach (var (path, blob) in baseBlobs)
            {
                if (!headBlobs.TryGetValue(path, out var other) || !blob.Hash.Equals(other.Hash))
                {
                    candidates.Add(path);
                }
            }

            foreach (var path in headBlobs.Keys)
            {
                if (!baseBlobs.ContainsKey(path))
                {
                    candidates.Add(path);
                }
            }
        }

        var changed = new Dictionary<string, IReadOnlyList<LineRange>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in candidates)
        {
            if (!IsSource(rel))
            {
                continue;
            }

            var abs = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(abs))
            {
                continue; // deleted — no mutants can exist in it
            }

            if (!baseBlobs.TryGetValue(rel, out var baseBlob))
            {
                changed[abs] = [new LineRange(1, int.MaxValue)]; // added since base
                continue;
            }

            string baseText;
            using (var s = await baseBlob.OpenBlobAsync())
            using (var r = new StreamReader(s)) // UTF-8 + BOM detection
            {
                baseText = await r.ReadToEndAsync();
            }

            var ranges = LineDiff.Ranges(LineDiff.SplitLines(baseText), LineDiff.SplitLines(File.ReadAllText(abs)));
            if (ranges.Count > 0) // identical / deletion-only → out of scope
            {
                changed[abs] = ranges;
            }
        }

        // Untracked new files: not in any tree, but they are code the build compiles —
        // whole file in scope. .gitignore'd files were excluded during the scan.
        foreach (var rel in untracked)
        {
            changed[Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar))] =
                [new LineRange(1, int.MaxValue)];
        }

        return new GitScope(sinceRef, mergeBase.Hash.ToString(), repoRoot, changed);
    }

    // repo.Head is null on a detached HEAD — which is exactly what CI checkouts are
    // (actions/checkout detaches at the PR merge commit), so fall back to reading the
    // HEAD pseudo-ref ourselves.
    static async Task<Commit?> GetHeadCommitAsync(StructuredRepository repo, string repoRoot)
    {
        if (repo.Head is { } branch)
        {
            return await branch.GetHeadCommitAsync();
        }

        var gitDir = GitDirs.GitDirOf(repoRoot);
        if (gitDir is null)
        {
            return null;
        }

        var headFile = Path.Combine(gitDir, "HEAD");
        if (!File.Exists(headFile))
        {
            return null;
        }

        var content = File.ReadAllText(headFile).Trim();
        return Hash.TryParse(content, out var hash) ? await repo.GetCommitAsync(hash) : null;
    }

    // Supported ref forms: branch (local or remote-tracking), tag, commit hash (full, or
    // abbreviated to at least 4 hex digits), HEAD — each with optional ~N / ^N suffixes.
    // Anything fancier needs real rev-parse machinery. As in git, a ref of the same name
    // beats an abbreviated hash.
    static async Task<Commit> ResolveCommitAsync(StructuredRepository repo, string? gitDir, string sinceRef)
    {
        var (baseName, ops) = SplitRevOps(sinceRef);
        var fullName = baseName.StartsWith("refs/", StringComparison.Ordinal);
        var commit = fullName ? await ResolveFullNameAsync(repo, baseName) : null;
        if (baseName.Equals("HEAD", StringComparison.Ordinal))
        {
            commit = repo.Head is { } hb ? await hb.GetHeadCommitAsync() : null;
        }

        if (commit is null && !fullName && repo.Branches.TryGetValue(baseName, out var branch))
        {
            commit = await branch.GetHeadCommitAsync();
        }

        if (commit is null && !fullName && repo.BranchesAll.TryGetValue(
                baseName,
                out var branches) && branches.Length > 0)
        {
            commit = await branches[0].GetHeadCommitAsync();
        }

        if (commit is null && !fullName && repo.Tags.TryGetValue(baseName, out var tag))
        {
            commit = await tag.GetCommitAsync();
        }

        if (commit is null && Hash.TryParse(baseName, out var hash))
        {
            commit = await repo.GetCommitAsync(hash);
        }

        if (commit is null && gitDir is not null && AbbreviatedHash.IsCandidate(baseName))
        {
            commit = await ResolveAbbreviatedAsync(repo, gitDir, baseName);
        }

        if (commit is null)
        {
            throw ExitException.Refused(
                $"--since: unknown ref '{baseName}' — supported forms: branch (main, origin/main), "
              + $"tag, commit hash (full or at least {AbbreviatedHash.MinLength} hex digits), HEAD, "
              + "a full ref name (refs/heads/main), each with optional ~N/^N (e.g. main~2); or auto. "
              + "If the ref lives on a remote, fetch it first: git fetch origin <ref>.");
        }

        foreach (var (parentIndex, count) in ops)
        {
            if (parentIndex == 0)
            {
                continue; // ^0 is the commit itself
            }

            for (var i = 0; i < count && commit is not null; i++)
            {
                if (parentIndex <= 1)
                {
                    commit = await commit.GetPrimaryParentCommitAsync();
                }
                else
                {
                    var parents = await commit.GetParentCommitsAsync();
                    commit = parentIndex <= parents.Length ? parents[parentIndex - 1] : null;
                }
            }
        }

        return commit ?? throw ExitException.Refused($"--since {sinceRef}: ran out of history applying ~/^ suffixes");
    }

    /// <summary>The commit of a ref given by its full name (<c>refs/heads/x</c>, <c>refs/remotes/origin/x</c>,
    /// <c>refs/tags/x</c>), which names one ref whatever else is called <c>x</c>; null for any other name.</summary>
    static async Task<Commit?> ResolveFullNameAsync(StructuredRepository repo, string name)
    {
        if (After("refs/heads/") is { } local)
        {
            return await BranchHeadAsync(repo, local, remote: false);
        }

        if (After("refs/remotes/") is { } tracking)
        {
            return await BranchHeadAsync(repo, tracking, remote: true);
        }

        return After("refs/tags/") is { } tagName && repo.Tags.TryGetValue(tagName, out var tag)
            ? await tag.GetCommitAsync()
            : null;

        string? After(string prefix) => name.StartsWith(prefix, StringComparison.Ordinal)
            ? name[prefix.Length..]
            : null;
    }

    /// <summary>The head of the local or the remote-tracking branch of that name, or null when there is none.</summary>
    internal static async Task<Commit?> BranchHeadAsync(StructuredRepository repo, string name, bool remote) =>
        repo.BranchesAll.TryGetValue(name, out var branches)
        && branches.FirstOrDefault(b => b.IsRemote == remote) is { } branch
            ? await branch.GetHeadCommitAsync()
            : null;

    /// <summary>The one commit an abbreviated hash names. Like git reading a commit-ish, objects that aren't
    /// commits (blobs, trees) don't count against it. Refuses the run when two or more commits share the prefix;
    /// null when nothing matches, so the caller reports an unknown ref. A match that can't be read throws: it might be
    /// a second commit, so the prefix can't be called unique without it.</summary>
    static async Task<Commit?> ResolveAbbreviatedAsync(StructuredRepository repo, string gitDir, string prefix)
    {
        var commits = new List<Hash>();
        foreach (var hex in AbbreviatedHash.Expand(gitDir, prefix))
        {
            var hash = Hash.Parse(hex);
            ObjectStreamResult raw;
            try
            {
                raw = await repo.OpenRawObjectStreamAsync(hash);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(
                    $"short hash '{prefix}' matches object {hex}, which can't be read ({e.Message}); pass the full commit hash", e);
            }

            using (raw.Stream)
            {
                if (raw.Type == ObjectTypes.Commit)
                {
                    commits.Add(hash);
                }
            }
        }

        return commits.Count switch
        {
            0 => null,
            1 => await repo.GetCommitAsync(commits[0]),
            _ => throw ExitException.Refused(
                $"--since: short hash '{prefix}' is ambiguous — it matches {commits.Count} commits ("
              + string.Join(", ", commits.Select(h => h.ToString()[..12]))
              + "). Give more digits, or the full commit hash.")
        };
    }

    // "main~2^2~1" → ("main", [(1,2), (2,1), (1,1)]): ~N = N primary-parent steps,
    // ^N = one step to parent #N (^ alone = ^1).
    static (string BaseName, List<(int ParentIndex, int Count)> Ops) SplitRevOps(string r)
    {
        var i = r.IndexOfAny(['~', '^']);
        if (i < 0)
        {
            return (r, []);
        }

        var ops = new List<(int, int)>();
        var rest = r[i..];
        var pos = 0;
        while (pos < rest.Length)
        {
            var op = rest[pos++];
            var start = pos;
            while (pos < rest.Length && char.IsAsciiDigit(rest[pos]))
            {
                pos++;
            }

            var n = pos > start ? int.Parse(rest[start..pos]) : 1;
            ops.Add(op == '~' ? (1, n) : (n, 1));
        }

        return (r[..i], ops);
    }

    /// <summary>A commit's parents by hash, which a shallow clone that lacks the parents themselves still tells.
    /// </summary>
    internal static async Task<IReadOnlyList<Hash>> ParentHashesAsync(StructuredRepository repo, Commit commit)
    {
        const string header = "parent ";
        var parents = new List<Hash>();
        var raw = await repo.OpenRawObjectStreamAsync(commit.Hash);
        using var reader = new StreamReader(raw.Stream);
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
        {
            if (line.StartsWith(header, StringComparison.Ordinal))
            {
                parents.Add(Hash.Parse(line[header.Length..]));
            }
        }

        return parents;
    }

    // Nearest common ancestor via a paint-down walk: pop newest-first, tag each commit
    // with which side(s) reached it, first commit tagged from both sides wins. Wonky
    // committer dates (rebases) can pick a slightly older ancestor — over-inclusive,
    // never under-inclusive, so verdict scoping stays safe. A parent of b is answered without
    // the walk, which would need history a shallow clone may lack.
    internal static async Task<Commit?> FindMergeBaseAsync(StructuredRepository repo, Commit a, Commit b)
    {
        if (a.Hash.Equals(b.Hash) || (await ParentHashesAsync(repo, b)).Contains(a.Hash))
        {
            return a;
        }

        var flags = new Dictionary<Hash, int>();
        var queue = new PriorityQueue<Commit, DateTimeOffset>(
            Comparer<DateTimeOffset>.Create((x, y) => y.CompareTo(x)));

        void Add(Commit c, int f)
        {
            var cur = flags.GetValueOrDefault(c.Hash);
            if ((cur | f) == cur)
            {
                return;
            }

            flags[c.Hash] = cur | f;
            queue.Enqueue(c, c.Committer.Date);
        }

        Add(a, 1);
        Add(b, 2);
        while (queue.Count > 0)
        {
            var c = queue.Dequeue();
            if (flags[c.Hash] == 3)
            {
                return c;
            }

            foreach (var p in await c.GetParentCommitsAsync())
            {
                Add(p, flags[c.Hash]);
            }
        }

        return null;
    }

    // Walk the worktree finding source files that differ from HEAD: tracked files are
    // change-checked by recomputing the git blob hash from disk bytes (no blob is ever
    // inflated for an unchanged file); files absent from the HEAD tree are untracked.
    // .gitignore filtering (GitReader's Glob, nested files combined ancestor-first) gates
    // only UNTRACKED discovery — a tracked file is a candidate no matter what ignore
    // patterns say, matching git. A filter-normalized blob (CRLF/clean) just makes its
    // file a false candidate; the CRLF-insensitive content diff then discards it.
    static async Task ScanWorktreeAsync(
        string repoRoot, Dictionary<string, TreeBlobEntry> headBlobs,
        HashSet<string> candidates, List<string> untracked)
    {
        await Scan(repoRoot, "", [(0, Glob.GetCommonIgnoreFilter())]);

        async Task Scan(string dirAbs, string dirRel, List<(int BaseLen, GlobFilter Filter)> filters)
        {
            var gitignore = Path.Combine(dirAbs, ".gitignore");
            if (File.Exists(gitignore))
            {
                using var r = new StreamReader(gitignore);
                filters = [.. filters, (dirRel.Length, await Glob.CreateExcludeFilterFromGitignoreAsync(r))];
            }

            foreach (var entryAbs in Directory.EnumerateFileSystemEntries(dirAbs))
            {
                var name = Path.GetFileName(entryAbs);
                var rel = dirRel + name;
                if (Directory.Exists(entryAbs))
                {
                    // Prune ignored directories (like git does; a tracked file inside one —
                    // `git add -f` — loses worktree-edit detection, but its committed
                    // changes still surface via the tree compare).
                    if (name is ".git" || IsIgnored(filters, rel + "/"))
                    {
                        continue;
                    }

                    await Scan(entryAbs, rel + "/", filters);
                    continue;
                }

                if (!IsSource(name))
                {
                    continue;
                }

                if (headBlobs.TryGetValue(rel, out var tracked))
                {
                    if (!DiskMatchesBlob(entryAbs, tracked))
                    {
                        candidates.Add(rel);
                    }
                }
                else if (!IsIgnored(filters, rel))
                {
                    untracked.Add(rel);
                }
            }
        }

        static bool IsIgnored(List<(int BaseLen, GlobFilter Filter)> filters, string rel)
        {
            // Ancestor-first so a deeper .gitignore's verdict (incl. ! re-includes) wins;
            // each file's patterns are relative to its own directory.
            var state = GlobFilterStates.NotExclude;
            foreach (var (baseLen, filter) in filters)
            {
                state = filter(state, rel[baseLen..]);
            }

            return state == GlobFilterStates.Exclude;
        }
    }

    // git blob identity from disk bytes: sha1("blob <len>\0" + content). Cheap enough to
    // run over every tracked source file in the repo, and it never touches the object store. A
    // SHA-256 object-format repo (rare) defeats the shortcut — everything becomes a
    // candidate and the content diff decides, slower but still correct.
    static bool DiskMatchesBlob(string absPath, TreeBlobEntry blob)
    {
        var hash = blob.Hash.HashCode;
        if (hash.Length != 20)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(absPath);
        }
        catch (IOException)
        {
            return false; // unreadable → let the diff decide
        }

        var header = System.Text.Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        using var sha = System.Security.Cryptography.SHA1.Create();
        sha.TransformBlock(header, 0, header.Length, null, 0);
        sha.TransformFinalBlock(bytes, 0, bytes.Length);
        return sha.Hash.AsSpan().SequenceEqual(hash);
    }

    // path (repo-relative, '/'-separated) → blob entry, for one commit's whole tree.
    // Hash-only compares are done against these; content is opened lazily per candidate.
    static async Task<Dictionary<string, TreeBlobEntry>> CollectBlobsAsync(Commit commit)
    {
        var map = new Dictionary<string, TreeBlobEntry>(StringComparer.Ordinal);
        var root = await commit.GetTreeRootAsync();
        Walk(root.Children, "");
        return map;

        void Walk(TreeEntry[] children, string prefix)
        {
            foreach (var entry in children)
            {
                switch (entry)
                {
                    case TreeBlobEntry blob:
                        map[prefix + blob.Name] = blob;
                        break;
                    case TreeDirectoryEntry dir:
                        Walk(dir.Children, prefix + dir.Name + "/");
                        break;
                // submodules: separate repos, never part of this build's sources
                }
            }
        }
    }
}

/// <summary>The open repository, its root, and the commit it has checked out.</summary>
internal sealed record Checkout(StructuredRepository Repo, string Root, Commit Head);

/// <summary>The commit a scope counts changes from, and the ref that names it.</summary>
internal sealed record SinceBase(string Ref, Commit Commit);
