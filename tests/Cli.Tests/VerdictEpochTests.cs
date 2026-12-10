using System.Reflection;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The verdict epoch: the history's reuse gates compare it instead of the build version, so a new build of
/// mutato keeps what the last one learned unless a change that can move a verdict bumped it; and the guard that makes
/// such a change say so.
/// </summary>
public class VerdictEpochTests
{
    private const string Host = "xunit";
    private const string Setup = "tests=T.csproj;tf=;configuration=Debug";

    /// <summary>What another build of mutato wrote: the history keeps no more of the engine than this.</summary>
    private static HistorySource WrittenUnder(string engine) => new("abc123", engine, Host, 5, Setup: Setup);

    /// <summary>The engine an earlier build stored, before the epoch: its informational version, commit and all.</summary>
    private const string BuildVersion = "0.1.0-alpha.g8bd5efda0+8bd5efda05197e4bc9baaeae9a1af62d91c92de2";

    public static IEnumerable<string> OtherEngines() =>
        [$"epoch-{VerdictEpoch.Value + 1}", $"epoch-{VerdictEpoch.Value - 1}", BuildVersion];

    [Test]
    public async Task The_engine_is_the_epoch_and_not_the_build()
    {
        var build = typeof(VerdictEpoch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;
        await Assert.That(VerdictEpoch.Engine).IsEqualTo($"epoch-{VerdictEpoch.Value}");
        await Assert.That(VerdictEpoch.Engine).DoesNotContain(build);
    }

    [Test]
    public async Task An_entry_another_build_wrote_under_the_same_epoch_is_reused()
    {
        var h = new RunHistory();
        var source = WrittenUnder($"epoch-{VerdictEpoch.Value}");
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Source: source);
        var kill = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1,
            Streak: 2, Source: source);
        var mark = RunHistory.FirstTouchKey(5, "M");

        await Assert.That(h.CanReuse(survivor, 1, HistoryRoute.Warm, Host, 5, setup: Setup)).IsTrue();
        await Assert.That(h.CanTrustKill(kill, 1, HistoryRoute.Warm, Host, 5, Setup)).IsTrue();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.Warm, Host, Setup)).IsTrue();
        await Assert.That(RunHistory.KilledLastRun(kill, 1, HistoryRoute.Warm, 1, 5, Host, Setup)).IsTrue();
        await Assert.That(RunHistory.MarkedFirstTouch(kill with { FirstTouch = mark }, mark, Host, Setup)).IsTrue();
        await Assert.That(RecheckMemory.Skippable(Rechecked($"epoch-{VerdictEpoch.Value}"), 0xB01D,
            VerdictEpoch.Engine, Host, Setup, RunHistory.Today(TimeProvider.System))).IsNotNull();
    }

    [Test]
    [MethodDataSource(nameof(OtherEngines))]
    public async Task An_entry_written_under_another_epoch_is_not(string engine)
    {
        var h = new RunHistory();
        var source = WrittenUnder(engine);
        var survivor = new HistoryEntry(HistoryVerdict.Survived, Route: HistoryRoute.Warm, Covering: 1, Source: source);
        var kill = new HistoryEntry(HistoryVerdict.Killed, Killer: 3, Route: HistoryRoute.Warm, Covering: 1,
            Streak: 2, Source: source);
        var mark = RunHistory.FirstTouchKey(5, "M");

        await Assert.That(h.CanReuse(survivor, 1, HistoryRoute.Warm, Host, 5, setup: Setup)).IsFalse();
        await Assert.That(h.CanTrustKill(kill, 1, HistoryRoute.Warm, Host, 5, Setup)).IsFalse();
        await Assert.That(RunHistory.SurvivedLastRun(survivor, 1, HistoryRoute.Warm, Host, Setup)).IsFalse();
        await Assert.That(RunHistory.KilledLastRun(kill, 1, HistoryRoute.Warm, 1, 5, Host, Setup)).IsFalse();
        await Assert.That(RunHistory.MarkedFirstTouch(kill with { FirstTouch = mark }, mark, Host, Setup)).IsFalse();
        await Assert.That(RecheckMemory.Skippable(Rechecked(engine), 0xB01D, VerdictEpoch.Engine, Host, Setup,
            RunHistory.Today(TimeProvider.System))).IsNull();
    }

    /// <summary>A history whose recheck record for build 0xB01D, written under <paramref name="engine"/>, has two clean
    /// passes: enough to skip the pass under the same key.</summary>
    private static RunHistory Rechecked(string engine)
    {
        var h = new RunHistory();
        for (var i = 0; i < 2; i++)
        {
            h = h.Next(new Dictionary<ulong, HistoryEntry>(), WrittenUnder(engine), RunHistory.Today(
                TimeProvider.System),
                [
                    new SuiteObservation(
                        new RecheckObservation(0xB01D, engine, Host, Setup, RecheckAnswer.Clean, []),
                        null)
                ]);
        }
        return h;
    }

    /// <summary>The guard itself. When this fails, the source that can change a verdict for an unchanged mutant has
    /// changed: see the message.</summary>
    [Test]
    public async Task The_source_that_decides_verdicts_matches_its_pin()
    {
        var hash = VerdictSource.Hash(VerdictSource.RepoRoot, VerdictSource.Scope);
        if (Failure(VerdictEpoch.SourcePin, hash) is { } failure)
        {
            Assert.Fail(failure);
        }
        await Assert.That(hash).IsEqualTo(VerdictEpoch.SourcePin);
    }

    /// <summary>What the guard says when <paramref name="hash"/> no longer matches <paramref name="pin"/>; null when it
    /// does.</summary>
    internal static string? Failure(string pin, string hash) => pin == hash
        ? null
        : $"""
           The source that decides a mutant's verdict has changed since VerdictEpoch.SourcePin was set (#668).
           The files are listed in tests/Cli.Tests/VerdictSource.cs; comments and layout don't count.

           In src/Mutato.Cli/History/VerdictEpoch.cs:
           - if this change can alter the verdict of a mutant whose key it leaves alone (a guard, a host, a budget,
             the code the rewriter emits around a mutant, how a kill or a hang is classified):
                 Value = {VerdictEpoch.Value + 1} and SourcePin = "{hash}"
           - if it can't (a refactor, a rename, a log line):
                 SourcePin = "{hash}"
           A bump makes every user's next run reuse nothing; a missed one reuses verdicts this build would not reach.
           """;

    [Test]
    public async Task The_guard_fails_on_a_changed_line_in_scope_and_passes_once_the_pin_is_updated()
    {
        using var repo = new Repo();
        var pin = repo.Hash();

        repo.Write("src/Guarded/Budget.cs", "class Budget { int Limit => 4 * 2; }");
        var changed = repo.Hash();
        await Assert.That(changed).IsNotEqualTo(pin);
        await Assert.That(Failure(pin, changed)).Contains($"SourcePin = \"{changed}\"");
        await Assert.That(Failure(changed, repo.Hash())).IsNull();
    }

    [Test]
    public async Task Comments_and_layout_leave_the_hash_alone()
    {
        using var repo = new Repo();
        var pin = repo.Hash();

        // Curb's braces and block bodies, CRLF line endings.
        repo.Write("src/Guarded/Budget.cs", """
                                            // How long a mutant may run.
                                            class Budget
                                            {
                                                /// <summary>Four times its tests.</summary>
                                                int Limit { get { return 4 * 1; } } /* tight */

                                                void Arm(bool on)
                                                {
                                                    if (on)
                                                    {
                                                        Run();
                                                    }
                                                }
                                            }
                                            """.ReplaceLineEndings(
            "\r\n"));
        // Fantomas's list layout, leading bar and attribute placement.
        repo.Write("src/Guarded/Emit.fs", """
                                          module Emit
                                          // the arms
                                          let arms =
                                              [ "a"
                                                "b c" ] (* nested (* comment *) *)
                                          let times = (*) 2

                                          let pick x =
                                              match x with
                                              | null -> ""
                                              | v -> v

                                          let [<Literal>] Max = 4
                                          let [<Obsolete("x y")>] Old = 1
                                          """);
        repo.Write("src/Guarded/Guarded.csproj", """
                                                 <Project Sdk="Microsoft.NET.Sdk">
                                                   <!-- the runtime -->
                                                   <PropertyGroup>
                                                     <Nullable>enable</Nullable>
                                                   </PropertyGroup>
                                                 </Project>
                                                 """);
        await Assert.That(repo.Hash()).IsEqualTo(pin);
    }

    [Test]
    [Arguments("src/Guarded/Emit.fs", "module Emit\nlet arms = [ \"a\"; \"bc\" ]\nlet times = (*) 2\n")]
    [Arguments("src/Guarded/Emit.fs", "module Emit\nlet arms = [ \"a\"; \"b c\" ]\nlet times = (*) 3\n")]
    [Arguments("src/Guarded/Budget.cs", "class Budget\n{\n#if NET10_0\n    int Limit => 4 * 1;\n#else\n    int Limit => 5;\n#endif\n}\n")]
    [Arguments("src/Guarded/Guarded.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Nullable>disable</Nullable></PropertyGroup></Project>")]
    public async Task A_change_to_code_a_string_or_a_project_file_moves_it(string path, string text)
    {
        using var repo = new Repo();
        var pin = repo.Hash();
        repo.Write(path, text);
        await Assert.That(repo.Hash()).IsNotEqualTo(pin);
    }

    /// <summary>Edits the normalising must not take for layout: code an <c>#if</c> turns off, a string in it, a lambda
    /// that stops returning its call (another overload), an F# application that becomes a name, and an F# string that
    /// holds what an attribute move looks like.</summary>
    [Test]
    [Arguments("src/Guarded/Budget.cs", "class B\n{\n#if NEVER\n    int Limit => 4;\n#endif\n}\n",
        "class B\n{\n#if NEVER\n    int Limit => 5;\n#endif\n}\n")]
    [Arguments("src/Guarded/Budget.cs", "class B\n{\n#if NEVER\n    string S => \"a b\";\n#endif\n}\n",
        "class B\n{\n#if NEVER\n    string S => \"ab\";\n#endif\n}\n")]
    [Arguments("src/Guarded/Budget.cs", "class B { void M() => Score(() => { Probe(); }); }",
        "class B { void M() => Score(() => { return Probe(); }); }")]
    [Arguments("src/Guarded/Budget.cs", "class B { void M() => Score(x => { Probe(x); }); }",
        "class B { void M() => Score(x => { return Probe(x); }); }")]
    [Arguments("src/Guarded/Budget.cs", "class B\n{\n    int P\n    {\n#if FEATURE\n        get => 1;\n#else\n        get => 2;\n#endif\n    }\n}\n",
        "class B\n{\n    int P\n    {\n#if FEATURE\n        get => 3;\n#else\n        get => 2;\n#endif\n    }\n}\n")]
    [Arguments("src/Guarded/Budget.cs", "class B\n{\n    int M()\n    {\n#if FEATURE\n        return 1;\n#endif\n        return 2;\n    }\n}\n",
        "class B\n{\n    int M()\n    {\n#if FEATURE\n        return 3;\n#endif\n        return 2;\n    }\n}\n")]
    [Arguments("src/Guarded/Emit.fs", "let r = a - b\n", "let r = a -b\n")]
    [Arguments("src/Guarded/Emit.fs", "let r = f (x) - 1\n", "let r = f (x) -1\n")]
    [Arguments("src/Guarded/Emit.fs", "let f x = x + 1\nlet fx = 0\nlet x = 1\nlet budget = f x\n",
        "let f x = x + 1\nlet fx = 0\nlet x = 1\nlet budget = fx\n")]
    [Arguments("src/Guarded/Emit.fs", "let s = \"let[<A>]x\"\n", "let s = \"[<A>] letx\"\n")]
    public async Task A_change_that_looks_like_layout_but_is_not_moves_it(string path, string before, string after)
    {
        using var repo = new Repo();
        repo.Write(path, before);
        var pin = repo.Hash();
        repo.Write(path, after);
        await Assert.That(repo.Hash()).IsNotEqualTo(pin);
    }

    [Test]
    public async Task A_file_outside_the_scope_or_in_obj_changes_nothing_and_a_named_file_that_is_gone_fails()
    {
        using var repo = new Repo();
        var pin = repo.Hash();
        repo.Write("src/Ui/Card.cs", "class Card { }");
        repo.Write("src/Guarded/obj/Generated.cs", "class Generated { }");
        await Assert.That(repo.Hash()).IsEqualTo(pin);

        File.Delete(Path.Combine(repo.Root, "src/Shared/Request.cs"));
        await Assert.That(() => repo.Hash()).Throws<FileNotFoundException>();
    }

    /// <summary>A small repo with a guarded folder, a guarded file and a folder outside the scope.</summary>
    private sealed class Repo : IDisposable
    {
        private static readonly string[] Scope = ["src/Guarded/", "src/Shared/Request.cs"];

        public string Root
        {
            get;
        } = Directory.CreateTempSubdirectory("verdict-guard-").FullName;

        public Repo()
        {
            Write("src/Guarded/Budget.cs",
                "class Budget\n{\n    int Limit => 4 * 1;\n    void Arm(bool on) { if (on) Run(); }\n}\n");
            Write("src/Guarded/Emit.fs", """
                                         module Emit
                                         let arms = [ "a"; "b c" ]
                                         let times = (*) 2
                                         let pick x = match x with null -> "" | v -> v
                                         [<Literal>]
                                         let Max = 4
                                         [<Obsolete("x y")>]
                                         let Old = 1
                                         """);
            Write("src/Guarded/Guarded.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>");
            Write("src/Shared/Request.cs", "record Request(string Path);");
        }

        public void Write(string path, string text)
        {
            var full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public string Hash() => VerdictSource.Hash(Root, Scope);

        public void Dispose() => Directory.Delete(Root, true);
    }
}
