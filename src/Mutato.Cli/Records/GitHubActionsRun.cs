using System.Text.Json;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Records;

/// <summary>The pull request a job runs for, and the commit at its head: on a <c>pull_request</c> event the job checks
/// out a merge commit that is neither. <paramref name="FromFork"/>: its head is in another repository (or in one since
/// deleted). <paramref name="BaseRef"/>: the branch it merges into.</summary>
internal sealed record PullRequestRef(int Number, string HeadSha, bool FromFork = false, string? BaseRef = null);

/// <summary>The commit a merge queue is testing and the one it builds on, from a <c>merge_group</c> event.</summary>
internal sealed record MergeGroupRef(string HeadSha, string BaseSha);

/// <summary>
/// The GitHub Actions job a run is in, from the variables the runner sets. Null outside Actions. The job summary file
/// is set for every step; the runtime token that lets a process upload an artifact reaches a <c>run:</c> step only when
/// the workflow exports it (the docs' <c>actions/github-script</c> step), and the workflow's own token only when the
/// step's <c>env</c> names it.
/// </summary>
internal sealed record GitHubActionsRun(
    string? StepSummary,
    string? RuntimeToken,
    string? ResultsUrl,
    string? ServerUrl,
    string? Repository,
    string? RunId,
    string? Sha,
    string? Workspace,
    bool SummaryOff = false,
    bool UploadOff = false,
    string? Token = null,
    string? ApiUrl = null,
    PullRequestRef? PullRequest = null,
    bool PullRequestOff = false,
    bool Annotates = false,
    string? EventName = null,
    MergeGroupRef? MergeGroup = null)
{
    /// <summary>GitHub sends no webhook payload over 25 MB.</summary>
    private const long MaxPayloadBytes = 32 * 1024 * 1024;

    public static GitHubActionsRun? Current()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            return null;
        }

        return new GitHubActionsRun(
            StepSummary: Var("GITHUB_STEP_SUMMARY"),
            RuntimeToken: Var("ACTIONS_RUNTIME_TOKEN"),
            ResultsUrl: Var("ACTIONS_RESULTS_URL"),
            ServerUrl: Var("GITHUB_SERVER_URL"),
            Repository: Var("GITHUB_REPOSITORY"),
            RunId: Var("GITHUB_RUN_ID"),
            Sha: Var("GITHUB_SHA"),
            Workspace: Var("GITHUB_WORKSPACE"),
            SummaryOff: EnvKnobs.NoGitHubSummary.Value is { Length: > 0 },
            UploadOff: EnvKnobs.NoArtifactUpload.Value is { Length: > 0 },
            Token: Var("GITHUB_TOKEN") ?? Var("GH_TOKEN"),
            ApiUrl: Var("GITHUB_API_URL"),
            PullRequest: Var("GITHUB_EVENT_PATH") is { } eventPath ? PullRequestOf(eventPath) : null,
            PullRequestOff: EnvKnobs.NoPullRequestArtifacts.Value is { Length: > 0 },
            Annotates: EnvKnobs.GitHubAnnotations.Value == "1",
            EventName: Var("GITHUB_EVENT_NAME"),
            MergeGroup: Var("GITHUB_EVENT_PATH") is { } groupPath ? MergeGroupOf(groupPath) : null);

        static string? Var(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    }

    /// <summary>Whether the run writes a section to the job summary.</summary>
    public bool WritesSummary => !SummaryOff && StepSummary is not null;

    /// <summary>Whether the workflow handed this step what an artifact upload needs.</summary>
    public bool CanUpload => !UploadOff && RuntimeToken is not null && ResultsUrl is not null;

    /// <summary>Whether the job is on a pull request from a fork, where mutato never publishes: GitHub gives such a run a
    /// read-only token by default, and code from the fork runs in the same job. Only <c>pull_request_target</c> runs
    /// with the base repository's token.</summary>
    public bool ForkPullRequest => PullRequest is { FromFork: true } && EventName != "pull_request_target";

    /// <summary>Whether the run publishes its reports to the pull request's Artifacts tab.</summary>
    public bool PublishesToPullRequest =>
        !PullRequestOff && PullRequest is not null && !ForkPullRequest && Token is not null && ApiUrl is not null
        && Repository is not null;

    /// <summary>Whether the job is on a pull request whose Artifacts tab the workflow hasn't let the run publish to,
    /// and could.</summary>
    public bool CouldPublishToPullRequest =>
        !PullRequestOff && PullRequest is not null && !ForkPullRequest && !PublishesToPullRequest;

    public string? PullRequestUrl => ServerUrl is null || Repository is null || PullRequest is null
        ? null
        : $"{ServerUrl.TrimEnd('/')}/{Repository}/pull/{PullRequest.Number}";

    public string? RunUrl => ServerUrl is null || Repository is null || RunId is null
        ? null
        : $"{ServerUrl.TrimEnd('/')}/{Repository}/actions/runs/{RunId}";

    /// <summary>The pull request in the payload of the event that started the workflow, or null for an event that
    /// has none (a push, a schedule) or a payload that can't be read.</summary>
    internal static PullRequestRef? PullRequestOf(string eventPath) =>
        FromPayload(eventPath, "pull_request", pr =>
            pr.TryGetProperty("number", out var number) && number.TryGetInt32(out var n) && n > 0
            && pr.TryGetProperty("head", out var head) && CommitOf(head, "sha") is { } headSha
                ? new PullRequestRef(n, headSha, FromFork(head, pr),
                    pr.TryGetProperty("base", out var @base) ? BranchOf(@base, "ref") : null)
                : null);

    /// <summary>The merge group in the payload of a <c>merge_group</c> event, or null as for
    /// <see cref="PullRequestOf"/>.</summary>
    internal static MergeGroupRef? MergeGroupOf(string eventPath) =>
        FromPayload(eventPath, "merge_group", group =>
            CommitOf(group, "head_sha") is { } head && CommitOf(group, "base_sha") is { } @base
                ? new MergeGroupRef(head, @base)
                : null);

    private static T? FromPayload<T>(string eventPath, string property, Func<JsonElement, T?> read) where T : class
    {
        try
        {
            using var stream = File.OpenRead(eventPath);
            if (stream.Length > MaxPayloadBytes)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object
                ? read(value)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A full commit hash, in lower case, or null for anything else.</summary>
    private static string? CommitOf(JsonElement parent, string name) =>
        Text(parent, name) is { Length: 40 } sha && sha.All(char.IsAsciiHexDigit) ? sha.ToLowerInvariant() : null;

    /// <summary>A branch name, or null for text git wouldn't take as one: it is printed.</summary>
    private static string? BranchOf(JsonElement parent, string name) =>
        Text(parent, name) is { Length: > 0 and <= 255 } branch
        && !branch.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "~^:?*[\\".Contains(c))
            ? branch
            : null;

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Whether the pull request's head is in another repository than its base: by name, since a branch in a
    /// repository that is itself a fork has <c>fork</c> set too. A head repository that is gone (null) was a fork that
    /// has since been deleted.</summary>
    static bool FromFork(JsonElement head, JsonElement pr)
    {
        if (!pr.TryGetProperty("base", out var @base) || @base.ValueKind != JsonValueKind.Object
            || !@base.TryGetProperty("repo", out var baseRepo) || FullName(baseRepo) is not { } baseName)
        {
            return false;
        }

        return !head.TryGetProperty("repo", out var headRepo) || FullName(headRepo) is not { } headName
            || !string.Equals(headName, baseName, StringComparison.OrdinalIgnoreCase);

        static string? FullName(JsonElement repo) =>
            repo.ValueKind == JsonValueKind.Object && repo.TryGetProperty("full_name", out var name)
                && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
    }

    /// <summary>The page of an artifact this run uploaded.</summary>
    public string? ArtifactUrl(string artifactId) => RunUrl is { } run ? $"{run}/artifacts/{artifactId}" : null;

    /// <summary>A link to a line of a file in the commit the job checked out, or null for a file outside the
    /// workspace.</summary>
    public string? SourceUrl(string file, int line) =>
        ServerUrl is null || Repository is null || Sha is null || RepoPath(file) is not { } path
            ? null
            : $"{ServerUrl.TrimEnd('/')}/{Repository}/blob/{Sha}/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}#L{line}";

    /// <summary>A file's path in the repository the job checked out, with forward slashes, or null for a file outside
    /// the workspace.</summary>
    public string? RepoPath(string file)
    {
        if (Workspace is null)
        {
            return null;
        }

        // A self-hosted runner's work folder can be a symlink. The run's own paths are resolved ones, but a source
        // given by absolute path keeps its spelling. The file's own name stays: a linked file is in the repository
        // under it.
        var folder = PathCanon.Full(Path.GetDirectoryName(file) ?? file);
        var relative = Path.GetRelativePath(PathCanon.Full(Workspace), Path.Combine(folder, Path.GetFileName(file)));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
        {
            return null;
        }

        return string.Join('/', relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
