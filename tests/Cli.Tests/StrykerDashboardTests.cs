using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Publishing the Stryker-schema report to a Stryker dashboard: where it goes (each part from the flags, else from the
/// GitHub Actions job), what is sent (the report with its files named below the target), and that every failure comes
/// back as a reason, never an exception. The dashboard is faked at the HTTP handler.
/// </summary>
public class StrykerDashboardTests
{
    private const string Key = "sk-secret-key";

    private static readonly DashboardPlace Place = new(StrykerDashboard.DefaultUrl, "github.com/App-vNext/Polly",
        "main", "Polly.Core");

    private sealed class FakeDashboard(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests
        {
            get;
        } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return answer(Requests.Count);
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static readonly string[] OneTarget = ["/repo/src/Polly.Core/Polly.Core.csproj"];

    [Test]
    public async Task In_github_actions_the_place_comes_from_the_job_and_the_target()
    {
        var (place, missing) = StrykerDashboard.Locate(new DashboardOptions(null, null, null, null),
            Env(("GITHUB_REPOSITORY", "App-vNext/Polly"), ("GITHUB_REF", "refs/heads/main"),
                ("GITHUB_REF_NAME", "main")), OneTarget);

        await Assert.That(missing).IsNull();
        await Assert.That(place).IsEqualTo(Place);
        await Assert.That(place!.ApiUrl).IsEqualTo(
            "https://dashboard.stryker-mutator.io/api/reports/github.com/App-vNext/Polly/main?module=Polly.Core");
        await Assert.That(place.PageUrl).IsEqualTo(
            "https://dashboard.stryker-mutator.io/reports/github.com/App-vNext/Polly/main#mutant/Polly.Core");
    }

    [Test]
    [Arguments("refs/pull/3363/merge", "3363/merge", "PR-3363")]
    [Arguments("refs/heads/feature/dashboard", "feature/dashboard", "feature/dashboard")]
    [Arguments("refs/tags/v8.6.0", "v8.6.0", "v8.6.0")]
    public async Task The_version_is_the_branch_or_tag_and_a_pull_requests_number(string gitRef, string refName,
        string version)
    {
        var (place, _) = StrykerDashboard.Locate(new DashboardOptions(null, null, null, null),
            Env(("GITHUB_REPOSITORY", "App-vNext/Polly"), ("GITHUB_REF", gitRef), ("GITHUB_REF_NAME", refName)),
            OneTarget);

        await Assert.That(place!.Version).IsEqualTo(version);
    }

    [Test]
    public async Task What_the_run_sets_wins_and_a_self_hosted_dashboard_keeps_its_path()
    {
        var (place, _) = StrykerDashboard.Locate(
            new DashboardOptions("https://dash.example.com/stryker/", "my project", "release/1.0", "Core Lib"),
            Env(("GITHUB_REPOSITORY", "acme/calc"), ("GITHUB_REF_NAME", "main")), OneTarget);

        await Assert.That(place).IsEqualTo(new DashboardPlace("https://dash.example.com/stryker", "my project",
            "release/1.0", "Core Lib"));
        // The project and the version keep their slashes as path segments; everything else is escaped.
        await Assert.That(place!.ApiUrl).IsEqualTo(
            "https://dash.example.com/stryker/api/reports/my%20project/release/1.0?module=Core%20Lib");
    }

    [Test]
    public async Task Several_targets_publish_the_projects_whole_report_unless_a_module_is_named()
    {
        var env = Env(("GITHUB_REPOSITORY", "acme/calc"), ("GITHUB_REF_NAME", "main"));
        string[] targets = ["/repo/src/A/A.csproj", "/repo/src/B/B.csproj"];

        var (whole, _) = StrykerDashboard.Locate(new DashboardOptions(null, null, null, null), env, targets);
        var (named, _) = StrykerDashboard.Locate(new DashboardOptions(null, null, null, "Both"), env, targets);

        await Assert.That(whole!.Module).IsNull();
        await Assert.That(whole.ApiUrl).IsEqualTo(
            "https://dashboard.stryker-mutator.io/api/reports/github.com/acme/calc/main");
        await Assert.That(named!.Module).IsEqualTo("Both");
    }

    [Test]
    public async Task Outside_github_actions_the_project_and_version_must_be_set()
    {
        var none = new DashboardOptions(null, null, null, null);

        await Assert.That(StrykerDashboard.Locate(none, Env(), OneTarget).Missing!).Contains("no project name");
        await Assert.That(StrykerDashboard.Locate(none with { Project = "calc" }, Env(), OneTarget).Missing!)
            .Contains("no version");
        await Assert.That(StrykerDashboard.Locate(none with { Project = "calc", Version = "1.0" }, Env(), OneTarget)
            .Place).IsNotNull();
    }

    [Test]
    public async Task The_uploaded_report_names_files_below_the_target_not_the_runner()
    {
        var root = Path.Combine(Path.GetTempPath(), "repo", "src", "Polly.Core");
        var file = Path.Combine(root, "Retry", "RetryHelper.cs");
        var test = Path.Combine(Path.GetTempPath(), "repo", "test", "RetryTests.cs");
        var report = new JsonObject
        {
            ["schemaVersion"] = "2",
            ["thresholds"] = new JsonObject { ["high"] = 80, ["low"] = 60 },
            ["files"] = new JsonObject { [file] = new JsonObject { ["language"] = "cs" } },
            ["testFiles"] = new JsonObject { [test] = new JsonObject { ["tests"] = new JsonArray() } },
        }.ToJsonString();

        var uploaded = JsonNode.Parse(StrykerDashboard.ForUpload(report, root))!;

        await Assert.That(uploaded["files"]!.AsObject().Select(f => f.Key)).IsEquivalentTo(["Retry/RetryHelper.cs"]);
        await Assert.That(uploaded["files"]!["Retry/RetryHelper.cs"]!["language"]!.GetValue<string>())
            .IsEqualTo("cs");
        await Assert.That(uploaded["testFiles"]!.AsObject().Select(f => f.Key))
            .IsEquivalentTo(["../../test/RetryTests.cs"]);
        await Assert.That(uploaded["thresholds"]!["high"]!.GetValue<int>()).IsEqualTo(80);
    }

    [Test]
    public async Task The_report_is_put_with_the_key_and_the_dashboard_names_its_page()
    {
        var dashboard = new FakeDashboard(_ => Answer(HttpStatusCode.OK,
            """{"href":"https://dashboard.stryker-mutator.io/reports/github.com/App-vNext/Polly/main#mutant/Polly.Core"}"""));
        using var publish = new StrykerDashboard(dashboard, new SteppedClock());

        var result = await publish.PublishAsync(Place, Key, """{"schemaVersion":"2","files":{}}""");

        await Assert.That(result).IsEqualTo(new DashboardResult(
            "https://dashboard.stryker-mutator.io/reports/github.com/App-vNext/Polly/main#mutant/Polly.Core", null));
        var (request, body) = dashboard.Requests.Single();
        await Assert.That(request.Method).IsEqualTo(HttpMethod.Put);
        await Assert.That(request.RequestUri!.AbsoluteUri).IsEqualTo(Place.ApiUrl);
        await Assert.That(request.Headers.GetValues("X-Api-Key").Single()).IsEqualTo(Key);
        await Assert.That(request.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(body).IsEqualTo("""{"schemaVersion":"2","files":{}}""");
    }

    [Test]
    public async Task An_answer_without_a_page_links_the_place_the_report_went()
    {
        var dashboard = new FakeDashboard(_ => Answer(HttpStatusCode.OK, ""));
        using var publish = new StrykerDashboard(dashboard, new SteppedClock());

        var result = await publish.PublishAsync(Place, Key, "{}");

        await Assert.That(result.Url).IsEqualTo(Place.PageUrl);
    }

    [Test]
    public async Task A_refusal_is_a_reason_that_never_shows_the_key()
    {
        var dashboard = new FakeDashboard(_ => Answer(HttpStatusCode.Unauthorized,
            $$"""{"error":"invalid key {{Key}}"}"""));
        using var publish = new StrykerDashboard(dashboard, new SteppedClock());

        var result = await publish.PublishAsync(Place, Key, "{}");

        await Assert.That(result.Url).IsNull();
        await Assert.That(result.Failure!).StartsWith("the dashboard answered 401 (the API key isn't the project's)");
        await Assert.That(result.Failure!).DoesNotContain(Key);
        await Assert.That(dashboard.Requests).HasCount().EqualTo(1);
    }

    [Test]
    public async Task A_dashboard_that_cant_be_reached_is_a_reason_not_an_exception()
    {
        using var unreachable = new StrykerDashboard(new FakeDashboard(_ => throw new HttpRequestException(
            "Connection refused (dashboard.stryker-mutator.io:443)")), new SteppedClock());
        using var slow = new StrykerDashboard(new FakeDashboard(_ => throw new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 120 seconds elapsing.")),
            new SteppedClock());

        await Assert.That((await unreachable.PublishAsync(Place, Key, "{}")).Failure!).Contains("Connection refused");
        await Assert.That((await slow.PublishAsync(Place, Key, "{}")).Failure!).Contains("Timeout");
    }

    [Test]
    public async Task A_busy_dashboard_is_tried_again()
    {
        var clock = new SteppedClock();
        var dashboard = new FakeDashboard(n => n == 1
            ? Answer(HttpStatusCode.ServiceUnavailable, "")
            : Answer(HttpStatusCode.OK, ""));
        using var publish = new StrykerDashboard(dashboard, clock);

        var result = await clock.Drive(publish.PublishAsync(Place, Key, "{}"), TimeSpan.FromSeconds(2));

        await Assert.That(result.Url).IsEqualTo(Place.PageUrl);
        await Assert.That(dashboard.Requests).HasCount().EqualTo(2);
    }
}
