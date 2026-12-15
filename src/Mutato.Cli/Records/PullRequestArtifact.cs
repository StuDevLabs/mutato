using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Mutato.Cli.Records;

/// <summary>What publishing a pull request artifact came to: its page, or why there is none.</summary>
/// <param name="Refused">Whether the host or the token refuses any artifact on the pull request, not just this one.
/// </param>
internal sealed record PullRequestArtifactResult(string? Url, string? Failure, bool Refused = false);

/// <summary>
/// Publishes a document to a pull request's Artifacts tab through GitHub's REST API: one PUT under a name, which
/// creates the artifact or saves a new version of the one the token's app already has under that name. Each version
/// names the commit it describes, and the tab shows the versions for the pull request's head, so a run publishes for
/// the head it tested and a push after it hides what it published. The body is read once into the request's JSON
/// and once more to measure it, never held whole in memory: a report on a large codebase runs to tens of megabytes.
/// </summary>
internal sealed class PullRequestArtifact(HttpMessageHandler handler, TimeProvider time) : IDisposable
{
    /// <summary>The API's type for a Markdown document.</summary>
    public const string Markdown = "generic";

    /// <summary>The API's type for an HTML document, rendered in the tab.</summary>
    public const string Html = "embedded_html";

    private const string ApiVersion = "2026-03-10";
    private const int NameChars = 100;

    private readonly HttpClient http = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) };

    public static PullRequestArtifactResult Publish(GitHubActionsRun gh, string name, string type,
        Func<TextReader> body, TimeProvider time, CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler();
        using var publish = new PullRequestArtifact(handler, time);
        return publish.PublishAsync(gh, name, type, body, ct).GetAwaiter().GetResult();
    }

    public void Dispose() => http.Dispose();

    /// <param name="body">Opens the document afresh for each read of it.</param>
    public async Task<PullRequestArtifactResult> PublishAsync(GitHubActionsRun gh, string name, string type,
        Func<TextReader> body, CancellationToken ct = default)
    {
        if (gh is not { ApiUrl: { } api, Repository: { } repo, PullRequest: { } pr, Token: { } token })
        {
            return new(null, "the job is not on a pull request, or has no token");
        }

        var url = $"{api.TrimEnd('/')}/repos/{repo}/pulls/{pr.Number.ToString(CultureInfo.InvariantCulture)}" +
            $"/artifacts/{Uri.EscapeDataString(name)}";
        try
        {
            using var response = await HttpRetry.SendAsync(http, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Put, url)
                {
                    Content = new JsonBody(type, pr.HeadSha, body),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("mutato", null));
                return request;
            }, time, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return new(null, Refusal(status, text), Refused: status is 401 or 403 or 404);
            }

            var page = gh.PullRequestUrl is { } prUrl ? $"{prUrl}/artifacts" : null;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("number", out var number) && page is not null
                ? new($"{page}/{number.GetRawText()}", null)
                : new(page, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException
            or TaskCanceledException or UriFormatException)
        {
            return new(null, e.Message);
        }
    }

    /// <summary>The artifact's name for a run's document: its targets' names where the API allows their characters,
    /// so the legs of a matrix that test different projects, or different sets of them, don't replace each other's.
    /// </summary>
    public static string Name(IReadOnlyList<string> targets, string document)
    {
        var stem = string.Join(' ', targets.Select(t => new string(Path.GetFileNameWithoutExtension(t)
                    .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_')
                    .ToArray())
                    .Trim(' ', '.', '-', '_'))
                    .Where(t => t.Length > 0));
        if (stem.Length > NameChars)
        {
            stem = stem[..NameChars].TrimEnd(' ', '.', '-', '_');
        }

        return stem.Length == 0 ? $"Mutation {document}" : $"{stem} mutation {document}";
    }

    private static string Refusal(int status, string body)
    {
        var message = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } s)
            {
                message = s;
            }
        }
        catch (JsonException)
        {
            message = body.Trim();
        }

        var why = status switch
        {
            401 or 403 =>
                " (the token can't write to the pull request: one from a fork, or a job without pull-requests: write)",
            404 => " (no pull request artifacts here: GitHub Enterprise Server, or a token that can't see the pull request)",
            413 => " (too large for a pull request artifact)",
            _ => "",
        };
        return $"publish answered {status}{why}{(message.Length > 0 ? $": {message}" : "")}";
    }

    /// <summary>The request's JSON, with the document streamed into its <c>body</c> string.</summary>
    private sealed class JsonBody : HttpContent
    {
        private static readonly JsonWriterOptions Options = new()
        {
            // The JSON goes to an API, never into a page, so the HTML-safe escapes would only swell a report's markup.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly string type;
        private readonly string? commit;
        private readonly Func<TextReader> body;

        public JsonBody(string type, string? commit, Func<TextReader> body)
        {
            this.type = type;
            this.commit = commit;
            this.body = body;
            Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            WriteAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken) => WriteAsync(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            using var counter = new CountingStream();
            WriteAsync(counter, CancellationToken.None).GetAwaiter().GetResult();
            length = counter.Length;
            return true;
        }

        private async Task WriteAsync(Stream stream, CancellationToken ct)
        {
            await using var w = new Utf8JsonWriter(stream, Options);
            w.WriteStartObject();
            w.WriteString("type", type);
            if (commit is not null)
            {
                w.WriteString("commit_oid", commit);
            }

            w.WritePropertyName("body");
            using (var reader = body())
            {
                var buffer = new char[16 * 1024];
                int read;
                while ((read = await reader.ReadAsync(buffer, ct)) > 0)
                {
                    w.WriteStringValueSegment(buffer.AsSpan(0, read), isFinalSegment: false);
                    if (w.BytesPending > 64 * 1024)
                    {
                        await w.FlushAsync(ct);
                    }
                }

                w.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
            }

            w.WriteEndObject();
            await w.FlushAsync(ct);
        }
    }

    /// <summary>A write-only stream that keeps only how many bytes went in.</summary>
    private sealed class CountingStream : Stream
    {
        private long length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;

        public override long Position
        {
            get => length;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => length += buffer.Length;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            length += buffer.Length;
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
