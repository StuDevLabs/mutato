using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mutato.Cli.Records;

/// <summary>Where a run publishes its report on a Stryker dashboard, as the flags and the config set it: each unset
/// part is filled in when the report is published (<see cref="StrykerDashboard.Locate"/>).</summary>
/// <param name="Url">The dashboard's base URL; null for Stryker's own.</param>
/// <param name="Project">The project's name on the dashboard (Stryker's <c>project-info.name</c>).</param>
/// <param name="Version">The version the report is for (Stryker's <c>project-info.version</c>): a branch or a tag.
/// </param>
/// <param name="Module">The report's module within the project (Stryker's <c>project-info.module</c>).</param>
internal sealed record DashboardOptions(string? Url, string? Project, string? Version, string? Module);

/// <summary>A report's place on a dashboard.</summary>
internal sealed record DashboardPlace(string BaseUrl, string Project, string Version, string? Module)
{
    /// <summary>Where the report is sent.</summary>
    public string ApiUrl => $"{BaseUrl}/api/reports/{Path(Project)}/{Path(Version)}"
        + (Module is null ? "" : $"?module={Uri.EscapeDataString(Module)}");

    /// <summary>The report's page, opened at the module when there is one.</summary>
    public string PageUrl => $"{BaseUrl}/reports/{Path(Project)}/{Path(Version)}"
        + (Module is null ? "" : $"#mutant/{Uri.EscapeDataString(Module)}");

    // A project name and a branch keep their slashes: the dashboard reads them as segments.
    private static string Path(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
}

/// <summary>What publishing to the dashboard came to: the report's page, or why there is none.</summary>
internal sealed record DashboardResult(string? Url, string? Failure);

/// <summary>
/// Publishes a run's Stryker-schema report to a Stryker dashboard, as Stryker's dashboard reporter does: one PUT of the
/// report with the project's API key. Best effort: a failure is reported, and the run's exit code never depends on it.
/// </summary>
internal sealed class StrykerDashboard(HttpMessageHandler handler, TimeProvider time) : IDisposable
{
    public const string DefaultUrl = "https://dashboard.stryker-mutator.io";

    /// <summary>The variable that holds the project's API key, as Stryker reads it. A key is never taken from a flag
    /// or the config, which end up in logs and in the repository.</summary>
    public const string ApiKeyVariable = "STRYKER_DASHBOARD_API_KEY";

    private readonly HttpClient http = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };

    public void Dispose() => http.Dispose();

    /// <summary>The report's place: each part the run didn't set taken from the GitHub Actions job, as Stryker's
    /// JavaScript runner takes it (the repository, the branch or tag, <c>PR-&lt;n&gt;</c> on a pull request), and the
    /// module from the run's only target. With several targets and no module, the report is the project's whole.
    /// </summary>
    /// <returns>The place, or what is missing to know it.</returns>
    public static (DashboardPlace? Place, string? Missing) Locate(DashboardOptions options,
        Func<string, string?> env, IReadOnlyList<string> targets)
    {
        var baseUrl = (options.Url is { Length: > 0 } url ? url : DefaultUrl).TrimEnd('/');
        var project = options.Project is { Length: > 0 } p ? p
            : env("GITHUB_REPOSITORY") is { Length: > 0 } repo ? $"github.com/{repo}"
                : null;
        var version = options.Version is { Length: > 0 } v ? v : VersionOf(env);
        var module = options.Module is { Length: > 0 } m ? m
            : targets.Count == 1 ? System.IO.Path.GetFileNameWithoutExtension(targets[0])
                : null;
        return (project, version) switch
        {
            (null, _) => (null, "no project name: set dashboard-project, or run in GitHub Actions"),
            (_, null) => (null, "no version: set dashboard-version, or run in GitHub Actions"),
            _ => (new DashboardPlace(baseUrl, project, version, module), null),
        };
    }

    /// <summary>The branch or tag the job runs for, or <c>PR-&lt;n&gt;</c> for a pull request, whose ref is its merge
    /// commit (<c>refs/pull/&lt;n&gt;/merge</c>).</summary>
    private static string? VersionOf(Func<string, string?> env)
    {
        if (env("GITHUB_REF") is { } gitRef
            && gitRef.Split('/') is ["refs", "pull", var number, ..]
            && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return $"PR-{number}";
        }

        return env("GITHUB_REF_NAME") is { Length: > 0 } name ? name : null;
    }

    /// <summary>The report as the dashboard gets it: each file keyed by its path below <paramref name="root"/> rather
    /// than its absolute path, which would publish the runner's folders.</summary>
    public static string ForUpload(string reportJson, string root)
    {
        var report = JsonNode.Parse(reportJson)!.AsObject();
        foreach (var key in new[] { "files", "testFiles" })
        {
            if (report[key] is JsonObject files)
            {
                var relative = new JsonObject();
                foreach (var (file, value) in files.ToList())
                {
                    files.Remove(file);
                    relative[Relative(root, file)] = value;
                }
                report[key] = relative;
            }
        }

        return report.ToJsonString();
    }

    private static string Relative(string root, string file) =>
        System.IO.Path.IsPathRooted(file)
            ? System.IO.Path.GetRelativePath(root, file).Replace(System.IO.Path.DirectorySeparatorChar, '/')
            : file;

    public static DashboardResult Publish(DashboardPlace place, string apiKey, string report, TimeProvider time,
        CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler();
        using var dashboard = new StrykerDashboard(handler, time);
        return dashboard.PublishAsync(place, apiKey, report, ct).GetAwaiter().GetResult();
    }

    public async Task<DashboardResult> PublishAsync(DashboardPlace place, string apiKey, string report,
        CancellationToken ct = default)
    {
        try
        {
            using var response = await HttpRetry.SendAsync(http, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Put, place.ApiUrl)
                {
                    Content = new StringContent(report, Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("X-Api-Key", apiKey);
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("mutato", null));
                return request;
            }, time, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return new(null, Refusal((int)response.StatusCode, text, apiKey));
            }

            return new(Href(text) ?? place.PageUrl, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException
            or UriFormatException or InvalidOperationException)
        {
            return new(null, e.Message.Replace(apiKey, "***", StringComparison.Ordinal));
        }
    }

    /// <summary>The report's page as the dashboard answers it (<c>href</c>), when it does.</summary>
    private static string? Href(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String
                && Uri.TryCreate(href.GetString(), UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http"
                ? uri.AbsoluteUri
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Refusal(int status, string body, string apiKey)
    {
        var why = status switch
        {
            401 or 403 => " (the API key isn't the project's)",
            404 => " (no dashboard at this URL)",
            413 => " (the report is too large for the dashboard)",
            _ => "",
        };
        var said = body.Trim().ReplaceLineEndings(" ").Replace(apiKey, "***", StringComparison.Ordinal);
        if (said.Length > 200)
        {
            said = said[..200] + "…";
        }

        return $"the dashboard answered {status}{why}{(said.Length > 0 ? $": {said}" : "")}";
    }
}
