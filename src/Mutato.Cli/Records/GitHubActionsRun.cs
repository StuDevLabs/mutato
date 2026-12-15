using System.Text.Json;

namespace Mutato.Cli.Records;

/// <summary>The pull request a job runs for, and the commit at its head: on a <c>pull_request</c> event the job checks
/// out a merge commit that is neither.</summary>
internal sealed record PullRequestRef(int Number, string HeadSha);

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
    bool AnnotationsOff = false)
{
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
            AnnotationsOff: EnvKnobs.NoGitHubAnnotations.Value is { Length: > 0 });

        static string? Var(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    }

    /// <summary>Whether the run writes a section to the job summary.</summary>
    public bool WritesSummary => !SummaryOff && StepSummary is not null;

    /// <summary>Whether the workflow handed this step what an artifact upload needs.</summary>
    public bool CanUpload => !UploadOff && RuntimeToken is not null && ResultsUrl is not null;

    /// <summary>Whether the run publishes its reports to the pull request's Artifacts tab.</summary>
    public bool PublishesToPullRequest =>
        !PullRequestOff && PullRequest is not null && Token is not null && ApiUrl is not null && Repository is not null;

    /// <summary>Whether the job is on a pull request whose Artifacts tab the workflow hasn't let the run publish to.
    /// </summary>
    public bool CouldPublishToPullRequest => !PullRequestOff && PullRequest is not null && !PublishesToPullRequest;

    public string? PullRequestUrl => ServerUrl is null || Repository is null || PullRequest is null
        ? null
        : $"{ServerUrl.TrimEnd('/')}/{Repository}/pull/{PullRequest.Number}";

    public string? RunUrl => ServerUrl is null || Repository is null || RunId is null
        ? null
        : $"{ServerUrl.TrimEnd('/')}/{Repository}/actions/runs/{RunId}";

    /// <summary>The pull request in the payload of the event that started the workflow, or null for an event that
    /// has none (a push, a schedule) or a payload that can't be read.</summary>
    internal static PullRequestRef? PullRequestOf(string eventPath)
    {
        try
        {
            using var stream = File.OpenRead(eventPath);
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("pull_request", out var pr)
                && pr.ValueKind == JsonValueKind.Object
                && pr.TryGetProperty("number", out var number) && number.TryGetInt32(out var n) && n > 0
                && pr.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object
                && head.TryGetProperty("sha", out var sha) && sha.GetString() is { Length: > 0 } headSha
                ? new PullRequestRef(n, headSha)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        {
            return null;
        }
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

        var relative = Path.GetRelativePath(Workspace, file);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
        {
            return null;
        }

        return string.Join('/', relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
