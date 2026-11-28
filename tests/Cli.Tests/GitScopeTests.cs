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

    static string NewRepo(string name)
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
    static void Git(string dir, params string[] args) => GitIo(dir, null, args);

    /// <summary><see cref="Git"/>, returning stdout trimmed.</summary>
    static string GitOut(string dir, params string[] args) => GitIo(dir, null, args).Trim();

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

    /// <summary>Runs <paramref name="command"/> through bash in <paramref name="dir"/>, as a user pasting it would,
    /// with the same machine-independent git config as <see cref="Git"/>.</summary>
    static void Shell(string dir, string command)
    {
        var psi = new ProcessStartInfo("bash")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        using var p = Process.Start(psi)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        stdoutTask.GetAwaiter().GetResult();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"{command} failed in {dir}: {stderr}");
        }
    }

    static void Write(string dir, string relPath, string content)
    {
        var p = Path.Combine(dir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    static void Commit(string dir, string message)
    {
        Git(dir, "add", "-A");
        Git(dir, "commit", "-m", message);
    }

    static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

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
    public async Task Non_cs_changes_are_ignored()
    {
        var dir = NewRepo("non-cs");
        Write(dir, "A.cs", Lines("class A { }"));
        Write(dir, "readme.md", Lines("hello"));
        Commit(dir, "base");
        Write(dir, "readme.md", Lines("hello", "world"));
        Write(dir, "data.json", Lines("{}"));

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

        await Assert.That(GitScope.Compute(head[..3], dir)).IsNull();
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

        await Assert.That(GitScope.Compute(shared, dir)).IsNull();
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
    public async Task Expand_follows_a_c_quoted_alternates_entry()
    {
        // Git C-quotes an alternate path that needs escaping; non-ASCII comes out as octal UTF-8 bytes. The entry
        // ends at its closing quote, so a CRLF's \r after it is the separator, and the next entry still counts.
        var lender = NewRepo("short-hash-alt pool é");
        Write(lender, "A.cs", Lines("class A { }"));
        Commit(lender, "base");
        var head = GitOut(lender, "rev-parse", "HEAD");
        var second = NewRepo("short-hash-alt-second");
        Write(second, "B.cs", Lines("class B { }"));
        Commit(second, "base");
        var secondHead = GitOut(second, "rev-parse", "HEAD");
        var borrower = NewRepo("short-hash-alt-borrower");
        var quoted = Path.Combine(lender, ".git", "objects").Replace("\\", "\\\\").Replace("é", "\\303\\251");
        Write(borrower, Path.Combine(".git", "objects", "info", "alternates"),
            $"\"{quoted}\"\r\n{Path.Combine(second, ".git", "objects")}\n");

        var gitDir = Path.Combine(borrower, ".git");

        await Assert.That(AbbreviatedHash.BorrowsObjects(gitDir)).IsTrue();
        await Assert.That(AbbreviatedHash.Expand(gitDir, head[..7])).Contains(head);
        await Assert.That(AbbreviatedHash.Expand(gitDir, secondHead[..7])).Contains(secondHead);
    }

    [Test]
    [Arguments("\"a\\\"b\"\r\n", true, "a\"b", 6)]
    [Arguments("\"caf\\303\\251\"", true, "café", 13)]
    [Arguments("\"tab\\there\"", true, "tab\there", 11)]
    [Arguments("\"a\\qb\"", false, "", 0)] // unknown escape
    [Arguments("\"a\\30\"", false, "", 0)] // short octal
    [Arguments("\"no closing quote", false, "", 0)]
    public async Task Unquote_matches_git(string text, bool ok, string value, int end)
    {
        var decoded = AbbreviatedHash.TryUnquoteC(text, 0, out var got, out var gotEnd);

        await Assert.That(decoded).IsEqualTo(ok);
        if (ok)
        {
            await Assert.That(got).IsEqualTo(value);
            await Assert.That(gotEnd).IsEqualTo(end);
        }
    }

    [Test]
    public async Task Expand_follows_six_alternate_links_and_no_more()
    {
        // Git reads the alternates of stores up to depth 5 (the repository's own is 0), so a chain R0 -> ... -> R6
        // reaches R6, and R7 one link further is ignored.
        var repos = Enumerable.Range(0, 8).Select(i => NewRepo($"short-hash-alt-chain-{i}")).ToArray();
        for (var i = 0; i < 7; i++)
        {
            Write(repos[i], Path.Combine(".git", "objects", "info", "alternates"),
                Path.Combine(repos[i + 1], ".git", "objects") + "\n");
        }

        string HeadOf(string dir, string file)
        {
            Write(dir, file, Lines($"class {Path.GetFileNameWithoutExtension(file)} {{ }}"));
            Commit(dir, "base");
            return GitOut(dir, "rev-parse", "HEAD");
        }

        var sixth = HeadOf(repos[6], "Six.cs");
        var seventh = HeadOf(repos[7], "Seven.cs");
        var gitDir = Path.Combine(repos[0], ".git");

        await Assert.That(AbbreviatedHash.Expand(gitDir, sixth[..7])).Contains(sixth);
        await Assert.That(AbbreviatedHash.Expand(gitDir, seventh[..7])).DoesNotContain(seventh);
    }

    [Test]
    public async Task Expand_takes_an_unquoted_alternates_entry_as_the_raw_line()
    {
        // Git takes an unquoted entry as the raw line, so a store whose name ends in a space and a CR is that store.
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("Windows path names can't end in a space or hold a CR");
        }

        var lender = NewRepo("short-hash-alt-trailing-lender");
        Write(lender, "A.cs", Lines("class A { }"));
        Commit(lender, "base");
        var head = GitOut(lender, "rev-parse", "HEAD");
        var pool = Path.Combine(lender, "pool \r"); // the store itself is named with the trailing space and CR
        Directory.Move(Path.Combine(lender, ".git", "objects"), pool);
        var borrower = NewRepo("short-hash-alt-trailing-borrower");
        Write(borrower, Path.Combine(".git", "objects", "info", "alternates"), "# a comment line\n" + pool + "\n");

        await Assert.That(AbbreviatedHash.Expand(Path.Combine(borrower, ".git"), head[..7])).Contains(head);
    }

    [Test]
    public async Task Expand_throws_on_an_alternate_store_it_cannot_search()
    {
        // Directory.Exists answers false for a store it can't stat, which would make a prefix shared with a commit
        // in that store look unique; the search must fail instead.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            Skip.Test("needs Unix permissions that bind the test user");
        }

        var lender = NewRepo("short-hash-alt-locked-lender");
        Write(lender, "A.cs", Lines("class A { }"));
        Commit(lender, "base");
        var head = GitOut(lender, "rev-parse", "HEAD");
        var borrower = NewRepo("short-hash-alt-locked-borrower");
        var lenderObjects = Path.Combine(lender, ".git", "objects");
        Write(borrower, Path.Combine(".git", "objects", "info", "alternates"), lenderObjects + "\n");
        var mode = File.GetUnixFileMode(lenderObjects);
        File.SetUnixFileMode(lenderObjects, UnixFileMode.None);
        try
        {
            await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(borrower, ".git"), head[..7]))
                .Throws<UnauthorizedAccessException>();
        }
        finally
        {
            File.SetUnixFileMode(lenderObjects, mode); // so the next run can delete it
        }
    }

    [Test]
    public async Task Expand_throws_on_a_version_1_pack_index()
    {
        // GitReader can't read a v1 index whatever the ref, so a name found in one would only fail later.
        var (dir, types) = DensePackedRepo("short-hash-v1-idx");
        var packDir = Path.Combine(dir, ".git", "objects", "pack");
        var idx = Directory.GetFiles(packDir, "*.idx").Single();
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        File.Delete(idx);
        Git(packDir, "index-pack", "--index-version=1", "-o", idx, Path.ChangeExtension(idx, ".pack"));

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..6]))
            .Throws<InvalidDataException>();
        // GitReader fails on HEAD before any short hash is expanded, so the run's error names the fix itself.
        await Assert.That(GitScope.Compute("HEAD", dir)).IsNull();
        var command = AbbreviatedHash.ReindexCommand(idx)!;
        await Assert.That(GitScope.LayoutHint(dir)).Contains(idx).And.Contains(command);
        await Assert.That(command).DoesNotContain(dir); // no repository path to be read as shell code

        // The suggested command, pasted into a shell inside the repository, fixes the index even where a repack
        // wouldn't: a kept pack, under pack.indexVersion=1.
        File.WriteAllText(Path.ChangeExtension(idx, ".keep"), "");
        Git(dir, "config", "pack.indexVersion", "1");
        if (!OperatingSystem.IsWindows())
        {
            Shell(dir, command);
        }
        else
        {
            Git(dir, "index-pack", "--index-version=2", Path.ChangeExtension(idx, ".pack"));
        }

        await Assert.That(GitScope.LayoutHint(dir)).IsEmpty();
        await Assert.That(GitScope.Compute("HEAD", dir)).IsNotNull();
    }

    [Test]
    public async Task Expand_throws_on_a_truncated_pack_index()
    {
        // A pack index it can't read might hold a second match, so the search fails rather than answer short.
        var (dir, types) = DensePackedRepo("short-hash-truncated-idx");
        var idx = Directory.GetFiles(Path.Combine(dir, ".git", "objects", "pack"), "*.idx").Single();
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        using (var f = new FileStream(idx, FileMode.Open, FileAccess.Write))
        {
            f.SetLength(8 + 256 * 4); // header and fan-out only: the name table is gone
        }

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..6]))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("pack-$(touch pwned).idx")]
    [Arguments("pack-`id`.idx")]
    [Arguments("pack-.idx")]
    [Arguments("other.idx")]
    public async Task Reindex_command_is_offered_only_for_git_pack_names(string fileName)
    {
        // Anything but git's pack-<hex> name could carry shell syntax into the pasted command, so none is offered.
        await Assert.That(AbbreviatedHash.ReindexCommand(Path.Combine("objects", "pack", fileName))).IsNull();
        await Assert.That(AbbreviatedHash.ReindexAdvice(Path.Combine("objects", "pack", fileName)))
            .Contains("git index-pack --index-version=2");
    }

    [Test]
    [Arguments("first")]
    [Arguments("ff")]
    public async Task Expand_throws_on_a_fan_out_miscount_that_still_ascends(string bucket)
    {
        // One count off by one keeps the table ascending but drops the bucket's last name. The names either side of
        // the bucket give it away, and for the top bucket (whose count is the total) the pack's own count does.
        var (dir, types) = DensePackedRepo($"short-hash-miscount-fanout-{bucket}");
        var idx = Directory.GetFiles(Path.Combine(dir, ".git", "objects", "pack"), "*.idx").Single();
        var target = bucket == "ff"
            ? types.Keys.First(k => k.StartsWith("ff", StringComparison.Ordinal))
            : types.Keys.First();
        var at = 8 + Convert.ToByte(target[..2], 16) * 4;
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        using (var f = new FileStream(idx, FileMode.Open, FileAccess.ReadWrite))
        {
            var count = new byte[4];
            f.Position = at;
            f.ReadExactly(count);
            var lowered = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(count) - 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(count, lowered);
            f.Position = at;
            f.Write(count);
        }

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), target[..6]))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task V1_index_in_an_alternate_store_gets_general_advice()
    {
        // The concrete command names this repository's own pack dir, which doesn't hold the alternate's pack.
        var lender = NewRepo("short-hash-alt-v1-lender");
        Write(lender, "A.cs", Lines("class A { }"));
        Commit(lender, "base");
        var head = GitOut(lender, "rev-parse", "HEAD");
        Git(lender, "repack", "-a", "-d", "-q");
        var packDir = Path.Combine(lender, ".git", "objects", "pack");
        var idx = Directory.GetFiles(packDir, "*.idx").Single();
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        File.Delete(idx);
        Git(packDir, "index-pack", "--index-version=1", "-o", idx, Path.ChangeExtension(idx, ".pack"));
        var borrower = NewRepo("short-hash-alt-v1-borrower");
        Write(
            borrower,
            Path.Combine(".git", "objects", "info", "alternates"),
            Path.Combine(lender, ".git", "objects") + "\n");

        string MessageFrom(string repo)
        {
            try
            {
                AbbreviatedHash.Expand(Path.Combine(repo, ".git"), head[..7]);
                return "";
            }
            catch (InvalidDataException e)
            {
                return e.Message;
            }
        }

        await Assert.That(MessageFrom(lender)).Contains(AbbreviatedHash.ReindexCommand(idx)!);
        await Assert
            .That(MessageFrom(borrower))
            .Contains("git index-pack --index-version=2")
            .And
            .DoesNotContain("rev-parse");
    }

    /// <summary>Moves a pack away for the length of one read, then back under the same name: what a repack that
    /// rewrites the same objects (A -> B -> A) looks like to a search that reads it in between.</summary>
    sealed class PackAway : IDisposable
    {
        readonly string pack;

        public PackAway(string idx)
        {
            pack = Path.ChangeExtension(idx, ".pack");
            File.Move(pack, pack + ".away");
        }

        public void Dispose() => File.Move(pack + ".away", pack);
    }

    [Test]
    public async Task Expand_reruns_a_pass_whose_pack_vanished_and_came_back()
    {
        // The listing before and after the search match (A -> B -> A), but the pack was skipped while it was gone,
        // so that pass mustn't count; the rerun reads it.
        var (dir, types) = DensePackedRepo("short-hash-aba");
        var target = types.Keys.First();
        var reads = 0;
        AbbreviatedHash.AroundPackRead.Value = idx => ++reads == 1 ? new PackAway(idx) : null;
        try
        {
            await Assert.That(AbbreviatedHash.Expand(Path.Combine(dir, ".git"), target[..7])).Contains(target);
            await Assert.That(reads).IsEqualTo(2);
        }
        finally
        {
            AbbreviatedHash.AroundPackRead.Value = null;
        }
    }

    [Test]
    public async Task Expand_reruns_a_pass_whose_pack_listing_missed_a_pack()
    {
        // The pack is gone for just the pack listing, which comes right after the index listing: its index looks
        // left over and is skipped, and the index listings before and after still match. The pack listings don't.
        var (dir, types) = DensePackedRepo("short-hash-aba-listing");
        var target = types.Keys.First();
        var listings = 0;
        AbbreviatedHash.AroundPackListing.Value = packDir =>
            ++listings == 1 ? new PackAway(Directory.GetFiles(packDir, "*.idx").Single()) : null;
        try
        {
            await Assert.That(AbbreviatedHash.Expand(Path.Combine(dir, ".git"), target[..7])).Contains(target);
            await Assert.That(listings).IsEqualTo(2);
        }
        finally
        {
            AbbreviatedHash.AroundPackListing.Value = null;
        }
    }

    [Test]
    public async Task Expand_gives_up_on_a_pack_that_vanishes_every_pass()
    {
        var (dir, types) = DensePackedRepo("short-hash-aba-always");
        AbbreviatedHash.AroundPackRead.Value = idx => new PackAway(idx);
        try
        {
            await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..7]))
                .Throws<IOException>();
        }
        finally
        {
            AbbreviatedHash.AroundPackRead.Value = null;
        }
    }

    [Test]
    public async Task Expand_skips_an_index_whose_pack_is_gone()
    {
        // Git ignores an .idx left without its .pack; so does the search, rather than failing every short hash.
        var (dir, types) = DensePackedRepo("short-hash-orphan-idx");
        var pack = Directory.GetFiles(Path.Combine(dir, ".git", "objects", "pack"), "*.pack").Single();
        File.SetAttributes(pack, FileAttributes.Normal); // git writes packs read-only
        File.Delete(pack);

        await Assert.That(AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..7])).IsEmpty();
    }

    [Test]
    public async Task Expand_throws_on_a_pack_index_whose_fan_out_falls()
    {
        // A bucket read from a fan-out that falls could leave a competing match out, so the index is refused.
        var (dir, types) = DensePackedRepo("short-hash-bad-fanout");
        var idx = Directory.GetFiles(Path.Combine(dir, ".git", "objects", "pack"), "*.idx").Single();
        File.SetAttributes(idx, FileAttributes.Normal); // git writes packs read-only
        using (var f = new FileStream(idx, FileMode.Open, FileAccess.Write))
        {
            f.Position = 8; // fan-out[0]: past every later count
            f.Write([0x7F, 0xFF, 0xFF, 0xFF]);
        }

        await Assert.That(() => AbbreviatedHash.Expand(Path.Combine(dir, ".git"), types.Keys.First()[..6]))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task Unknown_ref_returns_null()
    {
        var dir = NewRepo("unknown-ref");
        Write(dir, "A.cs", Lines("class A { }"));
        Commit(dir, "base");

        await Assert.That(GitScope.Compute("no-such-branch", dir)).IsNull();
    }

    [Test]
    public async Task Outside_a_repo_returns_null()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "not-a-repo");
        Directory.CreateDirectory(dir);

        await Assert.That(GitScope.Compute("main", dir)).IsNull();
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
