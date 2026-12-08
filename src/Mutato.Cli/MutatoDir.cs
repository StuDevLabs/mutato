namespace Mutato.Cli;

/// <summary>
/// The `.mutato/` directory convention (#224): one folder next to the solution holding the
/// committed config (`config.json`), a `.gitignore`, and the regenerated-per-run report
/// output (`reports/`). Two parties create it, with different git intent:
///   · `mutato init` — the committable shape: config.json + a .gitignore that hides only
///     reports/, so config and .gitignore itself get checked in;
///   · a bare run in a repo that never ran init — the report has to land somewhere, so the
///     directory is created with a SELF-HIDING .gitignore (`*`) and git never sees it.
///     Init later upgrades exactly that variant to the committable one.
/// </summary>
internal static class MutatoDir
{
    public const string Name = ".mutato";
    public const string ConfigFileName = "config.json";
    public const string ReportsDirName = "reports";
    public const string DefaultHtmlReportName = "mutation-report.html";

    public static string ConfigPath(string baseDir) => Path.Combine(baseDir, Name, ConfigFileName);

    /// <summary>Default HTML report path, relative to the working directory — for help
    /// text and messages.</summary>
    public static string DefaultHtmlReportRelative => $"{Name}/{ReportsDirName}/{DefaultHtmlReportName}";

    public const string SelfHidingGitIgnore =
        """
        # Created by a mutato run for its report output. `mutato init` replaces this with
        # the committable shape (config.json + a .gitignore that hides only reports/).
        *

        """;

    /// <summary>Every self-hiding .gitignore an earlier mutato wrote, byte for byte. Init
    /// upgrades exactly these: a changed literal must not strand the repos that still carry
    /// the old one (their `*` would keep the new config out of git forever).</summary>
    public static readonly IReadOnlyList<string> PreviousSelfHidingGitIgnores =
    [
        """
        # Created by a mutato run for its report output. `mutato init` replaces this with
        # the committable shape (config.toml + a .gitignore that hides only reports/).
        *

        """,
    ];

    /// <summary>True for a .gitignore a bare run wrote — the current text or any earlier
    /// one — and false for anything a user has edited.</summary>
    public static bool IsGeneratedSelfHiding(string content) =>
        content == SelfHidingGitIgnore || PreviousSelfHidingGitIgnores.Contains(content);

    public const string CommittableGitIgnore =
        """
        # mutato reports and detached runs are regenerated every run — keep them out of the repo.
        /reports/
        /runs/

        """;

    /// <summary>The <c>.gitignore</c> a detached run writes in <c>.mutato/runs/</c> (#641): it hides the folder itself,
    /// so a committed <c>.mutato/.gitignore</c> from before runs existed still keeps them out of git.</summary>
    public const string SelfHidingRunsGitIgnore =
        """
        # Detached mutato runs (status, log, reports): regenerated, never committed.
        *

        """;

    /// <summary>The default HTML report path under <paramref name="cwd"/>. Pure — nothing is
    /// created until the report is actually written (<see cref="EnsureCreated"/>).</summary>
    public static string DefaultHtmlReportPath(string cwd) =>
        Path.Combine(cwd, Name, ReportsDirName, DefaultHtmlReportName);

    /// <summary>Create `.mutato/` for a report write. When the directory doesn't exist yet (bare
    /// run, never init'ed) it gets the self-hiding .gitignore; an existing directory is left
    /// exactly as the user keeps it.</summary>
    public static void EnsureCreated(string cwd)
    {
        var dir = Path.Combine(cwd, Name);
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".gitignore"), SelfHidingGitIgnore);
        }
    }
}
