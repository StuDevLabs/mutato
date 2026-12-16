using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// <c>mutato mcp</c>'s protocol: JSON-RPC lines in, response lines out. Both handshakes, an unsupported
/// protocol version, an unknown method, an unknown tool, and bad arguments returned as the tool's own error; then the
/// tools over a repo's run state.
/// </summary>
public class McpServerTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-mcp-").FullName;
    // Never advanced: no wait in a test ends by running its time out.
    readonly FakeTimeProvider time = new(DateTimeOffset.Now);

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    const string Modern = "\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\"}";

    /// <summary>Feeds <paramref name="lines"/> to a server and returns every line it wrote, parsed, by id (a
    /// notification's answer, if there were one, would land under "null").</summary>
    async Task<(Dictionary<string, JsonElement> ById, List<string> Raw)> Exchange(params string[] lines)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var output = new MemoryStream();
        await new McpServer(input, output, dir, TextWriter.Null, time).RunAsync();
        var raw = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var byId = new Dictionary<string, JsonElement>();
        foreach (var line in raw)
        {
            var e = JsonDocument.Parse(line).RootElement.Clone();
            byId[e.GetProperty("id").GetRawText()] = e;
        }
        return (byId, raw);
    }

    static string Call(int id, string tool, string arguments = "{}") =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool
        + "\",\"arguments\":" + arguments + "," + Modern + "}}";

    static string Request(string id, string method) =>
        "{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"method\":\"" + method + "\",\"params\":{" + Modern + "}}";

    static (string Text, bool IsError) ToolText(JsonElement response)
    {
        var result = response.GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!,
            result.TryGetProperty("isError", out var e) && e.GetBoolean());
    }

    [Test]
    public async Task The_older_handshake_echoes_a_version_it_speaks_and_offers_its_newest_otherwise()
    {
        var (r, raw) = await Exchange(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2023-01-01"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}""");

        var init = r["1"].GetProperty("result");
        await Assert.That(init.GetProperty("protocolVersion").GetString()).IsEqualTo("2025-03-26");
        await Assert.That(init.GetProperty("serverInfo").GetProperty("name").GetString()).IsEqualTo("mutato");
        await Assert.That(init.GetProperty("capabilities").TryGetProperty("tools", out _)).IsTrue();
        await Assert.That(init.GetProperty("instructions").GetString()!).Contains("signal, not a hard rule");
        await Assert.That(r["2"].GetProperty("result").GetProperty("protocolVersion").GetString())
            .IsEqualTo(McpServer.LegacyProtocolVersions[0]);
        await Assert.That(r["3"].GetProperty("result").ValueKind).IsEqualTo(JsonValueKind.Object);
        // The notification is answered by nothing: three requests, three lines.
        await Assert.That(raw.Count).IsEqualTo(3);
    }

    [Test]
    public async Task The_modern_discovery_carries_the_workflow_guidance()
    {
        var (r, _) = await Exchange(
            Request("d", "server/discover"),
            Request("l", "tools/list"));

        var discover = r["\"d\""].GetProperty("result");
        await Assert.That(discover.GetProperty("supportedVersions")[0].GetString()).IsEqualTo(
            McpServer.ModernProtocolVersion);
        var instructions = discover.GetProperty("instructions").GetString()!;
        await Assert.That(instructions).Contains(
            "An entry that names nothing in the code comes back as start_run's error");
        await Assert.That(instructions).Contains("filter with a member, type or namespace");
        await Assert.That(instructions).Contains("equivalent mutants");
        await Assert.That(instructions).Contains("never edits code");
        await Assert.That(discover.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo")
            .GetProperty("name").GetString()).IsEqualTo("mutato");

        var tools = r["\"l\""].GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).ToList();
        await Assert.That(tools).IsEquivalentTo([
            "describe_setup",
            "start_run",
            "run_status",
            "list_survivors",
            "get_mutant",
            "recheck",
            "cancel_run"
        ]);
    }

    [Test]
    public async Task An_unsupported_protocol_version_is_refused_with_the_one_spoken()
    {
        var (r, _) = await Exchange(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2099-01-01"}}}""");

        var error = r["1"].GetProperty("error");
        await Assert.That(error.GetProperty("code").GetInt32()).IsEqualTo(McpServer.UnsupportedProtocolVersion);
        await Assert.That(error.GetProperty("data").GetProperty("supported")[0].GetString())
            .IsEqualTo(McpServer.ModernProtocolVersion);
        await Assert.That(error.GetProperty("data").GetProperty("requested").GetString()).IsEqualTo("2099-01-01");
    }

    [Test]
    public async Task An_unknown_method_an_unknown_tool_and_a_line_that_isnt_json_are_protocol_errors()
    {
        var (r, _) = await Exchange(
            """{"jsonrpc":"2.0","id":1,"method":"resources/list"}""",
            Call(2, "ignore_mutant"),
            "this is not json");

        await Assert.That(r["1"].GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(
            McpServer.MethodNotFound);
        await Assert.That(r["2"].GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(
            McpServer.InvalidParams);
        await Assert.That(r["2"].GetProperty("error").GetProperty("message").GetString()!).Contains("ignore_mutant");
        await Assert.That(r["null"].GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(
            McpServer.ParseError);
    }

    [Test]
    public async Task Bad_arguments_come_back_as_the_tools_own_error()
    {
        var (r, _) = await Exchange(
            Call(1, "run_status", """{"waitSeconds":99}"""),
            Call(2, "list_survivors", """{"limt":5}"""),
            Call(3, "start_run", """{"scope":"everything"}"""),
            Call(4, "start_run", """{"scope":"all","since":"main"}"""),
            Call(5, "describe_setup", """{"path":"/no/such/dir"}"""),
            Call(6, "list_survivors", """{"offset":"ten"}"""),
            Call(7, "describe_setup", "[1]"),
            Call(8, "start_run", """{"project":["src/Lib.csproj"]}"""),
            Call(9, "start_run", """{"files":["src/Lib.cs:20-10"]}"""));

        foreach (var id in new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9" })
        {
            var (text, isError) = ToolText(r[id]);
            await Assert.That(isError).IsTrue();
            await Assert.That(text).StartsWith("bad arguments:");
        }
        await Assert.That(ToolText(r["2"]).Text).Contains("unknown argument 'limt'");
        // The list arguments are plural, as the config's keys are: the singular name is refused, not ignored.
        await Assert.That(ToolText(r["8"]).Text).Contains("unknown argument 'project'");
        // A line range that names no line is refused before a run starts.
        await Assert.That(ToolText(r["9"]).Text).Contains("the range ends before it starts");
    }

    [Test]
    public async Task A_request_without_an_id_is_never_answered()
    {
        var (_, raw) = await Exchange(
            """{"jsonrpc":"2.0","method":"ping"}""",
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"describe_setup","arguments":{}}}""",
            """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"run_status","arguments":{"waitSeconds":99}}}""",
            """{"jsonrpc":"2.0","method":"no/such/method"}""");

        await Assert.That(raw).IsEmpty();
    }

    [Test]
    public async Task Get_mutant_and_recheck_need_their_handles()
    {
        var (r, _) = await Exchange(
            Call(1, "get_mutant"),
            Call(2, "recheck", """{"handles":[]}"""),
            Call(3, "get_mutant", """{"handle":"000000000000"}"""));

        await Assert.That(ToolText(r["1"]).Text).Contains("'handle' is required");
        await Assert.That(ToolText(r["2"]).IsError).IsTrue();
        var (text, isError) = ToolText(r["3"]);
        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("no run here has a mutant 000000000000");

        // No arguments at all owes the required ones too.
        var (bare, _) = await Exchange(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_mutant"}}""");
        await Assert.That(ToolText(bare["4"]).Text).Contains("'handle' is required");
    }

    [Test]
    public async Task A_line_that_is_json_but_not_a_request_is_an_invalid_request()
    {
        var (r, raw) = await Exchange(
            """{"jsonrpc":"1.0","id":1,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":2,"method":7}""",
            """{"id":3,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":{"x":1},"method":"ping"}""",
            // The checks read the last "method", deserialising reads the first.
            """{"jsonrpc":"2.0","id":5,"method":7,"method":"ping"}""",
            // A notification sent with an id is refused, not taken as a cancellation.
            """{"jsonrpc":"2.0","id":6,"method":"notifications/cancelled","params":{"requestId":1}}""",
            """{"jsonrpc":"2.0","id":7,"method":"ping"}""");

        await Assert.That(raw.Count).IsEqualTo(7);
        await Assert.That(r["7"].TryGetProperty("result", out _)).IsTrue();
        foreach (var id in new[] { "1", "2", "3", "null", "5", "6" })
        {
            await Assert.That(r[id].GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32600);
        }
    }

    [Test]
    public async Task A_cancellation_finds_its_request_by_the_ids_value_not_its_spelling()
    {
        static string Of(string json) => McpServer.Key(JsonDocument.Parse(json).RootElement);

        await Assert.That(Of("\"\\u00721\"")).IsEqualTo(Of("\"r1\""));
        await Assert.That(Of("\"1\"")).IsNotEqualTo(Of("1"));
    }

    [Test]
    public async Task The_end_of_input_ends_a_wait_still_going_and_answers_nothing_for_it()
    {
        using var self = Process.GetCurrentProcess();
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, new RunStatus
        {
            Id = "20261101-000000-0000",
            Phase = RunPhase.Scoring,
            Directory = dir,
            Scope = "all types",
            Args = ["run"],
            StartedAt = time.GetLocalNow(),
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(self.StartTime),
        }, time);

        // The input ends straight after the call, and the server's clock never moves: only the end of the input can end
        // the 30 s wait.
        var (_, raw) = await Exchange(Call(1, "run_status", """{"waitSeconds":30}"""))
            .WaitAsync(TimeSpan.FromSeconds(15));

        await Assert.That(raw).IsEmpty();
    }

    [Test]
    public async Task Describe_setup_reads_the_repo_without_building()
    {
        Directory.CreateDirectory(Path.Combine(dir, ".mutato"));
        File.WriteAllText(Path.Combine(dir, ".mutato", "config.json"),
            """{ "projects": ["src/Lib.csproj"], "test-projects": ["test/Lib.Tests.csproj"] }""");

        var (r, _) = await Exchange(Call(1, "describe_setup"));

        var (text, isError) = ToolText(r["1"]);
        await Assert.That(isError).IsFalse();
        var setup = JsonDocument.Parse(text).RootElement;
        await Assert.That(setup.GetProperty("source").GetString()).IsEqualTo("config");
        await Assert.That(setup.GetProperty("targets")[0].GetString()).IsEqualTo("src/Lib.csproj");
        // Compact, and without the default encoder's " for every quote.
        await Assert.That(text).DoesNotContain("\n");
    }

    [Test]
    public async Task A_new_server_reports_on_a_run_an_earlier_session_started()
    {
        // A run going, as an earlier server left it: its supervisor is alive (here, this process).
        using var self = Process.GetCurrentProcess();
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, new RunStatus
        {
            Id = "20261101-000000-0000",
            Phase = RunPhase.Scoring,
            Directory = dir,
            Scope = "changed since main (the default scope)",
            Args = ["run", "--since", "main"],
            StartedAt = time.GetLocalNow(),
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(self.StartTime),
            Progress = new RunProgress { Mutants = 40, WarmDone = 12, WarmTotal = 40 },
        }, time);

        var (r, _) = await Exchange(Call(1, "run_status"), Call(2, "list_survivors"));

        var status = JsonDocument.Parse(ToolText(r["1"]).Text).RootElement;
        await Assert.That(status.GetProperty("running").GetBoolean()).IsTrue();
        await Assert.That(status.GetProperty("run").GetProperty("phase").GetString()).IsEqualTo(RunPhase.Scoring);
        await Assert.That(
            status.GetProperty("run").GetProperty("progress").GetProperty("warmDone").GetInt32()).IsEqualTo(12);
        var (text, isError) = ToolText(r["2"]);
        await Assert.That(isError).IsTrue();
        await Assert.That(text).Contains("still in scoring");
    }

    [Test, NotInParallel("MUTATO_CACHE_DIR")]
    public async Task A_second_start_while_one_is_going_is_refused_and_names_it()
    {
        var before = Environment.GetEnvironmentVariable(EnvKnobs.CacheDir.Name);
        Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, Path.Combine(dir, "cache"));
        try
        {
            using var going = RunLock.TryAcquire(dir, "20261101-000000-0000", "/runs/x", TimeProvider.System, out _);

            var (r, _) = await Exchange(Call(1, "start_run", """{"scope":"all"}"""));

            var (text, isError) = ToolText(r["1"]);
            await Assert.That(isError).IsTrue();
            await Assert.That(text).Contains("20261101-000000-0000");
            // No run folder was made for it (the folder may hold the lock itself, outside git).
            await Assert.That(RunStore.List(dir)).IsEmpty();
            await Assert.That(
                    Directory.Exists(RunStore.RunsDir(dir)) && Directory.EnumerateDirectories(
                        RunStore.RunsDir(dir)).Any())
                .IsFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, before);
        }
    }

    [Test]
    public async Task A_start_with_no_scope_never_widens_past_the_default_branch()
    {
        // No git here, so there is no default branch to scope to: the start is refused rather than mutating everything.
        var (r, _) = await Exchange(Call(1, "start_run"), Call(2, "start_run", """{"files":""}"""),
            Call(3, "start_run", """{"files":[""]}"""), Call(4, "start_run", """{"files":" , "}"""),
            Call(5, "start_run", """{"files":[" ", ","]}"""), Call(6, "start_run", """{"excludeFiles":["*.fs"]}"""));

        // A file selection with no pattern in it is no selection, and an exclusion is no scope: each start falls back
        // to the default scope and is refused alike.
        foreach (var id in new[] { "1", "2", "3", "4", "5", "6" })
        {
            var (text, isError) = ToolText(r[id]);
            await Assert.That(isError).IsTrue();
            await Assert.That(text).Contains("default branch");
        }
        await Assert.That(Directory.Exists(RunStore.RunsDir(dir))).IsFalse();
    }

    [Test]
    public async Task Survivors_come_back_a_bounded_page_with_the_guidance()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, new RunStatus
        {
            Id = "20261101-000000-0000",
            Phase = RunPhase.Done,
            Directory = dir,
            Scope = "all types",
            Args = [],
            StartedAt = time.GetLocalNow(),
        }, time);
        var mutant = new ResultMutant
        {
            Handle = "000000000000",
            File = "src/Calc.cs",
            Line = 3,
            Operator = "Comparison",
            Description = ">  ->  >=",
            Original = "x > 10",
            Replacement = "x >= 10",
            Member = "Calc.Big",
            Status = "survived",
        };
        new RunResults
        {
            Totals = new ResultTotals { Survived = 500, Score = 50 },
            Mutants = [.. Enumerable.Range(0, 500).Select(i => mutant with { Handle = $"{i:x12}", Line = i + 1 })],
        }.Write(runDir);

        var (r, _) = await Exchange(Call(1, "list_survivors", """{"group":"survived","limit":3}"""));

        var page = JsonDocument.Parse(ToolText(r["1"]).Text).RootElement;
        await Assert.That(page.GetProperty("guidance").GetString()!).Contains("signal, not a hard rule");
        var group = page.GetProperty("groups")[0];
        await Assert.That(group.GetProperty("total").GetInt32()).IsEqualTo(500);
        await Assert.That(group.GetProperty("items").GetArrayLength()).IsEqualTo(3);
        await Assert.That(group.GetProperty("items")[0].GetProperty("change").GetString()).IsEqualTo(
            "x > 10 → x >= 10");
    }

    [Test]
    public async Task Cancelling_a_run_that_has_ended_says_so()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, new RunStatus
        {
            Id = "20261101-000000-0000",
            Phase = RunPhase.Done,
            Directory = dir,
            Scope = "all types",
            Args = [],
            StartedAt = time.GetLocalNow(),
            Outcome = "completed",
        }, time);

        var (r, _) = await Exchange(Call(1, "cancel_run"));

        var result = JsonDocument.Parse(ToolText(r["1"]).Text).RootElement;
        await Assert.That(result.GetProperty("note").GetString()).IsEqualTo("the run had already ended");
    }
}
