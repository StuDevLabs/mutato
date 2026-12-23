using GitReader;
using GitReader.Structures;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Records;

namespace Mutato.Cli.Scope;

/// <summary>
/// <c>--since auto</c>: works out what a run's changes are counted from. On a pull request or a merge queue in GitHub
/// Actions it is the base GitHub recorded, once the checkout is seen to hold that change; on any other GitHub event
/// there is none, and the run covers unchanged code too; outside CI it is where the checkout left the default branch.
/// A job whose changes it can't tell for certain is refused: a wrong base would score the wrong code, or pass a run
/// that tested none.
/// </summary>
internal static class SinceAuto
{
    /// <summary>What <c>--since</c> takes for it. A branch or tag of this name is still reached by its full name,
    /// <c>refs/heads/auto</c>.</summary>
    public const string Keyword = "auto";

    /// <summary>Where the run is: the GitHub Actions job, if it is in one, and whether it is in another CI system.
    /// </summary>
    internal sealed record Job(GitHubActionsRun? GitHub, bool OtherCi)
    {
        /// <summary>What CI systems set. GitHub Actions sets <c>CI</c> too.</summary>
        private static readonly string[] CiVariables = ["CI", "TF_BUILD", "JENKINS_URL", "TEAMCITY_VERSION"];

        public static Job Current()
        {
            var github = GitHubActionsRun.Current();
            return new Job(github, github is null && CiVariables.Any(IsSet));

            static bool IsSet(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
                && !value.Equals("false", StringComparison.OrdinalIgnoreCase) && value != "0";
        }
    }

    /// <summary>The changes to scope the run to, or null when it covers unchanged code too, and which base was picked
    /// and why. Refuses the run (<see cref="ExitException"/>) when it can't tell.</summary>
    public static (GitScope? Scope, string Picked) Resolve(string anchorDir, Job job)
    {
        if (job.GitHub is not { } github)
        {
            return job.OtherCi
                ? throw Refused("it knows the change a job is for only in GitHub Actions. Name the branch the change "
                    + "merges into: --since origin/<branch>")
                : Compute(anchorDir, LocalBaseAsync);
        }

        var eventName = github.EventName ?? "";
        if (github.PullRequest is { } pr)
        {
            return Compute(anchorDir, checkout => PullRequestBaseAsync(checkout, pr, eventName));
        }

        if (github.MergeGroup is { } group)
        {
            return Compute(anchorDir, checkout => MergeGroupBaseAsync(checkout, group));
        }

        if (eventName.StartsWith("pull_request", StringComparison.Ordinal) || eventName == "merge_group")
        {
            throw Refused($"this job is for a {eventName} event, but the payload GITHUB_EVENT_PATH names doesn't give "
                + "its commits. Name the base instead: --since origin/<branch>");
        }

        return (null, $"{(eventName.Length > 0 ? $"the {eventName}" : "this")} event has no pull request to compare "
            + "with, so the run covers unchanged code too");
    }

    private sealed record Picked(SinceBase Base, string Why);

    private static (GitScope, string) Compute(string anchorDir, Func<Checkout, Task<Picked>> pick)
    {
        var why = "";
        var scope = GitScope.Compute(Keyword, anchorDir, async checkout =>
        {
            var picked = await pick(checkout);
            why = $"{picked.Why}: comparing with {Short(picked.Base.Commit)}";
            return picked.Base;
        });
        return (scope, why);
    }

    /// <summary>GitHub checks a pull request out as a merge of its head into its base, so that commit's first parent is
    /// exactly what the change is against, with no history needed to find it. A job that checked out the head itself
    /// needs the history back to where it left its base.</summary>
    private static async Task<Picked> PullRequestBaseAsync(Checkout checkout, PullRequestRef pr, string eventName)
    {
        var into = pr.BaseRef is { } branch ? $"pull request #{pr.Number} into {branch}" : $"pull request #{pr.Number}";
        var head = Hash.Parse(pr.HeadSha);
        if (checkout.Head.Hash.Equals(head))
        {
            return await HeadCheckoutBaseAsync(checkout, pr, into);
        }

        var parents = await GitScope.ParentHashesAsync(checkout.Repo, checkout.Head);
        if (parents.Count == 2 && parents[1].Equals(head))
        {
            return new Picked(
                new SinceBase("HEAD^1", await checkout.Repo.GetCommitAsync(parents[0]) ?? throw Refused(
                    $"{into} is checked out as its merge commit, without the commit it is compared with. Set "
                    + "fetch-depth: 2 on actions/checkout")),
                $"{into}, whose merge commit is checked out");
        }

        throw Refused($"this job is for {into}, but HEAD ({Short(checkout.Head)}) is neither its head commit "
            + $"({pr.HeadSha[..12]}) nor the merge of it. " + (eventName == "pull_request_target"
                ? "pull_request_target checks out the base branch, which has none of the pull request's changes: run "
                + "mutato on the pull_request event"
                : "Leave actions/checkout to its default ref, with fetch-depth: 2, or name the base: --since <ref>"));
    }

    /// <summary>The merge base with the branch the pull request merges into, as it is now; else with the commit GitHub
    /// recorded. A branch that holds HEAD already (a job re-run after the merge) says nothing about what the change
    /// was. On a fork's pull request <c>origin</c> may be the fork, whose branch of that name can hold part of the
    /// change, so only the recorded commit will do. It can be older than what the head has since merged, which puts the
    /// base branch's changes in scope and leaves out a line the head put back to what it was at that commit.</summary>
    private static async Task<Picked> HeadCheckoutBaseAsync(Checkout checkout, PullRequestRef pr, string into)
    {
        var merged = false;
        if (pr is { FromFork: false, BaseRef: { } branch }
            && await GitScope.BranchHeadAsync(checkout.Repo, $"origin/{branch}", remote: true) is { } tip
            && await MergeBaseAsync(tip) is { } atTip)
        {
            return new Picked(new SinceBase($"origin/{branch}", atTip),
                $"{into}, whose head commit is checked out, from where it left origin/{branch}");
        }

        if (pr.BaseSha is { } sha && await checkout.Repo.GetCommitAsync(Hash.Parse(sha)) is { } recorded
            && await MergeBaseAsync(recorded) is { } atRecorded)
        {
            return new Picked(new SinceBase(sha, atRecorded),
                $"{into}, whose head commit is checked out, from where it left the base GitHub recorded, {sha[..12]}");
        }

        throw Refused(merged
            ? $"{into} has its head commit checked out, and the branch it merges into already holds it, so there is no "
            + "change to find. Name the base: --since <ref>"
            : $"{into} has its head commit checked out, without the history back to the branch it merges into. Set "
            + "fetch-depth: 0 on actions/checkout, or drop its ref: to check out the merge commit, which needs only "
            + "fetch-depth: 2");

        async Task<Commit?> MergeBaseAsync(Commit target)
        {
            var found = await TryMergeBaseAsync(checkout, target);
            if (found is null || !found.Hash.Equals(checkout.Head.Hash))
            {
                return found;
            }

            merged = true;
            return null;
        }
    }

    private static async Task<Picked> MergeGroupBaseAsync(Checkout checkout, MergeGroupRef group)
    {
        if (!checkout.Head.Hash.Equals(Hash.Parse(group.HeadSha)))
        {
            throw Refused($"this job is for a merge queue, but HEAD ({Short(checkout.Head)}) isn't the commit it tests "
                + $"({group.HeadSha[..12]}). Leave actions/checkout to its default ref, or name the base: --since <ref>");
        }

        var recorded = await checkout.Repo.GetCommitAsync(Hash.Parse(group.BaseSha));
        var mergeBase = recorded is null ? null : await TryMergeBaseAsync(checkout, recorded);
        return mergeBase switch
        {
            null => throw Refused("the merge queue's commit is checked out without the history back to the one it "
                + "builds on. Set fetch-depth: 2 on actions/checkout, or fetch-depth: 0 for a queue that rebases"),
            _ when mergeBase.Hash.Equals(checkout.Head.Hash) => throw Refused(
                "the commit the merge queue builds on already holds the one it tests, so there is no change to find. "
                + "Name the base: --since <ref>"),
            _ => new Picked(new SinceBase(group.BaseSha, mergeBase), "a merge queue, from the commit it builds on"),
        };
    }

    private static async Task<Picked> LocalBaseAsync(Checkout checkout)
    {
        var branch = HistoryStore.DefaultBranch(checkout.Root)
            ?? throw Refused("no default branch found (origin/HEAD, main or master). Name the base: --since <ref>");
        // By kind, not by name: a local branch may be called origin/main too.
        var remote = branch.StartsWith("origin/", StringComparison.Ordinal);
        var tip = await GitScope.BranchHeadAsync(checkout.Repo, branch, remote)
            ?? throw Refused(
                $"the default branch, {branch}, isn't in this clone. Fetch it, or name the base: --since <ref>");
        var mergeBase = await GitScope.FindMergeBaseAsync(checkout.Repo, tip, checkout.Head)
            ?? throw Refused($"no common ancestor with {branch}. Name the base: --since <ref>");
        return new Picked(new SinceBase(branch, mergeBase),
            $"not in GitHub Actions, so what changed since this checkout left {branch}");
    }

    /// <summary>The merge base with HEAD, or null when there is none in the history this clone holds.</summary>
    private static async Task<Commit?> TryMergeBaseAsync(Checkout checkout, Commit target)
    {
        try
        {
            return await GitScope.FindMergeBaseAsync(checkout.Repo, target, checkout.Head);
        }
        catch (InvalidDataException) when (GitDirs.GitDirOf(checkout.Root) is { } gitDir && GitScope.IsShallow(gitDir))
        {
            return null;
        }
    }

    private static string Short(Commit commit) => commit.Hash.ToString()[..12];

    private static ExitException Refused(string why) => ExitException.Refused($"--since {Keyword}: {why}.");
}
