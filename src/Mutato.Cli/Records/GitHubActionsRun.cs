namespace Mutato.Cli.Records;

/// <summary>
/// The GitHub Actions job a run is in, from the variables the runner sets. Null outside Actions. The job summary file
/// is set for every step; the runtime token that lets a process upload an artifact reaches a <c>run:</c> step only when
/// the workflow exports it (the docs' <c>actions/github-script</c> step).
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
    bool UploadOff = false)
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
            UploadOff: EnvKnobs.NoArtifactUpload.Value is { Length: > 0 });

        static string? Var(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    }

    /// <summary>Whether the run writes a section to the job summary.</summary>
    public bool WritesSummary => !SummaryOff && StepSummary is not null;

    /// <summary>Whether the workflow handed this step what an artifact upload needs.</summary>
    public bool CanUpload => !UploadOff && RuntimeToken is not null && ResultsUrl is not null;

    /// <summary>The page of an artifact this run uploaded.</summary>
    public string? ArtifactUrl(string artifactId) =>
        ServerUrl is null || Repository is null || RunId is null
            ? null
            : $"{ServerUrl.TrimEnd('/')}/{Repository}/actions/runs/{RunId}/artifacts/{artifactId}";

    /// <summary>A link to a line of a file in the commit the job checked out, or null for a file outside the
    /// workspace.</summary>
    public string? SourceUrl(string file, int line)
    {
        if (ServerUrl is null || Repository is null || Sha is null || Workspace is null)
        {
            return null;
        }

        var relative = Path.GetRelativePath(Workspace, file);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
        {
            return null;
        }

        var path = string.Join('/', relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Select(Uri.EscapeDataString));
        return $"{ServerUrl.TrimEnd('/')}/{Repository}/blob/{Sha}/{path}#L{line}";
    }
}
