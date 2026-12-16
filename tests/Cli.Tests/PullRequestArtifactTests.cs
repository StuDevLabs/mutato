using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The reports published to a pull request's Artifacts tab through the REST API: one PUT under a name, for the pull
/// request's head commit, with the document streamed into the JSON. The API is faked at the HTTP handler.
/// </summary>
public class PullRequestArtifactTests
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";

    private static readonly GitHubActionsRun Gh = new(
        StepSummary: null, RuntimeToken: null, ResultsUrl: null, ServerUrl: "https://github.com",
        Repository: "acme/calc", RunId: "42", Sha: "fedcba", Workspace: null, Token: "ghs_token",
        ApiUrl: "https://api.github.com", PullRequest: new PullRequestRef(7, HeadSha));

    private readonly string dir = Directory.CreateTempSubdirectory("mutato-pr-artifact-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private sealed record Sent(HttpMethod Method, string Url, string Body, long? ContentLength,
        HttpRequestMessage Request);

    private sealed class FakeApi(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Sent> Requests
        {
            get;
        } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var length = request.Content!.Headers.ContentLength;
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri, body, length, request));
            return answer(Requests.Count);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Created(int _) => Json("""{"id":555,"number":3}""", HttpStatusCode.Created);

    [Test]
    public async Task The_report_is_put_under_its_name_for_the_pull_requests_head_and_streamed_whole()
    {
        // A surrogate pair across the reader's 16K chunk boundary, markup and quotes that JSON escapes.
        var html = "<!doctype html>" + new string('a', 16 * 1024 - 16) + "😀 <script>\"x\" & 'y'</script>\n";
        var file = Path.Combine(dir, "mutation-report.html");
        File.WriteAllText(file, html);
        var api = new FakeApi(Created);
        using var publish = new PullRequestArtifact(api, new SteppedClock());

        var result = await publish.PublishAsync(Gh, "Calc mutation report", PullRequestArtifact.Html,
            () => File.OpenText(file));

        await Assert.That(result).IsEqualTo(
            new PullRequestArtifactResult("https://github.com/acme/calc/pull/7/artifacts/3", null));
        var sent = api.Requests.Single();
        await Assert.That(sent.Method).IsEqualTo(HttpMethod.Put);
        await Assert.That(sent.Url)
            .IsEqualTo("https://api.github.com/repos/acme/calc/pulls/7/artifacts/Calc%20mutation%20report");
        await Assert.That(sent.Request.Headers.Authorization!.ToString()).IsEqualTo("Bearer ghs_token");
        await Assert.That(sent.Request.Headers.GetValues("X-GitHub-Api-Version").Single()).IsEqualTo("2026-03-10");
        await Assert.That(sent.ContentLength).IsEqualTo(Encoding.UTF8.GetByteCount(sent.Body));
        var json = JsonNode.Parse(sent.Body)!;
        await Assert.That(json["type"]!.GetValue<string>()).IsEqualTo("embedded_html");
        await Assert.That(json["commit_oid"]!.GetValue<string>()).IsEqualTo(HeadSha);
        await Assert.That(json["body"]!.GetValue<string>()).IsEqualTo(html);
    }

    [Test]
    public async Task A_token_that_cannot_write_to_the_pull_request_is_refused_and_says_why()
    {
        var api = new FakeApi(_ =>
            Json("""{"message":"Resource not accessible by integration"}""", HttpStatusCode.Forbidden));
        using var publish = new PullRequestArtifact(api, new SteppedClock());

        var result = await publish.PublishAsync(Gh, "Calc mutation summary", PullRequestArtifact.Markdown,
            () => new StringReader("# score"));

        await Assert.That(result.Url).IsNull();
        await Assert.That(result.Refused).IsTrue();
        await Assert.That(result.Failure!).Contains("pull-requests: write");
        await Assert.That(result.Failure!).EndsWith("Resource not accessible by integration");
        await Assert.That(api.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_busy_api_is_tried_again_with_the_whole_body()
    {
        var api = new FakeApi(n => n == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Created(n));
        var clock = new SteppedClock();
        using var publish = new PullRequestArtifact(api, clock);

        var result = await clock.Drive(
            publish.PublishAsync(Gh, "Calc mutation summary", PullRequestArtifact.Markdown,
                () => new StringReader("# score")), TimeSpan.FromSeconds(2));

        await Assert.That(result.Url).IsEqualTo("https://github.com/acme/calc/pull/7/artifacts/3");
        await Assert.That(api.Requests.Select(r => JsonNode.Parse(r.Body)!["body"]!.GetValue<string>()))
            .IsEquivalentTo(["# score", "# score"]);
    }

    [Test]
    public async Task A_report_too_large_for_the_api_is_not_a_refusal_of_the_pull_request()
    {
        var api = new FakeApi(_ => Json("""{"message":"Body is too large"}""", HttpStatusCode.RequestEntityTooLarge));
        using var publish = new PullRequestArtifact(api, new SteppedClock());

        var result = await publish.PublishAsync(Gh, "Calc mutation report", PullRequestArtifact.Html,
            () => new StringReader("<p>big</p>"));

        await Assert.That(result.Refused).IsFalse();
        await Assert.That(result.Failure!).Contains("413 (too large for a pull request artifact)");
    }

    [Test]
    public async Task A_job_on_no_pull_request_publishes_nothing()
    {
        var api = new FakeApi(Created);
        using var publish = new PullRequestArtifact(api, new SteppedClock());

        var result = await publish.PublishAsync(Gh with { PullRequest = null }, "Calc mutation summary",
            PullRequestArtifact.Markdown, () => new StringReader("# score"));

        await Assert.That(result.Url).IsNull();
        await Assert.That(api.Requests).IsEmpty();
        await Assert.That((Gh with { PullRequest = null }).PublishesToPullRequest).IsFalse();
        await Assert.That((Gh with { Token = null }).CouldPublishToPullRequest).IsTrue();
        await Assert.That((Gh with { PullRequestOff = true }).PublishesToPullRequest).IsFalse();
    }

    [Test]
    [Arguments("Calc.dll", "Calc mutation report")]
    [Arguments("My+Lib (core).csproj", "MyLib core mutation report")]
    [Arguments("Ünïcödé.Lib.dll", "Ünïcödé.Lib mutation report")]
    [Arguments("+++.dll", "Mutation report")]
    public async Task The_name_is_the_targets_where_the_api_allows_its_characters(string target, string name) =>
        await Assert.That(PullRequestArtifact.Name([target], "report")).IsEqualTo(name);

    [Test]
    public async Task A_run_with_several_targets_names_each_so_it_keeps_apart_from_a_run_of_one()
    {
        await Assert.That(PullRequestArtifact.Name(["Core.dll", "Extras.dll"], "summary"))
            .IsEqualTo("Core Extras mutation summary");
        await Assert.That(PullRequestArtifact.Name(["Core.dll", "Extras.dll"], "summary"))
            .IsNotEqualTo(PullRequestArtifact.Name(["Core.dll"], "summary"));
    }

    [Test]
    public async Task A_throttled_write_waits_as_long_as_the_api_asks()
    {
        var api = new FakeApi(n => n == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new(TimeSpan.FromSeconds(5)) }
            }
            : Created(n));
        var clock = new SteppedClock();
        using var publish = new PullRequestArtifact(api, clock);

        var work = publish.PublishAsync(Gh, "Calc mutation summary", PullRequestArtifact.Markdown,
            () => new StringReader("# score"));
        await clock.NextWaitAsync();
        clock.Advance(TimeSpan.FromSeconds(4));
        await Assert.That(work.IsCompleted).IsFalse();
        clock.Advance(TimeSpan.FromSeconds(1));

        await Assert.That((await work).Url).IsEqualTo("https://github.com/acme/calc/pull/7/artifacts/3");
    }

    [Test]
    public async Task A_throttle_longer_than_a_minute_is_reported_not_waited_out()
    {
        var api = new FakeApi(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(10)) },
        });
        var clock = new SteppedClock();
        using var publish = new PullRequestArtifact(api, clock);

        var result = await publish.PublishAsync(Gh, "Calc mutation summary", PullRequestArtifact.Markdown,
            () => new StringReader("# score"));

        await Assert.That(result.Failure!).StartsWith("publish answered 429");
        await Assert.That(api.Requests.Count).IsEqualTo(1);
        await Assert.That(clock.Waits).IsEqualTo(0);
    }

    [Test]
    public async Task The_pull_request_and_its_head_come_from_the_events_payload()
    {
        var pr = Path.Combine(dir, "pr.json");
        File.WriteAllText(pr,
            """{"action":"synchronize","pull_request":{"number":7,"head":{"sha":"HEAD"}}}""".Replace("HEAD", HeadSha,
                StringComparison.Ordinal));
        var push = Path.Combine(dir, "push.json");
        File.WriteAllText(push, """{"ref":"refs/heads/main","head_commit":{"id":"abc"}}""");
        var broken = Path.Combine(dir, "broken.json");
        File.WriteAllText(broken, "{not json");

        await Assert.That(GitHubActionsRun.PullRequestOf(pr)).IsEqualTo(new PullRequestRef(7, HeadSha));
        await Assert.That(GitHubActionsRun.PullRequestOf(push)).IsNull();
        await Assert.That(GitHubActionsRun.PullRequestOf(broken)).IsNull();
        await Assert.That(GitHubActionsRun.PullRequestOf(Path.Combine(dir, "missing.json"))).IsNull();
    }

    [Test]
    [Arguments("""{"full_name":"slang25/Polly","fork":true}""", true)]
    [Arguments("""{"full_name":"App-vNext/Polly","fork":false}""", false)]
    [Arguments("""{"full_name":"app-vnext/polly","fork":false}""", false)]
    [Arguments("null", true)]
    public async Task A_head_in_another_repository_is_a_fork(string headRepo, bool fork)
    {
        var path = Path.Combine(dir, "pr.json");
        File.WriteAllText(path, $$"""
            {"pull_request":{"number":7,
              "head":{"sha":"{{HeadSha}}","repo":{{headRepo}} },
              "base":{"sha":"base","repo":{"full_name":"App-vNext/Polly","fork":false} } } }
            """);

        await Assert.That(GitHubActionsRun.PullRequestOf(path)).IsEqualTo(new PullRequestRef(7, HeadSha, fork));
    }

    [Test]
    public async Task A_branch_of_a_fork_into_the_fork_itself_is_no_fork_pull_request()
    {
        // The repository is a fork, so both ends say fork: true; the pull request is still within one repository.
        var path = Path.Combine(dir, "pr.json");
        File.WriteAllText(path, $$"""
            {"pull_request":{"number":7,
              "head":{"sha":"{{HeadSha}}","repo":{"full_name":"slang25/Polly","fork":true} },
              "base":{"sha":"base","repo":{"full_name":"slang25/Polly","fork":true} } } }
            """);

        await Assert.That(GitHubActionsRun.PullRequestOf(path)!.FromFork).IsFalse();
    }

    [Test]
    public async Task A_fork_pull_request_neither_publishes_nor_asks_for_the_token()
    {
        // GitHub hands a fork's pull_request run a read-only token by default, so mutato never publishes there, and a
        // tip to add the token would ask for something that doesn't help.
        var fork = Gh with { PullRequest = new PullRequestRef(7, HeadSha, FromFork: true), EventName = "pull_request" };
        await Assert.That(fork.PublishesToPullRequest).IsFalse();
        await Assert.That((fork with { Token = null }).CouldPublishToPullRequest).IsFalse();

        // pull_request_target runs with the base repository's token: a fork's pull request can be published to.
        var target = fork with { EventName = "pull_request_target" };
        await Assert.That(target.PublishesToPullRequest).IsTrue();
        await Assert.That((target with { Token = null }).CouldPublishToPullRequest).IsTrue();
    }
}
