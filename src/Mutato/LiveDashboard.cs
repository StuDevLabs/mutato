using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Mutato;

/// <summary>
/// Serves the OFFICIAL Stryker report viewer (<c>mutation-test-report-app</c>
/// from the CDN) and streams live results over the same SSE protocol Stryker
/// uses: a <c>mutant-tested</c> event per mutant (Partial&lt;MutantResult&gt;)
/// and a final <c>finished</c> event. No dependencies — built on HttpListener.
/// </summary>
public sealed class LiveDashboard : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly int _port;
    private readonly Func<string> _reportJson; // current report snapshot (statuses so far)
    private readonly string _title;
    private readonly ConcurrentDictionary<Guid, BlockingCollection<string>> _clients = new();

    public LiveDashboard(int port, Func<string> reportJson, string title = "Mutation report")
    {
        _port = port;
        _reportJson = reportJson;
        _title = title;
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    public string Url => $"http://localhost:{_port}/";

    public void Start()
    {
        _listener.Start();
        Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => Handle(ctx));
            }
        });
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url!.AbsolutePath;
        if (path == "/sse")
        {
            ServeSse(ctx);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(Html());
        ctx.Response.ContentType = "text/html; charset=utf-8";
        try
        {
            ctx.Response.OutputStream.Write(bytes);
        }
        catch { }
        try
        {
            ctx.Response.Close();
        }
        catch { }
    }

    private void ServeSse(HttpListenerContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
        ctx.Response.SendChunked = true;
        var q = new BlockingCollection<string>();
        var id = Guid.NewGuid();
        _clients[id] = q;
        try
        {
            using var w = new StreamWriter(ctx.Response.OutputStream) { AutoFlush = true };
            w.Write(": connected\n\n");
            w.Flush();
            foreach (var evt in q.GetConsumingEnumerable())
            {
                w.Write(evt);
            }
        }
        catch { }
        finally
        {
            _clients.TryRemove(id, out _);
            try
            {
                ctx.Response.Close();
            }
            catch { }
        }
    }

    private void Broadcast(string evt)
    {
        foreach (var q in _clients.Values)
        {
            try
            {
                q.Add(evt);
            }
            catch { }
        }
    }

    public void MutantTested(Mutant m, MutantStatus status, IReadOnlyDictionary<int, string[]>? coveredBy = null) =>
        Broadcast($"event: mutant-tested\ndata: {ReportSchema.MutantTestedData(m, status, coveredBy)}\n\n");

    public void Finished()
    {
        Broadcast("event: finished\ndata: {}\n\n");
        foreach (var q in _clients.Values)
        {
            try
            {
                q.CompleteAdding();
            }
            catch { }
        }
    }

    private string Html() => $$"""
        <!doctype html><html><head><meta charset="utf-8"><title>{{_title}}</title>
        <style>
          :root { color-scheme: light dark; }
          html, body { margin: 0; padding: 0; min-height: 100%; background: Canvas; }
          mutation-test-report-app { display: block; min-height: 100vh; }
        </style>
        <script defer src="https://www.unpkg.com/mutation-testing-elements@3.8.0"></script></head>
        <body>
        <mutation-test-report-app sse="/sse" title-postfix=" — {{_title}}"></mutation-test-report-app>
        <script>
          const report = {{_reportJson()}};
          customElements.whenDefined('mutation-test-report-app').then(() => {
            document.querySelector('mutation-test-report-app').report = report;
          });
        </script></body></html>
        """;

    public void Dispose()
    {
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch { }
    }
}
