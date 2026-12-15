using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The HTML report uploaded as an unzipped artifact through the results service's API, the way
/// <c>actions/upload-artifact</c> does it: create, put the bytes, finalize. The service is faked at the HTTP handler.
/// </summary>
public class ArtifactUploadTests
{
    private const string ResultsUrl = "https://results.example/";

    private readonly string dir = Directory.CreateTempSubdirectory("mutato-artifact-upload-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private static string Token(string scope)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"scp":"{{scope}}"}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"e30.{payload}.sig";
    }

    private static readonly string RunToken = Token("Actions.GenericRead:1 Actions.Results:run-1:job-12345678-x");

    private string Report()
    {
        var file = Path.Combine(dir, "mutation-report.html");
        File.WriteAllText(file, "<!doctype html><p>report</p>");
        return file;
    }

    private sealed class FakeService(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body)> Requests
        {
            get;
        } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.ToString(), body));
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Service(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        var p when p.EndsWith("/CreateArtifact", StringComparison.Ordinal) =>
            Json("""{"ok":true,"signed_upload_url":"https://blob.example/upload?sig=1"}"""),
        var p when p.EndsWith("/FinalizeArtifact", StringComparison.Ordinal) =>
            Json("""{"ok":true,"artifact_id":"9001"}"""),
        _ => new HttpResponseMessage(HttpStatusCode.Created),
    };

    [Test]
    public async Task The_report_is_created_put_and_finalized_as_an_unzipped_html_artifact()
    {
        var service = new FakeService((r, _) => Service(r));
        using var upload = new ArtifactUpload(service, new SteppedClock());

        var result = await upload.UploadAsync(Report(), RunToken, ResultsUrl);

        await Assert.That(result).IsEqualTo(new ArtifactUploadResult("9001", null));
        await Assert.That(service.Requests.Select(r => r.Url)).IsEquivalentTo([
            "https://results.example/twirp/github.actions.results.api.v1.ArtifactService/CreateArtifact",
            "https://blob.example/upload?sig=1",
            "https://results.example/twirp/github.actions.results.api.v1.ArtifactService/FinalizeArtifact",
        ]);
        var create = JsonNode.Parse(service.Requests[0].Body!)!;
        await Assert.That(create["workflow_run_backend_id"]!.GetValue<string>()).IsEqualTo("run-1");
        await Assert.That(create["workflow_job_run_backend_id"]!.GetValue<string>()).IsEqualTo("job-12345678-x");
        await Assert.That(create["name"]!.GetValue<string>()).IsEqualTo("mutation-report.html");
        await Assert.That(create["mime_type"]!.GetValue<string>()).IsEqualTo("text/html");
        await Assert.That(create["version"]!.GetValue<int>()).IsEqualTo(7);
        var finalize = JsonNode.Parse(service.Requests[2].Body!)!;
        await Assert.That(finalize["size"]!.GetValue<string>()).IsEqualTo("28");
        await Assert.That(finalize["hash"]!.GetValue<string>()).StartsWith("sha256:");
    }

    [Test]
    public async Task A_name_another_upload_holds_is_retried_with_the_jobs_id()
    {
        var creates = 0;
        var service = new FakeService((r, _) =>
            r.RequestUri!.AbsolutePath.EndsWith("/CreateArtifact", StringComparison.Ordinal) && ++creates == 1
                ? Json("{}", HttpStatusCode.Conflict)
                : Service(r));
        using var upload = new ArtifactUpload(service, new SteppedClock());

        var result = await upload.UploadAsync(Report(), RunToken, ResultsUrl);

        await Assert.That(result.ArtifactId).IsEqualTo("9001");
        await Assert.That(JsonNode.Parse(service.Requests[1].Body!)!["name"]!.GetValue<string>())
            .IsEqualTo("mutation-report-job-1234.html");
        await Assert.That(JsonNode.Parse(service.Requests[3].Body!)!["name"]!.GetValue<string>())
            .IsEqualTo("mutation-report-job-1234.html");
    }

    [Test]
    public async Task A_busy_service_is_tried_again_and_a_missing_api_is_not()
    {
        var calls = 0;
        var busy = new FakeService(
            (r, _) => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Service(r));
        var clock = new SteppedClock();
        using (var upload = new ArtifactUpload(busy, clock))
        {
            var result = await clock.Drive(upload.UploadAsync(Report(), RunToken, ResultsUrl), TimeSpan.FromSeconds(2));
            await Assert.That(result.ArtifactId).IsEqualTo("9001");
            await Assert.That(clock.Waits).IsEqualTo(1);
        }

        var missing = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var upload = new ArtifactUpload(missing, new SteppedClock()))
        {
            var result = await upload.UploadAsync(Report(), RunToken, ResultsUrl);
            await Assert.That(result.ArtifactId).IsNull();
            await Assert.That(result.Failure!).Contains("create answered 404 (no artifact API on this host)");
            await Assert.That(missing.Requests.Count).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments("""{"ok":false,"artifact_id":"0"}""")]
    [Arguments("""{"artifact_id":"0"}""")]
    public async Task A_finalize_the_service_refuses_links_no_artifact(string reply)
    {
        var service = new FakeService((r, _) => r.RequestUri!.AbsolutePath.EndsWith(
            "/FinalizeArtifact",
            StringComparison.Ordinal)
            ? Json(reply)
            : Service(r));
        using var upload = new ArtifactUpload(service, new SteppedClock());

        var result = await upload.UploadAsync(Report(), RunToken, ResultsUrl);

        await Assert.That(result.ArtifactId).IsNull();
        await Assert.That(result.Failure!).StartsWith("finalize was refused");
    }

    [Test]
    public async Task A_token_without_a_results_scope_uploads_nothing()
    {
        var service = new FakeService((r, _) => Service(r));
        using var upload = new ArtifactUpload(service, new SteppedClock());

        var result = await upload.UploadAsync(Report(), Token("Actions.GenericRead:1"), ResultsUrl);

        await Assert.That(result.ArtifactId).IsNull();
        await Assert.That(service.Requests).IsEmpty();
        await Assert.That(ArtifactUpload.BackendIds("not-a-jwt")).IsNull();
    }
}
