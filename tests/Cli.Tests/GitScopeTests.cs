using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// GitScope.Compute against real repositories built per test with the git CLI (the CLI is
/// a TEST dependency only — the product reads repos through GitReader). Scratch dirs live
/// under the system temp root, which on macOS is symlinked (/tmp → /private/tmp) — so
/// every test here also exercises the canonicalization that keeps git paths and compiler
/// paths from splitting identity.
/// </summary>
public class GitScopeTests
{
    // ---- scratch-repo plumbing ----------------------------------------------------

    internal static string NewRepo(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", name);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        return dir;
    }

    /// <summary>Machine-config-independent git: no global/system config, identity and
    /// signing pinned per call so commits work on any machine/CI.</summary>
    internal static void Git(string dir, params string[] args) => GitIo(dir, null, args);

    /// <summary><see cref="Git"/>, returning stdout trimmed.</summary>
    internal static string GitOut(string dir, params string[] args) => GitIo(dir, null, args).Trim();

    static string GitIo(string dir, string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
        foreach (var a in (string[])["-c", "user.name=t", "-c", "user.email=t@t",
                     "-c", "commit.gpgsign=false", "-c", "protocol.file.allow=always", .. args])
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        if (stdin is not null)
        {
            p.StandardInput.Write(stdin);
            p.StandardInput.Close();
        }

        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        var stdout = stdoutTask.GetAwaiter().GetResult();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed in {dir}: {stderr}");
        }

        return stdout;
    }

    internal static void Write(string dir, string relPath, string content)
    {
        var p = Path.Combine(dir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    internal static void Commit(string dir, string message)
    {
        Git(dir, "add", "-A");
        Git(dir, "commit", "-m", message);
    }

    internal static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    /// <summary>The scope entry for a repo-relative path, resolved through the same
    /// canonicalization the product applies (temp dirs are symlinked on macOS).</summary>
    static IReadOnlyList<LineRange>? RangesFor(GitScope scope, string dir, string relPath)
    {
        var abs = Path.Combine(dir, relPath);
        var key = scope.Changed.Keys.FirstOrDefault(k =>
            string.Equals(Path.GetFileName(k), Path.GetFileName(relPath), StringComparison.OrdinalIgnoreCase)
            && scope.ContainsFile(abs));
        return key is null ? null : scope.Changed[key];
    }

    // ---- worktree diffs -----------------------------------------------------------

    [Test]
    public async Task Uncommitted_edit_yields_the_edited_lines()
    {
        var dir = NewRepo("uncommitted-edit");
        Write(dir, "Calc.cs", Lines("class Calc", "{", "    int Add(int a, int b) => a + b;", "}"));
        Commit(dir, "base");
        Write(dir, "Calc.cs", Lines("class Calc", "{", "    int Add(int a, int b) => a - b;", "}"));

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "Calc.cs")).IsEquivalentTo([new LineRange(3, 3)]);
        await Assert.That(scope.IntersectsChangedLines(Path.Combine(dir, "Calc.cs"), 3, 3)).IsTrue();
        await Assert.That(scope.IntersectsChangedLines(Path.Combine(dir, "Calc.cs"), 1, 2)).IsFalse();
    }

    [Test]
    public async Task Clean_tree_vs_head_is_empty()
    {
        var dir = NewRepo("clean-tree");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Staged_then_reverted_file_is_out_of_scope()
    {
        var dir = NewRepo("staged-reverted");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        Write(dir, "A.cs", Lines("class A { int X; }"));
        Git(dir, "add", "A.cs"); // staged…
        Write(dir, "A.cs", Lines("class A { }")); // …then reverted in the worktree

        var scope = GitScope.Compute("HEAD", dir);

        // The build compiles the worktree, which equals base — no such mutant exists.
        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Untracked_file_is_whole_file_in_scope_and_gitignore_respected()
    {
        var dir = NewRepo("untracked");
        Write(dir, "A.cs", Lines("class A { }"));
        Write(dir, ".gitignore", Lines("Ignored.cs"));
        Commit(dir, "base");
        Write(dir, "New.cs", Lines("class New { }"));
        Write(dir, "Ignored.cs", Lines("class Ignored { }"));

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "New.cs")).IsEquivalentTo([new LineRange(1, int.MaxValue)]);
    }

    [Test]
    public async Task Fs_changes_count_committed_uncommitted_and_untracked()
    {
        var dir = NewRepo("fsharp");
        Write(dir, "Calc.fs", Lines("module Calc", "", "let add a b = a + b"));
        Write(dir, "Parse.fs", Lines("module Parse", "", "let id x = x"));
        Commit(dir, "base");
        Write(dir, "Calc.fs", Lines("module Calc", "", "let add a b = a - b"));
        Commit(dir, "committed edit");
        Write(dir, "Parse.fs", Lines("module Parse", "", "let id x = x", "let k x _ = x")); // dirty edit
        Write(dir, "New.fs", Lines("module New")); // untracked

        var scope = GitScope.Compute("HEAD~1", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(3);
        await Assert.That(RangesFor(scope, dir, "Calc.fs")).IsEquivalentTo([new LineRange(3, 3)]);
        await Assert.That(RangesFor(scope, dir, "Parse.fs")).IsEquivalentTo([new LineRange(4, 4)]);
        await Assert.That(RangesFor(scope, dir, "New.fs")).IsEquivalentTo([new LineRange(1, int.MaxValue)]);
    }

    [Test]
    public async Task Non_source_changes_are_ignored()
    {
        var dir = NewRepo("non-source");
        Write(dir, "A.cs", Lines("class A { }"));
        Write(dir, "readme.md", Lines("hello"));
        Write(dir, "Script.fsx", Lines("printfn \"hi\""));
        Commit(dir, "base");
        Write(dir, "readme.md", Lines("hello", "world"));
        Write(dir, "data.json", Lines("{}"));
        Write(dir, "Script.fsx", Lines("printfn \"bye\""));
        Write(dir, "A.fsi", Lines("module A"));

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Deleted_file_is_out_of_scope()
    {
        var dir = NewRepo("deleted");
        Write(dir, "A.cs", Lines("class A { }"));
        Write(dir, "B.cs", Lines("class B { }"));
        Commit(dir, "base");
        File.Delete(Path.Combine(dir, "B.cs"));

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Crlf_only_worktree_difference_is_out_of_scope()
    {
        var dir = NewRepo("crlf");
        Write(dir, "A.cs", "class A\n{\n}\n");
        Commit(dir, "base");
        Write(dir, "A.cs", "class A\r\n{\r\n}\r\n"); // line-ending flip only

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    // ---- merge-base (PR) semantics -------------------------------------------------

    [Test]
    public async Task Branch_diff_uses_merge_base_not_current_tip()
    {
        var dir = NewRepo("merge-base");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "base");
        Git(dir, "checkout", "-b", "feature");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "feature work");
        // main moves on AFTER the branch point — that change must NOT be in scope.
        Git(dir, "checkout", "main");
        Write(dir, "Other.cs", Lines("class Other { }"));
        Commit(dir, "main moved on");
        Git(dir, "checkout", "feature");

        var scope = GitScope.Compute("main", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Committed_and_uncommitted_changes_both_count()
    {
        var dir = NewRepo("committed-plus-dirty");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Write(dir, "B.cs", Lines("class B", "{", "}"));
        Commit(dir, "base");
        Git(dir, "checkout", "-b", "feature");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "committed edit");
        Write(dir, "B.cs", Lines("class B", "{", "    int Y;", "}")); // dirty edit

        var scope = GitScope.Compute("main", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(2);
        await Assert.That(RangesFor(scope, dir, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
        await Assert.That(RangesFor(scope, dir, "B.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Committed_then_reverted_in_worktree_is_out_of_scope()
    {
        var dir = NewRepo("committed-reverted");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        Git(dir, "checkout", "-b", "feature");
        Write(dir, "A.cs", Lines("class A { int X; }"));
        Commit(dir, "edit");
        Write(dir, "A.cs", Lines("class A { }")); // worktree back to base content

        var scope = GitScope.Compute("main", dir);

        await Assert.That(scope!.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Rename_comes_back_as_whole_new_file()
    {
        // Documented v1 trade-off: no rename detection — over-inclusive, never missing.
        var dir = NewRepo("rename");
        Write(dir, "Old.cs", Lines("class C", "{", "}"));
        Commit(dir, "base");
        Git(dir, "mv", "Old.cs", "New.cs");
        Commit(dir, "rename");

        var scope = GitScope.Compute("HEAD~1", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "New.cs")).IsEquivalentTo([new LineRange(1, int.MaxValue)]);
    }

    // ---- ref resolution -----------------------------------------------------------

    [Test]
    public async Task Tilde_suffix_walks_primary_parents()
    {
        var dir = NewRepo("tilde");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "one");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "two");

        var scope = GitScope.Compute("HEAD~1", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Tags_resolve()
    {
        var dir = NewRepo("tags");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        Git(dir, "tag", "v1.0");
        Write(dir, "A.cs", Lines("class A { int X; }"));

        var scope = GitScope.Compute("v1.0", dir);

        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Remote_tracking_branch_resolves()
    {
        var upstream = NewRepo("remote-upstream");
        Write(upstream, "A.cs", Lines("class A", "{", "}"));
        Commit(upstream, "base");
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "remote-clone");
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Git(Path.GetTempPath(), "clone", upstream, dir);
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));

        var scope = GitScope.Compute("origin/main", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, dir, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Detached_head_works()
    {
        var dir = NewRepo("detached");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        Git(dir, "checkout", "--detach");
        Write(dir, "A.cs", Lines("class A { int X; }"));

        var scope = GitScope.Compute("HEAD", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Linked_worktree_sees_its_own_edits()
    {
        // `git worktree add` layouts (.git is a FILE pointing into the main repo's gitdir)
        // are exactly what Conductor workspaces and many CI setups are. The worktree has
        // its own HEAD and index; refs/objects live in the main gitdir.
        var main = NewRepo("worktree-main");
        Write(main, "A.cs", Lines("class A", "{", "}"));
        Commit(main, "base");
        var wt = Path.Combine(Path.GetTempPath(), "cli-tests", "worktree-linked");
        if (Directory.Exists(wt))
        {
            Directory.Delete(wt, recursive: true);
        }

        Git(main, "worktree", "add", "-b", "feature", wt);
        Write(wt, "A.cs", Lines("class A", "{", "    int X;", "}"));

        var scope = GitScope.Compute("main", wt);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
        await Assert.That(RangesFor(scope, wt, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Short_hash_resolves_a_loose_commit()
    {
        var dir = NewRepo("short-hash-loose");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "one");
        var one = GitOut(dir, "rev-parse", "HEAD");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "two");

        var scope = GitScope.Compute(one[..7], dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.BaseSha).IsEqualTo(one);
        await Assert.That(RangesFor(scope, dir, "A.cs")).IsEquivalentTo([new LineRange(3, 3)]);
    }

    [Test]
    public async Task Short_hash_takes_suffixes_and_any_case()
    {
        var dir = NewRepo("short-hash-suffix");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "one");
        var one = GitOut(dir, "rev-parse", "HEAD");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "two");
        var two = GitOut(dir, "rev-parse", "HEAD");

        var scope = GitScope.Compute(two[..8].ToUpperInvariant() + "~1", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.BaseSha).IsEqualTo(one);
    }

    [Test]
    public async Task Short_hash_resolves_from_a_linked_worktree()
    {
        // The worktree's gitdir holds no objects: they are in the main repo's, named by its commondir file.
        var main = NewRepo("short-hash-wt-main");
        Write(main, "A.cs", Lines("class A", "{", "}"));
        Commit(main, "base");
        var baseSha = GitOut(main, "rev-parse", "HEAD");
        var wt = Path.Combine(Path.GetTempPath(), "cli-tests", "short-hash-wt-linked");
        if (Directory.Exists(wt))
        {
            Directory.Delete(wt, recursive: true);
        }

        Git(main, "worktree", "add", "-b", "feature", wt);
        Write(wt, "A.cs", Lines("class A", "{", "    int X;", "}"));

        var scope = GitScope.Compute(baseSha[..7], wt);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.BaseSha).IsEqualTo(baseSha);
    }

    [Test]
    public async Task Short_hash_shorter_than_four_digits_is_unknown()
    {
        var dir = NewRepo("short-hash-too-short");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        var head = GitOut(dir, "rev-parse", "HEAD");

        await Refused(() => GitScope.Compute(head[..3], dir), $"--since: unknown ref '{head[..3]}'");
    }

    [Test]
    public async Task Branch_named_like_a_short_hash_wins()
    {
        var dir = NewRepo("short-hash-vs-branch");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "one");
        var one = GitOut(dir, "rev-parse", "HEAD");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "two");
        var two = GitOut(dir, "rev-parse", "HEAD");
        Git(dir, "branch", two[..7], one); // a branch spelled as HEAD's short hash, pointing at the first commit

        var scope = GitScope.Compute(two[..7], dir);

        await Assert.That(scope!.BaseSha).IsEqualTo(one);
    }

    /// <summary>A packed repo dense enough that short prefixes collide: ~1000 commits, each with its own blob and
    /// tree, written by one fast-import (which writes a pack, not loose objects). Pinned timestamps make every
    /// hash, and so every collision, the same on each run.</summary>
    static (string Dir, Dictionary<string, string> Types) DensePackedRepo(string name)
    {
        var dir = NewRepo(name);
        var stream = new System.Text.StringBuilder();
        for (var i = 1; i <= 1000; i++)
        {
            var msg = $"c{i}\n";
            var content = $"content {i}\n";
            stream.Append("commit refs/heads/main\n")
                .Append($"mark :{i}\n")
                .Append($"committer t <t@t> {1700000000 + i} +0000\n")
                .Append($"data {msg.Length}\n{msg}");
            if (i > 1)
            {
                stream.Append($"from :{i - 1}\n");
            }

            stream.Append("M 100644 inline f.txt\n")
                .Append($"data {content.Length}\n{content}\n");
        }

        GitIo(dir, stream.ToString(), "fast-import", "--quiet");
        var types = GitOut(dir, "cat-file", "--batch-all-objects", "--batch-check=%(objectname) %(objecttype)")
            .Split('\n')
            .Select(l => l.Split(' '))
            .ToDictionary(p => p[0], p => p[1]);
        return (dir, types);
    }

    [Test]
    public async Task Short_hash_shared_by_two_commits_is_ambiguous()
    {
        var (dir, types) = DensePackedRepo("short-hash-ambiguous");
        var shared = types.Where(t => t.Value == "commit")
            .GroupBy(t => t.Key[..4])
            .First(g => g.Count() > 1)
            .Key;

        await Refused(() => GitScope.Compute(shared, dir), $"--since: short hash '{shared}' is ambiguous");
    }

    [Test]
    public async Task Short_hash_shared_with_a_blob_or_tree_still_names_the_commit()
    {
        var (dir, types) = DensePackedRepo("short-hash-commitish");
        var commit = types.Where(t => t.Value == "commit")
            .GroupBy(t => t.Key[..4])
            .Where(g => g.Count() == 1)
            .Select(g => g.Single().Key)
            .First(c => types.Keys.Any(o => o != c && o.StartsWith(c[..4], StringComparison.Ordinal)));

        var scope = GitScope.Compute(commit[..4], dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.BaseSha).IsEqualTo(commit);
    }

    [Test]
    public async Task Expand_finds_every_packed_name_under_odd_and_even_prefixes()
    {
        // ~12 names per first-byte bucket, so a lower bound searched from the wrong place would skip matches.
        var (dir, types) = DensePackedRepo("short-hash-expand");
        var gitDir = Path.Combine(dir, ".git");
        foreach (var len in (int[])[4, 5, 7])
        {
            foreach (var name in types.Keys.Take(200))
            {
                var expected = types
                    .Keys
                    .Where(k => k.StartsWith(name[..len], StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal);
                await Assert.That(AbbreviatedHash.Expand(gitDir, name[..len])).IsEquivalentTo(expected);
            }
        }
    }

    [Test]
    public async Task Caret_zero_is_the_commit_itself()
    {
        var dir = NewRepo("caret-zero");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "one");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        Commit(dir, "two");
        var two = GitOut(dir, "rev-parse", "HEAD");

        var scope = GitScope.Compute("HEAD^0", dir);

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.BaseSha).IsEqualTo(two);
        await Assert.That(scope.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Short_hash_matching_nothing_is_unknown()
    {
        var dir = NewRepo("short-hash-not-found");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");
        var head = GitOut(dir, "rev-parse", "HEAD");
        var missing = (head[0] == '0' ? "1" : "0") + head[1..7]; // differs from HEAD's in the first digit

        await Assert.That(AbbreviatedHash.Expand(Path.Combine(dir, ".git"), missing)).IsEmpty();
        await Refused(() => GitScope.Compute(missing, dir), $"--since: unknown ref '{missing}'");
    }

    [Test]
    public async Task Expand_follows_alternates_entries()
    {
        var lender = NewRepo("short-hash-alt-lender");
        Write(lender, "A.cs", Lines("class A { }"));
        Commit(lender, "base");
        Git(lender, "repack", "-a", "-d", "-q");
        var head = GitOut(lender, "rev-parse", "HEAD");
        var second = NewRepo("short-hash-alt-second");
        Write(second, "B.cs", Lines("class B { }"));
        Commit(second, "base");
        var secondHead = GitOut(second, "rev-parse", "HEAD");
        var borrower = NewRepo("short-hash-alt-borrower");
        Write(
            borrower,
            Path.Combine(".git", "objects", "info", "alternates"),
            $"# a comment\n{Path.Combine(lender, ".git", "objects")}\n{Path.Combine(second, ".git", "objects")}\n");

        var gitDir = Path.Combine(borrower, ".git");

        await Assert.That(AbbreviatedHash.BorrowsObjects(gitDir)).IsTrue();
        await Assert.That(AbbreviatedHash.Expand(gitDir, head[..7])).IsEquivalentTo([head]); // packed
        await Assert.That(AbbreviatedHash.Expand(gitDir, secondHead[..7])).IsEquivalentTo([secondHead]); // loose

        // Git C-quotes a path that needs escaping; rather than decode it, the lookup refuses.
        Write(
            borrower,
            Path.Combine(".git", "objects", "info", "alternates"),
            $"\"{Path.Combine(lender, ".git", "objects")}\"\n");

        await Assert.That(() => AbbreviatedHash.Expand(gitDir, head[..7]))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("pass the full commit hash");
        await Assert.That(AbbreviatedHash.BorrowsObjects(gitDir)).IsTrue();
    }

    [Test]
    public async Task Expand_refuses_a_version_1_pack_index()
    {
        // A v1 index isn't read as v2: the search refuses and asks for the full hash. GitReader can't read one
        // either, so HEAD fails too, and the run's error names the index and the fix.
        var (dir, types) = DensePackedRepo("short-hash-v1-idx");
        var packDir = Path.Combine(dir, ".git", "objects", "pack");
        var idx = Directory.GetFiles(packDir, "*.idx").Single();
        var pack = Path.ChangeExtension(idx, ".pack");
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        File.Delete(idx);
        Git(packDir, "index-pack", "--index-version=1", "-o", idx, pack);

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..6]))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("pass the full commit hash");
        await Refused(() => GitScope.Compute("HEAD", dir), "--since HEAD: ");
        await Assert
            .That(GitScope.LayoutHint(dir))
            .Contains(PathCanon.Full(idx))
            .And
            .Contains("git index-pack --index-version=2");

        File.SetAttributes(idx, FileAttributes.Normal);
        File.Delete(idx);
        Git(packDir, "index-pack", "--index-version=2", "-o", idx, pack);

        await Assert.That(GitScope.LayoutHint(dir)).IsEmpty();
        await Assert.That(GitScope.Compute("HEAD", dir)).IsNotNull();
    }

    [Test]
    public async Task Expand_refuses_a_truncated_pack_index()
    {
        // A pack index it can't read might hold a second match, so the search refuses rather than answer short.
        var (dir, types) = DensePackedRepo("short-hash-truncated-idx");
        var idx = Directory.GetFiles(Path.Combine(dir, ".git", "objects", "pack"), "*.idx").Single();
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        using (var f = new FileStream(idx, FileMode.Open, FileAccess.Write))
        {
            f.SetLength(8 + 256 * 4); // header and fan-out only: the name table is gone
        }

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..6]))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("pass the full commit hash");
    }

    [Test]
    [Arguments("refs/heads/auto", "local")]
    [Arguments("refs/tags/auto", "tagged")]
    [Arguments("refs/remotes/origin/auto", "tracked")]
    [Arguments("refs/heads/auto~1", "base")]
    public async Task A_full_ref_name_reaches_that_ref_whatever_else_has_its_short_name(string since, string commit)
    {
        // "auto" itself is --since's keyword, so a branch or tag of that name needs this.
        var dir = NewRepo("full-ref-name-" + commit);
        var commits = new Dictionary<string, string>();
        foreach (var name in (string[])["base", "local", "tagged", "tracked", "head"])
        {
            Write(dir, "A.cs", Lines($"class A {{ /* {name} */ }}"));
            Commit(dir, name);
            commits[name] = GitOut(dir, "rev-parse", "HEAD");
        }
        Git(dir, "branch", "auto", commits["local"]);
        Git(dir, "tag", "auto", commits["tagged"]);
        Git(dir, "update-ref", "refs/remotes/origin/auto", commits["tracked"]);

        await Assert.That(GitScope.Compute(since, dir).BaseSha).IsEqualTo(commits[commit]);

        // A full name that isn't there isn't taken for the short name of a branch spelled like it.
        Git(dir, "branch", "refs/tags/gone", commits["local"]);
        await Refused(() => GitScope.Compute("refs/tags/gone", dir), "--since: unknown ref 'refs/tags/gone'");
    }

    [Test]
    public async Task A_shallow_clone_that_lacks_the_history_names_the_fix()
    {
        var origin = NewRepo("shallow-origin");
        for (var i = 0; i < 3; i++)
        {
            Write(origin, "A.cs", Lines($"class A {{ int X = {i}; }}"));
            Commit(origin, $"c{i}");
        }
        Git(origin, "tag", "old", "HEAD~2");
        var dir = NewRepo("shallow-clone");
        Git(
            dir,
            "fetch",
            "--depth=1",
            new Uri(origin).AbsoluteUri,
            "main:refs/remotes/origin/main",
            "refs/tags/old:refs/tags/old");
        Git(dir, "checkout", "--detach", "origin/main");

        var stop = await Assert.That(() => GitScope.Compute("old", dir)).Throws<ExitException>();
        await Assert.That(stop!.Message).Contains("this clone is shallow").And.Contains("fetch-depth: 0");
    }

    [Test]
    public async Task Unknown_ref_is_refused()
    {
        var dir = NewRepo("unknown-ref");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");

        await Refused(() => GitScope.Compute("no-such-branch", dir), "--since: unknown ref 'no-such-branch'");
    }

    [Test]
    public async Task Outside_a_repo_is_refused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "not-a-repo");
        Directory.CreateDirectory(dir);

        await Refused(() => GitScope.Compute("main", dir), "--since: no git repository found");
    }

    /// <summary>The run is refused with 1 before anything is built, with a message that starts as given.</summary>
    private static async Task Refused(Func<GitScope> compute, string startsWith)
    {
        var stop = await Assert.That(compute).Throws<ExitException>();
        await Assert.That(stop!.ExitCode).IsEqualTo(1);
        await Assert.That(stop.Message).StartsWith(startsWith);
    }

    [Test]
    public async Task Anchor_in_a_subdirectory_finds_the_repo_root()
    {
        var dir = NewRepo("subdir-anchor");
        Write(dir, "src/Lib/A.cs", Lines("class A { }"));
        Commit(dir, "base");
        Write(dir, "src/Lib/A.cs", Lines("class A { int X; }"));

        var scope = GitScope.Compute("HEAD", Path.Combine(dir, "src", "Lib"));

        await Assert.That(scope).IsNotNull();
        await Assert.That(scope!.Changed).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Cache_key_tracks_the_changed_file_set_not_the_ranges()
    {
        var dir = NewRepo("digest");
        Write(dir, "A.cs", Lines("class A", "{", "}"));
        Commit(dir, "base");
        Write(dir, "A.cs", Lines("class A", "{", "    int X;", "}"));
        var one = GitScope.Compute("HEAD", dir)!;
        // Different edit, same file set → same key (the wrapper only consumes files;
        // the line filter is applied CLI-side on every run).
        Write(dir, "A.cs", Lines("class A", "{", "}", "// trailing"));
        var two = GitScope.Compute("HEAD", dir)!;
        // Second file enters the set → key moves.
        Write(dir, "B.cs", Lines("class B { }"));
        var three = GitScope.Compute("HEAD", dir)!;

        await Assert.That(SinceKey(one)).IsEqualTo(SinceKey(two));
        await Assert.That(SinceKey(three)).IsNotEqualTo(SinceKey(two));
    }

    /// <summary>The scope's contribution to the instrument-cache stamp, exactly as a run
    /// derives it: through the request the changed-file set is handed to.</summary>
    static string SinceKey(GitScope scope) => new Mutato.InstrumentationRequest
    {
        CatalogPath = "",
        OnlyAssembly = "",
        SinceFiles = scope.ChangedFiles,
    }.CacheKey();
}
