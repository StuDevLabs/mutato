using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mutato.Cli.Records;

/// <summary>What an upload came to: the artifact's id, or why there is none.</summary>
internal sealed record ArtifactUploadResult(string? ArtifactId, string? Failure);

/// <summary>
/// Uploads one file as an unzipped GitHub Actions artifact, through the results service's API that
/// <c>actions/upload-artifact</c> calls: create the artifact, put the bytes to the signed URL it returns, finalize. An
/// unzipped HTML file opens in the browser from the run's page, which is what the self-contained report is built for.
/// The runtime token names the workflow run and job the artifact belongs to. The file is read from disk for each try,
/// never held whole in memory: a report on a large codebase runs to tens of megabytes.
/// </summary>
internal sealed class ArtifactUpload(HttpMessageHandler handler, TimeProvider time) : IDisposable
{
    private const string Service = "twirp/github.actions.results.api.v1.ArtifactService";
    private const int Attempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly HttpClient http = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };

    public static ArtifactUploadResult Upload(string file, string runtimeToken, string resultsUrl, TimeProvider time,
        CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler();
        using var upload = new ArtifactUpload(handler, time);
        return upload.UploadAsync(file, runtimeToken, resultsUrl, ct).GetAwaiter().GetResult();
    }

    public void Dispose() => http.Dispose();

    public async Task<ArtifactUploadResult> UploadAsync(string file, string runtimeToken, string resultsUrl,
        CancellationToken ct = default)
    {
        if (BackendIds(runtimeToken) is not var (runId, jobId))
        {
            return new(null, "the runtime token names no workflow run");
        }

        try
        {
            var origin = new Uri(resultsUrl).GetLeftPart(UriPartial.Authority);
            var (size, hash) = await SizeAndHashAsync(file, ct);
            var name = Path.GetFileName(file);
            var (signedUrl, accepted) = await CreateAsync(origin, runtimeToken, runId, jobId, name, ct);
            if (signedUrl is null)
            {
                return new(null, $"an artifact named {name} already exists in this job");
            }

            using var put = await SendAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Put, signedUrl)
                {
                    Content = new StreamContent(File.OpenRead(file)),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                request.Content.Headers.ContentLength = size;
                request.Headers.Add("x-ms-blob-type", "BlockBlob");
                return request;
            }, "upload", ct);

            var finalize = Json(w =>
            {
                w.WriteString("workflow_run_backend_id", runId);
                w.WriteString("workflow_job_run_backend_id", jobId);
                w.WriteString("name", accepted);
                w.WriteString("size", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
                w.WriteString("hash", "sha256:" + hash);
            });
            using var done = await SendAsync(() => Post(origin, "FinalizeArtifact", runtimeToken, finalize), "finalize",
                ct);
            using var doc = await AcceptedAsync(done, "finalize", ct);
            return new(doc.RootElement.GetProperty("artifact_id").ToString(), null);
        }
        catch (Exception e) when (e is UploadException or HttpRequestException or IOException or JsonException
            or KeyNotFoundException or TaskCanceledException or UriFormatException)
        {
            return new(null, e.Message);
        }
    }

    /// <summary>Creates the artifact under the file's name. Another upload in the same run can hold that name (a
    /// matrix job's, or an earlier step's), so a taken name tries again with the job's id, then a count.</summary>
    private async Task<(string? SignedUrl, string Name)> CreateAsync(string origin, string token, string runId,
        string jobId, string fileName, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var job = jobId.Length > 8 ? jobId[..8] : jobId;
        string[] names = [fileName, $"{stem}-{job}{ext}", $"{stem}-{job}-2{ext}", $"{stem}-{job}-3{ext}"];
        foreach (var name in names)
        {
            var body = Json(w =>
            {
                w.WriteString("workflow_run_backend_id", runId);
                w.WriteString("workflow_job_run_backend_id", jobId);
                w.WriteString("name", name);
                w.WriteNumber("version", 7);
                w.WriteString("mime_type", "text/html");
            });
            using var response = await SendAsync(() => Post(origin, "CreateArtifact", token, body), "create", ct,
                HttpStatusCode.Conflict);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                continue;
            }

            using var doc = await AcceptedAsync(response, "create", ct);
            return (doc.RootElement.GetProperty("signed_upload_url").GetString(), name);
        }

        return (null, fileName);
    }

    /// <summary>Sends a request, again after a pause when the service answers with a status worth retrying. Anything
    /// else that isn't a success throws: a missing API (GitHub Enterprise Server) or a refused token answers the same
    /// every time.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> request, string step,
        CancellationToken ct, HttpStatusCode? accept = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var message = request();
            var response = await http.SendAsync(message, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == accept)
            {
                return response;
            }

            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct);
            response.Dispose();
            if (attempt == Attempts || status is not (408 or 429 or >= 500))
            {
                throw new UploadException(
                    $"{step} answered {status}{(status == 404 ? " (no artifact API on this host)" : "")}: {body.Trim()}");
            }

            await Task.Delay(RetryDelay * attempt, time, ct);
        }
    }

    /// <summary>A reply's body, when the service says it did what was asked. Proto3 JSON leaves a false field out, so a
    /// reply with no <c>ok</c> is a refusal too, as <c>actions/upload-artifact</c> reads it.</summary>
    private static async Task<JsonDocument> AcceptedAsync(HttpResponseMessage response, string step,
        CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return doc;
        }

        doc.Dispose();
        throw new UploadException($"{step} was refused: {body.Trim()}");
    }

    private static async Task<(long Size, string Sha256)> SizeAndHashAsync(string file, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return (stream.Length, Convert.ToHexStringLower(hash));
    }

    private static HttpRequestMessage Post(string origin, string method, string token, string body) =>
        new(HttpMethod.Post, $"{origin}/{Service}/{method}")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>The workflow run and job the token's <c>Actions.Results:{run}:{job}</c> scope names.</summary>
    internal static (string RunId, string JobId)? BackendIds(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload += new string('=', (4 - payload.Length % 4) % 4);
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!doc.RootElement.TryGetProperty("scp", out var scp) || scp.GetString() is not { } scopes)
            {
                return null;
            }

            foreach (var scope in scopes.Split(' '))
            {
                if (scope.Split(':') is ["Actions.Results", var run, var job, ..] && run.Length > 0 && job.Length > 0)
                {
                    return (run, job);
                }
            }
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) { }

        return null;
    }

    private sealed class UploadException(string message) : Exception(message);
}
