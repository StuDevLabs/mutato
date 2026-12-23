using Mutato.Cli;
using static Cli.Tests.GitScopeTests;

namespace Cli.Tests;

/// <summary>
/// <c>--since auto</c> against real repositories, checked out with the fetches <c>actions/checkout</c> makes and the
/// parts of GitHub's event payloads it reads. Each origin has a <c>main</c> that moved on (<c>Main2.cs</c>) after the
/// pull request's branch left it, so a scope holding that file counted from the wrong commit.
/// </summary>
public class SinceAutoTests
{
    /// <summary>The commits of a pull request, and the repository it is in.</summary>
    private sealed record Origin(string Dir, string ForkPoint, string Main, string Head, string Merge);

    private static string Sha(string dir, string rev = "HEAD") => GitOut(dir, "rev-parse", rev);

    private static string Add(string dir, string file)
    {
        Write(dir, file, Lines($"class {Path.GetFileNameWithoutExtension(file)} {{ }}"));
        Commit(dir, file);
        return Sha(dir);
    }

    private static Origin NewOrigin(string name)
    {
        var dir = NewRepo($"since-auto-{name}-origin");
        Git(dir, "config", "uploadpack.allowAnySHA1InWant", "true"); // as GitHub's own fetches are
        Add(dir, "Old.cs");
        var forkPoint = Add(dir, "Main1.cs");
        Git(dir, "checkout", "-b", "feature");
        Add(dir, "Feature1.cs");
        var head = Add(dir, "Feature2.cs");
        Git(dir, "checkout", "main");
        var main = Add(dir, "Main2.cs");
        return new Origin(dir, forkPoint, main, head, MergeOf(dir, main, head));
    }

    /// <summary>The merge GitHub makes of a pull request, on no branch.</summary>
    private static string MergeOf(string dir, string @base, string head)
    {
        Git(dir, "checkout", "--detach", @base);
        Git(dir, "merge", "--no-ff", "-m", "merge", head);
        var merge = Sha(dir);
        Git(dir, "checkout", "main");
        return merge;
    }

    /// <summary>What actions/checkout leaves: one commit fetched to a depth, or with 0 every branch, whole, as well.
    /// </summary>
    private static string CheckOut(Origin origin, string commit, int depth, string? from = null, string leg = "")
    {
        var dir = NewRepo(Path.GetFileName(origin.Dir) + "-job" + leg);
        Git(dir, "remote", "add", "origin", new Uri(from ?? origin.Dir).AbsoluteUri);
        if (depth == 0)
        {
            Git(
                dir,
                "fetch",
                "--no-tags",
                "origin",
                "+refs/heads/*:refs/remotes/origin/*",
                $"+{commit}:refs/remotes/pull/7/merge");
        }
        else
        {
            Git(dir, "fetch", "--no-tags", $"--depth={depth}", "origin", $"+{commit}:refs/remotes/pull/7/merge");
        }
        Git(dir, "checkout", "--detach", commit);
        return dir;
    }

    private static string Payload(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "cli-tests", $"event-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    private static SinceAuto.Job Event(string name, string json)
    {
        var path = Payload(json);
        return new SinceAuto.Job(
            new GitHubActionsRun(null, null, null, null, null, null, null, null, EventName: name,
                PullRequest: GitHubActionsRun.PullRequestOf(path), MergeGroup: GitHubActionsRun.MergeGroupOf(path)),
            OtherCi: false);
    }

    private static SinceAuto.Job PullRequest(string head, string baseSha, string name = "pull_request",
        string baseRef = "main", string headRepo = "acme/calc") => Event(name, $$"""
        {"pull_request":{"number":7,
          "head":{"sha":"{{head}}","repo":{"full_name":"{{headRepo}}"} },
          "base":{"sha":"{{baseSha}}","ref":"{{baseRef}}","repo":{"full_name":"acme/calc"} } } }
        """);

    private static SinceAuto.Job MergeGroup(string head, string baseSha) => Event("merge_group",
        $$"""{"merge_group":{"head_sha":"{{head}}","base_sha":"{{baseSha}}","head_ref":"refs/heads/gh-readonly-queue/main/pr-7"} }""");

    private static async Task Scoped((GitScope? Scope, string Picked) result, string baseSha, params string[] files)
    {
        await Assert.That(result.Scope).IsNotNull();
        await Assert.That(result.Scope!.BaseSha).IsEqualTo(baseSha);
        await Assert.That(result.Scope.ChangedFiles.Select(f => Path.GetFileName(f)!)).IsEquivalentTo(files);
        await Assert.That(result.Picked).Contains(baseSha[..12]);
    }

    private static async Task Refused(string dir, SinceAuto.Job job, params string[] says)
    {
        var stop = await Assert.That(() => SinceAuto.Resolve(dir, job)).Throws<ExitException>();
        await Assert.That(stop!.ExitCode).IsEqualTo(1);
        await Assert.That(stop.Message).StartsWith("--since auto: ");
        foreach (var part in says)
        {
            await Assert.That(stop.Message).Contains(part);
        }
    }

    // ---- the merge commit GitHub checks out ---------------------------------------

    [Test]
    [Arguments("pull_request")]
    [Arguments("pull_request_target")] // when the job checks out refs/pull/<n>/merge itself
    [Arguments("pull_request_review")]
    public async Task A_merge_commit_two_deep_is_compared_with_its_first_parent(string eventName)
    {
        var origin = NewOrigin("merge-" + eventName);
        var dir = CheckOut(origin, origin.Merge, depth: 2);

        // The recorded base is stale, as GitHub's can be: the merge commit knows better.
        var result = SinceAuto.Resolve(dir, PullRequest(origin.Head, origin.ForkPoint, eventName));

        await Scoped(result, origin.Main, "Feature1.cs", "Feature2.cs");
        await Assert.That(result.Scope!.SinceRef).IsEqualTo("HEAD^1");
        await Assert.That(result.Picked).Contains("pull request #7 into main");
        await Assert.That(GitScope.Compute("HEAD^1", dir).BaseSha).IsEqualTo(origin.Main);
    }

    [Test]
    public async Task A_forks_pull_request_whose_base_moved_on_is_compared_with_the_merges_first_parent()
    {
        var origin = NewOrigin("fork-merge");
        var dir = CheckOut(origin, origin.Merge, depth: 2);

        await Scoped(SinceAuto.Resolve(dir, PullRequest(origin.Head, origin.ForkPoint, headRepo: "someone/calc")),
            origin.Main, "Feature1.cs", "Feature2.cs");
    }

    [Test]
    public async Task A_stacked_pull_request_covers_only_its_own_layer()
    {
        var origin = NewOrigin("stacked");
        Git(origin.Dir, "checkout", "-b", "layer2", "feature");
        var head = Add(origin.Dir, "Layer2.cs");
        var merge = MergeOf(origin.Dir, origin.Head, head);
        var dir = CheckOut(origin, merge, depth: 2);

        await Scoped(
            SinceAuto.Resolve(dir, PullRequest(head, origin.Head, baseRef: "feature")),
            origin.Head,
            "Layer2.cs");
    }

    [Test]
    public async Task A_merge_commit_fetched_alone_is_refused_naming_the_depth()
    {
        var origin = NewOrigin("merge-depth-1");
        var dir = CheckOut(origin, origin.Merge, depth: 1);

        await Refused(dir, PullRequest(origin.Head, origin.Main), "fetch-depth: 2");
    }

    [Test]
    public async Task Edits_a_job_makes_to_the_checkout_are_in_scope()
    {
        var origin = NewOrigin("merge-edited");
        var dir = CheckOut(origin, origin.Merge, depth: 2);
        Write(dir, "Old.cs", Lines("class Old { int X; }"));

        await Scoped(SinceAuto.Resolve(dir, PullRequest(origin.Head, origin.Main)), origin.Main,
            "Feature1.cs", "Feature2.cs", "Old.cs");
    }

    // ---- the head commit checked out instead --------------------------------------

    [Test]
    public async Task A_head_checkout_is_compared_with_where_it_left_the_base_branch()
    {
        var origin = NewOrigin("head");
        var dir = CheckOut(origin, origin.Head, depth: 0);

        var result = SinceAuto.Resolve(dir, PullRequest(origin.Head, origin.Main));

        await Scoped(result, origin.ForkPoint, "Feature1.cs", "Feature2.cs");
        await Assert.That(result.Scope!.SinceRef).IsEqualTo("origin/main");
    }

    [Test]
    public async Task A_head_that_took_in_the_base_branch_is_not_charged_with_its_changes()
    {
        // The recorded base is older than the merge from main, so counting from it would bring Main2.cs in.
        var origin = NewOrigin("head-took-main");
        Git(origin.Dir, "checkout", "feature");
        Git(origin.Dir, "merge", "--no-ff", "-m", "take main in", "main");
        var head = Sha(origin.Dir);
        var dir = CheckOut(origin, head, depth: 0);

        await Scoped(SinceAuto.Resolve(dir, PullRequest(head, origin.ForkPoint)), origin.Main,
            "Feature1.cs", "Feature2.cs");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task A_shallow_head_checkout_is_refused_naming_the_depth(int depth)
    {
        var origin = NewOrigin($"head-shallow-{depth}");
        var dir = CheckOut(origin, origin.Head, depth);

        await Refused(dir, PullRequest(origin.Head, origin.Main), "without the history back", "Drop ref:",
            "fetch-depth: 2");

        // With the base branch there but cut short too, the walk to the merge base is what fails.
        Git(dir, "fetch", "--no-tags", "--depth=1", "origin", "main:refs/remotes/origin/main");
        await Refused(dir, PullRequest(origin.Head, origin.Main), "without the history back", "Drop ref:",
            "fetch-depth: 2");
    }

    [Test]
    public async Task A_head_checkout_run_again_after_the_merge_is_refused()
    {
        // origin/main holds the whole change now, and an empty scope would pass with nothing tested.
        var origin = NewOrigin("head-merged");
        Git(origin.Dir, "merge", "--no-ff", "-m", "merged", "feature");
        var dir = CheckOut(origin, origin.Head, depth: 0);

        await Refused(dir, PullRequest(origin.Head, origin.Main), "origin/main already holds it", "Drop ref:",
            "fetch-depth: 2");
    }

    [Test]
    public async Task A_forks_head_checkout_is_refused_whatever_its_base_branch_says()
    {
        // origin is the fork here, and its main took in half of the change.
        var origin = NewOrigin("fork-head");
        var fork = NewRepo("since-auto-fork-head-fork");
        Git(fork, "fetch", new Uri(origin.Dir).AbsoluteUri, "feature:feature");
        Git(fork, "checkout", "-B", "main", "feature~1");
        var dir = CheckOut(origin, origin.Head, depth: 0, from: fork);

        await Refused(dir, PullRequest(origin.Head, origin.ForkPoint, headRepo: "someone/calc"), "from a fork",
            "Drop ref:", "fetch-depth: 2");
    }

    [Test]
    public async Task A_head_checkout_without_the_base_branch_is_refused_though_the_recorded_base_is_there()
    {
        var origin = NewOrigin("head-no-branch");
        var dir = CheckOut(origin, origin.Head, depth: 0);
        Git(dir, "update-ref", "-d", "refs/remotes/origin/main");
        File.Delete(Path.Combine(dir, ".git", "FETCH_HEAD")); // the last fetch's record of the branch counts too

        await Refused(dir, PullRequest(origin.Head, origin.ForkPoint), "without the history back", "Drop ref:");
    }

    [Test]
    public async Task A_head_checkout_on_pull_request_target_is_not_told_to_check_out_the_base_branch()
    {
        var origin = NewOrigin("target-head-shallow");
        var dir = CheckOut(origin, origin.Head, depth: 1);

        await Refused(dir, PullRequest(origin.Head, origin.Main, "pull_request_target"), "on the pull_request event");
    }

    // ---- neither -------------------------------------------------------------------

    [Test]
    public async Task Pull_request_target_with_its_default_checkout_is_refused()
    {
        var origin = NewOrigin("target");
        foreach (var depth in (int[])[1, 2, 0])
        {
            var dir = CheckOut(origin, origin.Main, depth, leg: $"-{depth}");

            await Refused(dir, PullRequest(origin.Head, origin.Main, "pull_request_target"),
                "pull_request_target checks out the base branch", "pull_request event");
        }
    }

    [Test]
    public async Task A_checkout_newer_than_the_event_is_refused()
    {
        var origin = NewOrigin("newer");
        Git(origin.Dir, "checkout", "feature");
        var newer = Add(origin.Dir, "Feature3.cs");
        var merge = MergeOf(origin.Dir, origin.Main, newer);
        var dir = CheckOut(origin, merge, depth: 2);

        await Refused(dir, PullRequest(origin.Head, origin.Main), "neither its head commit", origin.Head[..12]);
    }

    [Test]
    [Arguments("pull_request", "{not json")]
    [Arguments("pull_request", """{"pull_request":{"number":7,"head":{"sha":"$(touch pwned)"} } }""")]
    [Arguments("pull_request_target", "{}")]
    [Arguments("merge_group", """{"merge_group":{"head_sha":"main","base_sha":"main"} }""")]
    public async Task A_pull_request_event_without_readable_commits_is_refused(string eventName, string payload)
    {
        await Refused(Path.GetTempPath(), Event(eventName, payload), eventName, "--since origin/<branch>");
    }

    // ---- merge queue ---------------------------------------------------------------

    [Test]
    public async Task A_merge_group_two_deep_is_compared_with_the_commit_it_builds_on()
    {
        var origin = NewOrigin("queue");
        var dir = CheckOut(origin, origin.Merge, depth: 2);

        var result = SinceAuto.Resolve(dir, MergeGroup(origin.Merge, origin.Main));

        await Scoped(result, origin.Main, "Feature1.cs", "Feature2.cs");
        await Assert.That(result.Picked).Contains("merge queue");
    }

    [Test]
    public async Task A_merge_group_that_rebased_needs_the_history_back_to_its_base()
    {
        var origin = NewOrigin("queue-rebased");
        Add(origin.Dir, "Rebased1.cs");
        var head = Add(origin.Dir, "Rebased2.cs");

        await Scoped(SinceAuto.Resolve(CheckOut(origin, head, depth: 0), MergeGroup(head, origin.Main)), origin.Main,
            "Rebased1.cs", "Rebased2.cs");
        await Refused(CheckOut(origin, head, depth: 2, leg: "-shallow"), MergeGroup(head, origin.Main),
            "without the history back to the one it builds on", "fetch-depth: 0");
    }

    [Test]
    public async Task A_merge_group_job_on_another_commit_is_refused()
    {
        var origin = NewOrigin("queue-other");

        await Refused(CheckOut(origin, origin.Main, depth: 0), MergeGroup(origin.Merge, origin.Main), "merge queue");
    }

    // ---- no pull request -----------------------------------------------------------

    [Test]
    [Arguments("push")]
    [Arguments("schedule")]
    [Arguments("workflow_dispatch")]
    public async Task An_event_with_no_pull_request_covers_unchanged_code_too(string eventName)
    {
        var (scope, picked) = SinceAuto.Resolve(Path.GetTempPath(), Event(eventName, """{"ref":"refs/heads/main"}"""));

        await Assert.That(scope).IsNull();
        await Assert.That(picked).Contains(eventName).And.Contains("unchanged code too");
    }

    [Test]
    public async Task Outside_ci_the_changes_are_counted_from_the_default_branch()
    {
        var local = new SinceAuto.Job(null, OtherCi: false);
        var origin = NewOrigin("local");
        Git(origin.Dir, "checkout", "feature");
        Write(origin.Dir, "Unsaved.cs", Lines("class Unsaved { }"));

        var result = SinceAuto.Resolve(origin.Dir, local);

        await Scoped(result, origin.ForkPoint, "Feature1.cs", "Feature2.cs", "Unsaved.cs");
        await Assert.That(result.Scope!.SinceRef).IsEqualTo("main");

        Git(origin.Dir, "branch", "-m", "main", "trunk");
        await Refused(origin.Dir, local, "no default branch");
    }

    [Test]
    public async Task Outside_ci_a_local_branch_named_like_the_remote_one_is_not_taken_for_it()
    {
        var origin = NewOrigin("local-lookalike");
        Git(origin.Dir, "update-ref", "refs/remotes/origin/main", "main");
        Git(origin.Dir, "checkout", "feature");
        Git(origin.Dir, "update-ref", "refs/heads/origin/main", "feature");

        await Scoped(SinceAuto.Resolve(origin.Dir, new SinceAuto.Job(null, OtherCi: false)), origin.ForkPoint,
            "Feature1.cs", "Feature2.cs");
    }

    [Test]
    public async Task Another_ci_system_is_refused()
    {
        // On its default branch, the local rule would find no change there and pass with nothing tested.
        await Refused(Path.GetTempPath(), new SinceAuto.Job(null, OtherCi: true), "only in GitHub Actions");
    }

    // ---- the payload ----------------------------------------------------------------

    [Test]
    public async Task Only_commit_hashes_and_branch_names_are_taken_from_the_payload()
    {
        var sha = new string('A', 40);

        PullRequestRef? Read(string head, string baseRef) => GitHubActionsRun.PullRequestOf(Payload(
            $$"""{"pull_request":{"number":7,"head":{"sha":"{{head}}"},"base":{"ref":"{{baseRef}}"} } }"""));

        await Assert.That(Read(sha, "release/1.0")).IsEqualTo(
            new PullRequestRef(7, sha.ToLowerInvariant(), false, "release/1.0"));
        await Assert.That(Read("main", "main")).IsNull();
        await Assert.That(Read(sha, "main\\n::set-env")!.BaseRef).IsNull();
        // No colon here, which is refused on its own.
        await Assert.That(Read(sha, "main\\nother")!.BaseRef).IsNull();
        await Assert.That(Read(sha, new string('b', 300))!.BaseRef).IsNull();
    }

    [Test]
    public async Task A_payload_past_the_size_github_sends_is_not_read()
    {
        var path = Payload(
            $$"""{"merge_group":{"head_sha":"{{new string('a', 40)}}","base_sha":"{{new string('b', 40)}}"} }""");
        await Assert.That(GitHubActionsRun.MergeGroupOf(path)).IsNotNull();

        // Trailing spaces keep it valid JSON, so only its size turns it away.
        await using (var file = new FileStream(path, FileMode.Append))
        {
            await file.WriteAsync(Enumerable.Repeat((byte)' ', 33 * 1024 * 1024).ToArray());
        }

        await Assert.That(GitHubActionsRun.MergeGroupOf(path)).IsNull();
        File.Delete(path);
    }
}
