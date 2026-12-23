using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mutato.Cli.Records;
using Mutato.Cli.Scope;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Commands;

/// <summary>
/// <c>mutato mcp</c>: an MCP server on stdio that lets a coding agent operate mutato. Line-delimited JSON-RPC
/// 2.0, hand-rolled with no SDK: a switch on the method name, the modern
/// protocol version declared per request in <c>_meta</c>, and the older <c>initialize</c> handshake.
///
/// A run takes minutes to hours, so no tool runs one: <c>start_run</c> starts a detached run and returns its id, and
/// every other tool reads the run state on disk. Ending the client session leaves a run going, and a new server finds
/// it. The server never edits code, and nothing but protocol messages goes to stdout: everything else is sent to
/// stderr.
/// </summary>
internal sealed class McpServer
{
    public const string ModernProtocolVersion = "2026-07-28";
    public static readonly string[] LegacyProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private const string ProtocolVersionMetaKey = "io.modelcontextprotocol/protocolVersion";
    private const string ServerInfoMetaKey = "io.modelcontextprotocol/serverInfo";

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int UnsupportedProtocolVersion = -32022;

    /// <summary>The longest <c>run_status</c> waits in one call: under common client tool-call timeouts.</summary>
    public const int MaxWaitSeconds = 50;

    /// <summary>How long <c>cancel_run</c> waits for the run to wind down before returning its status.</summary>
    internal static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(30);

    private readonly Stream output;
    private readonly Stream input;
    private readonly string defaultDir;
    private readonly TextWriter log;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> inFlight = new();

    public McpServer(Stream input, Stream output, string defaultDir, TextWriter log, TimeProvider time)
    {
        this.time = time;
        this.input = input;
        this.output = output;
        this.defaultDir = defaultDir;
        this.log = log;
    }

    /// <summary>Runs <c>mutato mcp</c> on the process's own stdio. Console output is pointed at stderr first, so a
    /// stray write anywhere in mutato can't corrupt the protocol.</summary>
    public static async Task<int> RunOnStdioAsync(TimeProvider time)
    {
        var stdout = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        var server = new McpServer(Console.OpenStandardInput(), stdout, Directory.GetCurrentDirectory(), Console.Error,
            time);
        await server.RunAsync();
        return 0;
    }

    /// <summary>Serves requests until the input ends. Each request runs on its own, so a <c>run_status</c> that waits
    /// doesn't hold up a <c>ping</c> or a <c>cancel_run</c>.</summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        // The connection's own lifetime: every request's token is linked to it, so the end of the input ends every
        // wait at once, a request still queued included. It ends waits only: detached runs go on, they are not ours.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null)
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            running.RemoveAll(t => t.IsCompleted);
            var parsed = Parse(line);
            if (parsed.Request is not { } request)
            {
                running.Add(SendErrorAsync(parsed.Id, parsed.Code, parsed.Message, parsed.Data));
                continue;
            }
            // Read in input order, here: a cancellation always finds the request sent before it.
            if (request.Method == "notifications/cancelled")
            {
                // A notification has no id: one sent with an id is refused, and cancels nothing.
                if (request.Id is not null)
                {
                    running.Add(SendErrorAsync(request.Id, InvalidRequest,
                        "Invalid Request: notifications/cancelled is a notification and carries no id"));
                }
                else
                {
                    Cancel(request);
                }
                continue;
            }

            // Registered before the next line is read, for the same reason.
            // Two sources: the client's own cancellation, which also drops the response, and the work's, which the end
            // of the input ends too, as it ends any wait, while a response already due is still written.
            var key = request.Id is { } id ? Key(id) : null;
            var client = new CancellationTokenSource();
            var work = CancellationTokenSource.CreateLinkedTokenSource(client.Token, lifetime.Token);
            if (key is not null)
            {
                inFlight[key] = client;
            }
            running.Add(Task.Run(() => HandleRequestAsync(request, key, client, work), CancellationToken.None));
        }

        // The client has gone: what it asked for is no longer wanted.
        await lifetime.CancelAsync();
        await Task.WhenAll(running);
    }

    /// <summary>A line as a JSON-RPC request, or the error it gets: -32700 for JSON that doesn't parse, -32600 for
    /// JSON that isn't a request (no <c>"jsonrpc": "2.0"</c>, no method, an id that is neither string nor
    /// number).</summary>
    private static (JsonRpcRequest? Request, JsonElement? Id, int Code, string Message, JsonElement? Data) Parse(
        string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException e)
        {
            return (null, null, ParseError, "Parse error", Data(e.Message));
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, InvalidRequest, "Invalid Request: expected one JSON-RPC object per line", null);
            }
            JsonElement? id = root.TryGetProperty("id", out var i) ? i.Clone() : null;
            if (id is { ValueKind: not (JsonValueKind.String or JsonValueKind.Number) })
            {
                return (null, null, InvalidRequest, "Invalid Request: an id is a string or a number", null);
            }
            if (!root.TryGetProperty("jsonrpc", out var v) || v.ValueKind != JsonValueKind.String
                || v.GetString() != "2.0")
            {
                return (null, id, InvalidRequest, "Invalid Request: jsonrpc must be \"2.0\"", null);
            }
            if (!root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(m.GetString()))
            {
                return (null, id, InvalidRequest, "Invalid Request: no method", null);
            }
            try
            {
                return (root.Deserialize(McpJsonContext.Default.JsonRpcRequest), id, 0, "", null);
            }
            catch (JsonException e)
            {
                // A key given twice can pass the checks above (they read the last) and fail here (it reads the first).
                return (null, id, InvalidRequest, "Invalid Request", Data(e.Message));
            }
        }
    }

    /// <summary>A request id as the key it is found by: by value, so <c>"r1"</c> and <c>"\u00721"</c> are one id, and
    /// a string id never matches a number.</summary>
    internal static string Key(JsonElement id) =>
        id.ValueKind == JsonValueKind.String ? "s:" + id.GetString() : "n:" + id.GetRawText();

    private void Cancel(JsonRpcRequest request)
    {
        if (request.Params is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("requestId", out var cancelled)
            && cancelled.ValueKind is JsonValueKind.String or JsonValueKind.Number
            && inFlight.TryGetValue(Key(cancelled), out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It finished as the cancellation came in: nothing is left to stop.
            }
        }
    }

    private async Task HandleRequestAsync(JsonRpcRequest request, string? key, CancellationTokenSource client,
        CancellationTokenSource work)
    {
        try
        {
            await HandleAsync(request, work.Token, client.Token);
        }
        catch (Exception e)
        {
            log.WriteLine($"mutato mcp: {request.Method} failed: {e}");
            if (request.Id is not null && !work.IsCancellationRequested)
            {
                await SendErrorAsync(request.Id, InternalError, "Internal error", Data(e.Message));
            }
        }
        finally
        {
            if (key is not null)
            {
                inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, client));
            }
            work.Dispose();
            client.Dispose();
        }
    }

    /// <param name="ct">Ends the request's work: the client's cancellation, or the end of the input.</param>
    /// <param name="clientCancelled">The client's cancellation alone, after which no response is written.</param>
    private async Task HandleAsync(JsonRpcRequest request, CancellationToken ct, CancellationToken clientCancelled)
    {
        if (RequestedVersion(request) is { } version && version != ModernProtocolVersion)
        {
            if (request.Id is not null)
            {
                await SendErrorAsync(request.Id, UnsupportedProtocolVersion, "Unsupported protocol version",
                    JsonSerializer.SerializeToElement(
                        new UnsupportedVersion { Supported = [ModernProtocolVersion], Requested = version },
                        McpJsonContext.Default.UnsupportedVersion));
            }
            return;
        }

        // A request without an id is a notification: it is never answered (JSON-RPC 2.0), and only the protocol's own
        // notifications mean anything here. A tool call sent as one does nothing, rather than run with no one to tell.
        if (request.Id is null && !request.Method!.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return;
        }

        switch (request.Method!)
        {
            case "initialize":
                await SendResultAsync(request.Id, Initialize(request), McpJsonContext.Default.InitializeResult);
                break;
            case "server/discover":
                await SendResultAsync(request.Id, new DiscoverResult
                {
                    SupportedVersions = [ModernProtocolVersion],
                    Capabilities = new ServerCapabilities(),
                    Instructions = Instructions,
                    Meta = Meta(),
                }, McpJsonContext.Default.DiscoverResult);
                break;
            case "tools/list":
                await SendResultAsync(request.Id, new ToolsListResult { Tools = McpTools.All, Meta = Meta() },
                    McpJsonContext.Default.ToolsListResult);
                break;
            case "tools/call":
                await CallToolAsync(request, ct, clientCancelled);
                break;
            case "ping":
                await SendResultAsync(request.Id, new EmptyResult(), McpJsonContext.Default.EmptyResult);
                break;
            case var m when m.StartsWith("notifications/", StringComparison.Ordinal):
                // notifications/initialized and the rest (notifications/cancelled is read as it arrives): nothing to
                // answer.
                break;
            default:
                if (request.Id is not null)
                {
                    await SendErrorAsync(request.Id, MethodNotFound, $"Method not found: {request.Method}");
                }
                break;
        }
    }

    /// <summary>The older handshake: the client's version echoed when it is one this server speaks, else the newest
    /// of those.</summary>
    private static InitializeResult Initialize(JsonRpcRequest request)
    {
        var negotiated = LegacyProtocolVersions[0];
        if (request.Params is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("protocolVersion", out var v)
            && v.ValueKind == JsonValueKind.String
            && LegacyProtocolVersions.Contains(v.GetString()))
        {
            negotiated = v.GetString()!;
        }
        return new InitializeResult
        {
            ProtocolVersion = negotiated,
            Capabilities = new ServerCapabilities(),
            ServerInfo = Info,
            Instructions = Instructions,
        };
    }

    private async Task CallToolAsync(JsonRpcRequest request, CancellationToken ct, CancellationToken clientCancelled)
    {
        if (request.Params is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("name", out var nameProp)
            || nameProp.ValueKind != JsonValueKind.String)
        {
            await SendErrorAsync(request.Id, InvalidParams, "Invalid params: tools/call needs a tool name");
            return;
        }

        var name = nameProp.GetString()!;
        if (McpTools.All.All(t => t.Name != name))
        {
            await SendErrorAsync(request.Id, InvalidParams, $"Unknown tool: {name}");
            return;
        }

        JsonElement? arguments = p.TryGetProperty("arguments", out var a) ? a : null;
        ToolResult result;
        try
        {
            result = await new McpTools(defaultDir, time).CallAsync(name, arguments, ct);
        }
        catch (ToolArgumentException e)
        {
            // Bad arguments are the caller's to fix, so they come back as the tool's own error, which an agent reads.
            result = ToolResult.Error($"bad arguments: {e.Message}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return; // the client cancelled the request: no response is due
        }

        // Still skipped if the cancellation comes while this waits to write: no response is due for a cancelled call.
        await SendResultAsync(request.Id, new ToolCallResult
        {
            Content = [new TextContent { Text = result.Text }],
            IsError = result.IsError ? true : null,
            Meta = Meta(),
        }, McpJsonContext.Default.ToolCallResult, clientCancelled);
    }

    private static string? RequestedVersion(JsonRpcRequest request) =>
        request.Params is { ValueKind: JsonValueKind.Object } p
        && p.TryGetProperty("_meta", out var meta)
        && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty(ProtocolVersionMetaKey, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static ServerInfo Info
    {
        get;
    } = new()
    {
        Name = "mutato",
        Version = typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0",
    };

    private static Dictionary<string, ServerInfo> Meta() => new() { [ServerInfoMetaKey] = Info };

    private static JsonElement Data(string message) =>
        JsonSerializer.SerializeToElement(message, McpJsonContext.Default.String);

    private Task SendResultAsync<T>(
        JsonElement? id,
        T result,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info,
        CancellationToken cancelled = default) =>
        SendAsync(w =>
        {
            WriteId(w, id);
            w.WritePropertyName("result");
            JsonSerializer.Serialize(w, result, info);
        }, cancelled);

    private Task SendErrorAsync(JsonElement? id, int code, string message, JsonElement? data = null) =>
        SendAsync(w =>
        {
            WriteId(w, id);
            w.WritePropertyName("error");
            JsonSerializer.Serialize(w, new JsonRpcError { Code = code, Message = message, Data = data },
                McpJsonContext.Default.JsonRpcError);
        });

    private static void WriteId(Utf8JsonWriter w, JsonElement? id)
    {
        w.WritePropertyName("id");
        if (id is { } value)
        {
            value.WriteTo(w);
        }
        else
        {
            w.WriteNullValue();
        }
    }

    /// <summary>One response, one line, whole: responses from requests running side by side never interleave. Nothing
    /// is written once <paramref name="cancelled"/> is.</summary>
    private async Task SendAsync(Action<Utf8JsonWriter> body, CancellationToken cancelled = default)
    {
        using var buffer = new MemoryStream();
        // Relaxed escaping: these lines go to a client, never into HTML, and \u0022 for every quote costs it tokens.
        using (var w = new Utf8JsonWriter(
            buffer,
            new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            body(w);
            w.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        await writeGate.WaitAsync();
        try
        {
            if (cancelled.IsCancellationRequested)
            {
                return;
            }
            await output.WriteAsync(buffer.ToArray());
            await output.FlushAsync();
        }
        finally
        {
            writeGate.Release();
        }
    }

    /// <summary>The workflow guidance every client gets, in <c>server/discover</c> and <c>initialize</c>.</summary>
    public const string Instructions = """
        Mutato runs mutation testing on .NET code: it changes the code under test in one small way at a time (a mutant)
        and reruns the tests that cover it. A mutant no test notices (a survivor) points at behaviour no test pins.

        The loop, once you have changed code or been asked about some:
        1. describe_setup shows what a run would use (targets, test projects, config) and any run in progress.
        2. start_run starts a run in the background and returns its id; one runs at a time per clone. Scope it to the
           code in question. With no scope it mutates only the working tree's changes against the default branch, which
           fits code you just changed. To look at less, or at code that hasn't changed, name it: files with a line range,
           as your editor numbers the lines ("src/Parser.cs:120-180"), or filter with a member, type or namespace
           ("MyLib.Parsing.Lexer.Next", "MyLib.Parsing.Lexer").
           An entry that names nothing in the code comes back as start_run's error with the nearest names, never as a
           run with nothing in it. Widen the scope (scope "all") only when asked.
        3. run_status with waitSeconds (up to 50) waits for the run to end, so there is no need to poll quickly. A
           failed run's outcome says what to fix: a red baseline means the tests fail without any mutation, so fix that
           first. "completed — no mutants in scope" means the code named has nothing to mutate (declarations only, say),
           not that its tests are good.
        4. list_survivors lists the run's survivors a page at a time, each with a handle, its place, the change, its
           member and the tests that cover it; files (with line ranges, as for start_run) narrows the list. A member
           (or its signature, to name one overload) goes back into start_run's filter as it is.
        5. get_mutant shows one mutant in full: the diff with context, why it was judged so, and the covering tests.
        6. Write the tests yourself (this server only reads and runs; it never edits code), then recheck the handles
           you aimed at rather than starting a fresh run: it keeps the run's scope, narrowed to the files those mutants
           are in, and run_status on the recheck gives each one's verdict now.

        A survivor is a signal, not a hard rule. Some mutants change the code without changing what it does
        (equivalent mutants), and no test can kill them: leave those alone. A test that exists only to pin an
        implementation detail is worse than a survivor. Don't write tests for the untrusted group (never scored, or
        timed out): mutato hasn't reached a verdict it trusts there. cancel_run stops a run; its partial results stay
        readable.
        """;
}

/// <summary>A tool's argument the caller got wrong, returned to it as the tool's own error.</summary>
internal sealed class ToolArgumentException(string message) : Exception(message);

/// <summary>A tool's answer: text (JSON) for the agent, flagged when it is an error.</summary>
internal readonly record struct ToolResult(string Text, bool IsError)
{
    public static ToolResult Ok(string text) => new(text, false);

    public static ToolResult Error(string text) => new(text, true);
}

/// <summary>A tool's arguments, checked: an argument the tool doesn't know is refused, so a typo can't pass for an
/// option that was never applied.</summary>
internal sealed class ToolArgs
{
    private readonly JsonElement args;

    private ToolArgs(JsonElement args) => this.args = args;

    public static ToolArgs Of(JsonElement? arguments, McpTool tool)
    {
        if (arguments is not { } a || a.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            // No arguments at all still owes the required ones.
            if (tool.InputSchema.Required is [var first, ..])
            {
                throw new ToolArgumentException($"'{first}' is required");
            }
            return new ToolArgs(JsonDocument.Parse("{}").RootElement);
        }
        if (a.ValueKind != JsonValueKind.Object)
        {
            throw new ToolArgumentException("arguments must be an object");
        }
        foreach (var prop in a.EnumerateObject())
        {
            if (!tool.InputSchema.Properties.ContainsKey(prop.Name))
            {
                throw new ToolArgumentException(
                    $"unknown argument '{prop.Name}' (known: {string.Join(", ", tool.InputSchema.Properties.Keys)})");
            }
        }
        foreach (var required in tool.InputSchema.Required ?? [])
        {
            if (!a.TryGetProperty(required, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                throw new ToolArgumentException($"'{required}' is required");
            }
        }
        return new ToolArgs(a);
    }

    private JsonElement? Get(string name) =>
        args.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public string? String(string name) => Get(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } v => v.GetString() is { Length: > 0 } s ? s : null,
        _ => throw new ToolArgumentException($"'{name}' must be a string"),
    };

    /// <summary>An array of strings; a single string is taken as an array of one.</summary>
    public string[]? Strings(string name) => Get(name) switch
    {
        null => null,
        // A value with no pattern in it (empty, blanks, commas) is no selection: never a --files that names nothing,
        // which would replace the default scope.
        {
            ValueKind: JsonValueKind.String
        } v => HasPattern(v.GetString()!) ? [v.GetString()!] : null,
        { ValueKind: JsonValueKind.Array } v => v.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.String
                ? e.GetString()!
                : throw new ToolArgumentException($"'{name}' must be an array of strings"))
            .Where(HasPattern)
            .ToArray() is { Length: > 0 } values ? values : null,
        _ => throw new ToolArgumentException($"'{name}' must be an array of strings"),
    };

    private static bool HasPattern(string value) => value.Split(',').Any(p => p.Trim().Length > 0);

    public int? Int(string name, int min, int max) => Get(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var i) => i >= min && i <= max
            ? i
            : throw new ToolArgumentException($"'{name}' must be between {min} and {max}"),
        _ => throw new ToolArgumentException($"'{name}' must be a whole number"),
    };
}

/// <summary>The tools, and what each one does. Each takes an optional <c>path</c>, the repo directory, defaulting to
/// the server's working directory.</summary>
internal sealed class McpTools(string defaultDir, TimeProvider time)
{
    private static SchemaProperty Str(string description, string[]? @enum = null) =>
        new() { Type = "string", Description = description, Enum = @enum };

    private static SchemaProperty StrArray(string description) =>
        new() { Type = "array", Description = description, Items = new SchemaItems { Type = "string" } };

    private static SchemaProperty Int(string description, int min, int max) =>
        new() { Type = "integer", Description = description, Minimum = min, Maximum = max };

    private static readonly SchemaProperty PathArg =
        Str("the repo directory (default: the directory the server was started in)");

    private static readonly SchemaProperty RunIdArg = Str("the run's id (default: the latest run)");

    public static readonly McpTool DescribeSetup = new()
    {
        Name = "describe_setup",
        Description = "Read-only and fast; nothing is built. Which targets and test projects a run here would use (from "
            + ".mutato/config.json or config.jsonc, or discovered), whether the config exists, whether the test projects reference "
            + "Mutato.Testing, what a run with no scope would mutate, and any run in progress.",
        InputSchema = new InputSchema { Properties = new() { ["path"] = PathArg } },
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
    };

    public static readonly McpTool StartRun = new()
    {
        Name = "start_run",
        Description = "Start a mutation run in the background and return its id at once (a run takes minutes or "
            + "longer). With no scope it mutates only the working tree's changes against the default branch; since, "
            + "files and filter narrow or move it, and scope \"all\" drops that default (a scope set in the repo's "
            + ".mutato/ config still applies, as it does to every run). With files or filter (here or in the config), "
            + "the call waits for the build (up to 50 s) to check that each entry names something in the code, and an "
            + "entry that names nothing comes back as this call's error with the nearest names; a longer build leaves "
            + "the check to run_status, as the result's next step says. Refused, naming the run, "
            + "while another run is going in this clone. Never edits code.",
        InputSchema = new InputSchema
        {
            Properties = new()
            {
                ["path"] = PathArg,
                ["since"] = Str(
                    "mutate only code changed since this git ref (merge-base, working tree included), or \"auto\": the default branch outside CI, a pull request's base in GitHub Actions, where an event without one, such as a push, runs everything"),
                ["files"] = StrArray(
                    "mutate only source files matching these globs, each optionally narrowed to lines: "
                    + "\"src/Parser.cs:120-180\", \"Parser.cs:57\", \"**/Retry/*.cs\". A mutant whose span overlaps "
                    + "the lines is in"),
                ["excludeFiles"] = StrArray(
                    "never mutate source files matching these globs, whatever files says (checked-in generator "
                    + "output: **/*DbGen.fs); not a scope, so the default narrowing still applies"),
                ["filter"] = Str("mutate only these members, types or namespaces, by full name, comma-separated. A "
                    + "member takes every overload (\"MyLib.Parsing.Lexer.Next\"), or one by its parameter types "
                    + "(\"MyLib.Parsing.Lexer.Next(string, int)\") or signature (\"M:MyLib.Parsing.Lexer.Next(System.String)\"); "
                    + "its lambdas and local functions come with it. A type takes its nested types "
                    + "(\"MyLib.Parsing.Lexer\"), a namespace its types (\"MyLib.Retry\"). list_survivors' member and "
                    + "signature paste back here"),
                ["scope"] = Str(
                    "\"all\": no default narrowing to the branch's changes (a scope the repo's own config sets still applies)",
                    ["all"]),
                ["projects"] = StrArray("the projects to mutate (default: the config's, or discovered)"),
                ["testProjects"] = StrArray("the test projects to run (default: the config's, or discovered)"),
            },
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
    };

    public static readonly McpTool RunStatus = new()
    {
        Name = "run_status",
        Description = "A run's phase, progress, time left and, once it has ended, its outcome in words (what its exit "
            + $"code means and what to do). waitSeconds (up to {McpServer.MaxWaitSeconds}) blocks until the run ends or "
            + "the time is up, so there's no need to poll quickly. A failed run includes the end of its log.",
        InputSchema = new InputSchema
        {
            Properties = new()
            {
                ["path"] = PathArg,
                ["runId"] = RunIdArg,
                ["waitSeconds"] = Int("wait up to this many seconds for the run to end", 0, McpServer.MaxWaitSeconds),
            },
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
    };

    public static readonly McpTool ListSurvivors = new()
    {
        Name = "list_survivors",
        Description = "A finished run's survivors, a page at a time, in four groups: survived (a gap a test could "
            + "close), untrusted (never scored or timed out: don't write tests for these), noCoverage (no test runs "
            + "the code) and ignored (a disable comment took it out of the run: leave these alone). Each entry has a "
            + "handle that stays the same across runs, file:line, operator, the change, its member (and, for C#, the member's signature, which names one overload), both as start_run's filter "
            + "takes them, and the covering tests. Totals and the score come first; with a diff beside them, they cover only "
            + "the lines changed since its ref, not the project.",
        InputSchema = new InputSchema
        {
            Properties = new()
            {
                ["path"] = PathArg,
                ["runId"] = RunIdArg,
                ["files"] = StrArray(
                    "only mutants in source files matching these globs, each optionally narrowed to lines "
                    + "(\"Parser.cs:120-180\")"),
                ["group"] = Str("one group only (default: a page of each)", RunQueries.Groups.All),
                ["offset"] = Int("skip this many in each group", 0, int.MaxValue),
                ["limit"] = Int(
                    $"at most this many per group (default {RunQueries.DefaultLimit})",
                    1,
                    RunQueries.MaxLimit),
            },
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
    };

    public static readonly McpTool CancelRun = new()
    {
        Name = "cancel_run",
        Description = "Stop a run as Ctrl-C would: it finishes the mutants in flight and writes its partial results, "
            + "which stay readable. Defaults to the run going in this repo.",
        InputSchema = new InputSchema
        {
            Properties = new() { ["path"] = PathArg, ["runId"] = Str("the run's id (default: the one going here)") },
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
    };

    public static readonly McpTool GetMutant = new()
    {
        Name = "get_mutant",
        Description = "One mutant in full: the change as a diff with a few lines of context, its member and signature "
            + "(as start_run's filter takes them), the verdict and why, any trust note, and the covering tests with "
            + "their unmutated durations. Read-only.",
        InputSchema = new InputSchema
        {
            Properties = new()
            {
                ["path"] = PathArg,
                ["handle"] = Str("the mutant's handle, from list_survivors"),
                ["runId"] = Str("the run to read (default: the newest that has the mutant)"),
            },
            Required = ["handle"],
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
    };

    public static readonly McpTool Recheck = new()
    {
        Name = "recheck",
        Description = "After writing tests, look at the mutants you aimed at again: a background run over the files they "
            + "are in, with the flags and scope of the run they came from, line ranges included (only those files, so "
            + "quicker than a full run). Returns its "
            + "run id at once; once it ends, run_status gives each handle's verdict before and now. One run at a time "
            + "per clone. Never edits code.",
        InputSchema = new InputSchema
        {
            Properties = new()
            {
                ["path"] = PathArg,
                ["handles"] = StrArray("the handles of the mutants to look at again, from list_survivors"),
                ["runId"] = Str("the run they come from (default: the newest that has each)"),
            },
            Required = ["handles"],
        },
        Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
    };

    public static readonly McpTool[] All =
        [DescribeSetup, StartRun, RunStatus, ListSurvivors, GetMutant, Recheck, CancelRun];

    private static readonly McpJsonContext Compact = new(new JsonSerializerOptions(McpJsonContext.Default.Options)
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public async Task<ToolResult> CallAsync(string name, JsonElement? arguments, CancellationToken ct)
    {
        var tool = All.Single(t => t.Name == name);
        var args = ToolArgs.Of(arguments, tool);
        var repoDir = RepoDir(args.String("path"));
        return name switch
        {
            "describe_setup" => Json(RunQueries.DescribeSetup(repoDir, time), Compact.SetupDescription),
            "start_run" => await StartAsync(repoDir, args, ct),
            "run_status" => await StatusAsync(repoDir, args, ct),
            "list_survivors" => Survivors(repoDir, args),
            "cancel_run" => await CancelAsync(repoDir, args, ct),
            "get_mutant" => MutantQueries.Mutant(repoDir,
                    args.String("handle") ?? throw new ToolArgumentException("'handle' is required"), args.String(
                        "runId")) switch
            {
                ({ } detail, _) => Json(detail, Compact.MutantDetail),
                (_, var error) => ToolResult.Error(error!),
            },
            "recheck" => await MutantQueries.RecheckAsync(
                repoDir,
                args.Strings("handles") ?? [],
                args.String("runId"),
                time) switch
            {
                ({ } started, _) => Json(started, Compact.RecheckStart),
                (_, var error) => ToolResult.Error(error!),
            },
            _ => throw new InvalidOperationException(name),
        };
    }

    private string RepoDir(string? path)
    {
        var dir = path is null ? defaultDir : Path.GetFullPath(path, defaultDir);
        return Directory.Exists(dir) ? dir : throw new ToolArgumentException($"no such directory: {dir}");
    }

    private async Task<ToolResult> StartAsync(string repoDir, ToolArgs args, CancellationToken ct)
    {
        var since = args.String("since");
        var files = args.Strings("files");
        var filter = args.String("filter");
        var all = args.String("scope") switch
        {
            null => false,
            "all" => true,
            var other => throw new ToolArgumentException($"scope must be \"all\", not \"{other}\""),
        };
        if (all && (since ?? filter ?? (object?)files) is not null)
        {
            throw new ToolArgumentException("scope \"all\" can't be combined with since, files or filter");
        }
        if (FileSelector.Split(files is null ? null : string.Join(',', files)).Select(f => f.Problem())
                .FirstOrDefault(p => p is not null) is { } rangeProblem)
        {
            throw new ToolArgumentException(rangeProblem);
        }

        List<string> cli = ["run"];

        void Add(string flag, string? value)
        {
            if (value is not null)
            {
                cli.Add(flag);
                cli.Add(value);
            }
        }

        Add("--since", since);
        Add("--files", files is null ? null : string.Join(',', files));
        Add("--exclude-files", args.Strings("excludeFiles") is { } excluded ? string.Join(',', excluded) : null);
        Add("--filter", filter);
        foreach (var p in args.Strings("projects") ?? [])
        {
            Add("--project", p);
        }
        foreach (var t in args.Strings("testProjects") ?? [])
        {
            Add("--test-project", t);
        }

        var (result, label) = await RunCommands.StartAsync(repoDir, cli,
            new DetachedRun.ScopeFlags(since, files is null ? null : string.Join(',', files), filter, all, null), time);
        if (result.Refusal is { } why)
        {
            return ToolResult.Error(why);
        }

        // A selector is checked once the build has said what the code declares: waited for here, so one that names
        // nothing comes back as this call's error rather than as a run that seemed to start.
        // The config's selectors are checked as the call's are.
        var config = MutationConfig.Peek(null, repoDir).Config;
        var selectors = filter is not null || files is not null || config?.Filter is not null
            || config?.Files is { Length: > 0 };
        var ended = selectors ? await PastScopeCheckAsync(result.RunDir!, ct) : null;
        if (ended is { Problem: RunProblem.SelectorMiss })
        {
            return ToolResult.Error($"run {result.Id} stopped before running anything: {ended.SelectorMiss} "
                + "Fix it and call start_run again.");
        }
        // A run that ended otherwise before its baseline (a build error, a config the run refused) is this call's
        // error too, not a run to wait for.
        if (ended is { Phase: RunPhase.Failed or RunPhase.Cancelled })
        {
            return ToolResult.Error($"run {result.Id} {ended.Phase} before running anything: "
                + $"{ended.Outcome ?? "see its log"} (log: {RunStore.LogPath(result.RunDir!)})");
        }

        return Json(new StartRunResult
        {
            RunId = result.Id!,
            Scope = label,
            RunDir = result.RunDir!,
            Log = RunStore.LogPath(result.RunDir!),
            Outcome = ended?.Outcome,
            Next = ended is { Phase: RunPhase.Done, Totals: null }
                ? "nothing in this scope has a mutant to run: widen it if that is unexpected"
                : selectors && ended is null
                    ? $"the build outlasted this call, so the selectors are not checked yet: run_status with runId "
                        + $"\"{result.Id}\" and waitSeconds {McpServer.MaxWaitSeconds} to wait for it; its outcome says "
                        + "if one names nothing"
                    : $"run_status with runId \"{result.Id}\" and waitSeconds {McpServer.MaxWaitSeconds} to wait for it",
        }, Compact.StartRunResult);
    }

    /// <summary>The run's status once it has checked its selectors (it is past the build, or has ended), or null when
    /// that takes longer than a call should wait: the check then still ends the run, and its status says why.</summary>
    private async Task<RunStatus?> PastScopeCheckAsync(string runDir, CancellationToken ct)
    {
        var began = time.GetTimestamp();
        while (time.GetElapsedTime(began) < TimeSpan.FromSeconds(McpServer.MaxWaitSeconds))
        {
            if (RunStore.Read(runDir) is not { } read)
            {
                return null;
            }
            var status = RunStore.Live(read, time);
            if (RunPhase.IsFinal(status.Phase) || status.SelectorsChecked)
            {
                return status;
            }
            // Past the build, the selectors were checked.
            if (status.Phase is not (RunPhase.Starting or RunPhase.Setup or RunPhase.Build))
            {
                return status;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), time, ct);
        }
        return null;
    }

    private async Task<ToolResult> StatusAsync(string repoDir, ToolArgs args, CancellationToken ct)
    {
        var id = args.String("runId");
        var wait = args.Int("waitSeconds", 0, McpServer.MaxWaitSeconds) ?? 0;
        if (RunStore.Find(repoDir, id) is not var (dir, status))
        {
            return ToolResult.Error(id is null ? "no runs here yet: start_run starts one" : $"no run {id} here");
        }
        if (wait > 0)
        {
            status = await DetachedRun.WaitAsync(dir, status, TimeSpan.FromSeconds(wait), time, ct);
            ct.ThrowIfCancellationRequested();
        }
        return Json(RunStatusView.Of(dir, status, time), Compact.RunStatusView);
    }

    private ToolResult Survivors(string repoDir, ToolArgs args)
    {
        var files = args.Strings("files");
        var (page, error) = RunQueries.Survivors(repoDir, args.String("runId"), time,
            files is null ? null : string.Join(',', files), args.String("group"), args.Int(
                "offset",
                0,
                int.MaxValue) ?? 0,
            args.Int("limit", 1, RunQueries.MaxLimit) ?? RunQueries.DefaultLimit);
        return page is null ? ToolResult.Error(error!) : Json(page, Compact.SurvivorsPage);
    }

    private async Task<ToolResult> CancelAsync(string repoDir, ToolArgs args, CancellationToken ct)
    {
        var id = args.String("runId");
        var found = id is not null ? RunStore.Find(repoDir, id) : RunCommands.Running(repoDir, time);
        if (found is not var (dir, status))
        {
            return ToolResult.Error(id is null ? "no run to cancel here" : $"no run {id} here");
        }

        string note;
        if (RunPhase.IsFinal(RunStore.Live(status, time).Phase))
        {
            note = "the run had already ended";
        }
        else
        {
            status = await DetachedRun.CancelAsync(dir, status, McpServer.CancelWait, backstop: false, time, ct);
            note = RunPhase.IsFinal(status.Phase)
                ? "cancelled"
                : "interrupt sent; the run is winding down (anything still running a minute after it is killed): "
                  + "run_status with waitSeconds follows it";
        }
        return Json(
            new CancelRunResult { Note = note, Status = RunStatusView.Of(dir, status, time) },
            Compact.CancelRunResult);
    }

    private static ToolResult Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        ToolResult.Ok(JsonSerializer.Serialize(value, info));
}

// The protocol's own types, serialised by a source-generated context like the rest of mutato's JSON.

internal sealed record JsonRpcRequest
{
    public string? Jsonrpc
    {
        get; init;
    }
    public JsonElement? Id
    {
        get; init;
    }
    public string? Method
    {
        get; init;
    }
    public JsonElement? Params
    {
        get; init;
    }
}

internal sealed record JsonRpcError
{
    public int Code
    {
        get; init;
    }
    public required string Message
    {
        get; init;
    }
    public JsonElement? Data
    {
        get; init;
    }
}

internal sealed record UnsupportedVersion
{
    public required string[] Supported
    {
        get; init;
    }
    public required string Requested
    {
        get; init;
    }
}

internal sealed record ServerInfo
{
    public required string Name
    {
        get; init;
    }
    public required string Version
    {
        get; init;
    }
}

internal sealed record ToolsCapability;

internal sealed record ServerCapabilities
{
    public ToolsCapability Tools
    {
        get; init;
    } = new();
}

internal sealed record InitializeResult
{
    public required string ProtocolVersion
    {
        get; init;
    }
    public required ServerCapabilities Capabilities
    {
        get; init;
    }
    public required ServerInfo ServerInfo
    {
        get; init;
    }
    public string? Instructions
    {
        get; init;
    }
}

internal sealed record DiscoverResult
{
    public string ResultType
    {
        get; init;
    } = "complete";
    public required string[] SupportedVersions
    {
        get; init;
    }
    public required ServerCapabilities Capabilities
    {
        get; init;
    }
    public required string Instructions
    {
        get; init;
    }
    public long TtlMs
    {
        get; init;
    } = 3_600_000;
    public string CacheScope
    {
        get; init;
    } = "public";
    [JsonPropertyName("_meta")]
    public Dictionary<string, ServerInfo>? Meta
    {
        get; init;
    }
}

internal sealed record SchemaItems
{
    public required string Type
    {
        get; init;
    }
}

internal sealed record SchemaProperty
{
    public required string Type
    {
        get; init;
    }
    public string? Description
    {
        get; init;
    }
    public string[]? Enum
    {
        get; init;
    }
    public SchemaItems? Items
    {
        get; init;
    }
    public int? Minimum
    {
        get; init;
    }
    public int? Maximum
    {
        get; init;
    }
}

internal sealed record InputSchema
{
    public string Type
    {
        get; init;
    } = "object";
    public required Dictionary<string, SchemaProperty> Properties
    {
        get; init;
    }
    public string[]? Required
    {
        get; init;
    }
    public bool AdditionalProperties
    {
        get; init;
    }
}

internal sealed record ToolAnnotations
{
    public bool? ReadOnlyHint
    {
        get; init;
    }
    public bool? DestructiveHint
    {
        get; init;
    }
    public bool? IdempotentHint
    {
        get; init;
    }
    public bool? OpenWorldHint
    {
        get; init;
    }
}

internal sealed record McpTool
{
    public required string Name
    {
        get; init;
    }
    public required string Description
    {
        get; init;
    }
    public required InputSchema InputSchema
    {
        get; init;
    }
    public ToolAnnotations? Annotations
    {
        get; init;
    }
}

internal sealed record ToolsListResult
{
    public string ResultType
    {
        get; init;
    } = "complete";
    public required McpTool[] Tools
    {
        get; init;
    }
    public long TtlMs
    {
        get; init;
    } = 3_600_000;
    public string CacheScope
    {
        get; init;
    } = "public";
    [JsonPropertyName("_meta")]
    public Dictionary<string, ServerInfo>? Meta
    {
        get; init;
    }
}

internal sealed record TextContent
{
    public string Type
    {
        get; init;
    } = "text";
    public required string Text
    {
        get; init;
    }
}

internal sealed record ToolCallResult
{
    public string ResultType
    {
        get; init;
    } = "complete";
    public required TextContent[] Content
    {
        get; init;
    }
    public bool? IsError
    {
        get; init;
    }
    [JsonPropertyName("_meta")]
    public Dictionary<string, ServerInfo>? Meta
    {
        get; init;
    }
}

internal sealed record EmptyResult;

internal sealed record StartRunResult
{
    public required string RunId
    {
        get; init;
    }
    public required string Scope
    {
        get; init;
    }
    public required string RunDir
    {
        get; init;
    }
    public required string Log
    {
        get; init;
    }
    /// <summary>The outcome in words, when the run ended before this call returned.</summary>
    public string? Outcome
    {
        get; init;
    }
    public required string Next
    {
        get; init;
    }
}

internal sealed record CancelRunResult
{
    public required string Note
    {
        get; init;
    }
    public required RunStatusView Status
    {
        get; init;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonRpcRequest))]
[JsonSerializable(typeof(JsonRpcError))]
[JsonSerializable(typeof(UnsupportedVersion))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(DiscoverResult))]
[JsonSerializable(typeof(ToolsListResult))]
[JsonSerializable(typeof(ToolCallResult))]
[JsonSerializable(typeof(EmptyResult))]
[JsonSerializable(typeof(StartRunResult))]
[JsonSerializable(typeof(CancelRunResult))]
[JsonSerializable(typeof(RunStatusView))]
[JsonSerializable(typeof(SurvivorsPage))]
[JsonSerializable(typeof(SetupDescription))]
[JsonSerializable(typeof(MutantDetail))]
[JsonSerializable(typeof(RecheckStart))]
[JsonSerializable(typeof(string))]
internal sealed partial class McpJsonContext : JsonSerializerContext;
