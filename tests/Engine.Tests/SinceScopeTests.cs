using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// --since end to end. The fixture is COPIED to a scratch dir and git-init'ed there —
/// running it in place would resolve the repo root to the mutato repo itself (the
/// fixture lives inside it) and diff against the wrong history. Scratch lives under the
/// system temp root, so the macOS /tmp symlink canonicalization rides along for free.
/// </summary>
public class SinceScopeTests
{
    const string Target = "SinceScope/SinceScope.csproj";
    const string Tests = "SinceScope.Tests/SinceScope.Tests.csproj";

    // The method the tests append to Calc.cs (with a killing test appended too, so the
    // scoped run scores it rather than reporting NoCoverage).
    const string NewMethod = """

        public static class Extra
        {
            public static int Mul(int a, int b)
            {
                return a * b;
            }
        }
        """;

    const string NewTest = """

        public class ExtraTests
        {
            [Fact]
            public void Mul_multiplies() => Assert.Equal(6, SinceScope.Extra.Mul(2, 3));
        }
        """;

    static string SetUpRepo(string testName)
    {
        var dir = Harness.CopyFixture("SinceScope", testName);
        Git(dir, "init", "-b", "main");
        Git(dir, "add", "-A");
        Git(dir, "commit", "-m", "base");
        return dir;
    }

    static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
        foreach (var a in (string[])[
            "-c",
            "user.name=t",
            "-c",
            "user.email=t@t",
            "-c",
            "commit.gpgsign=false",
            .. args
        ])
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)}: {err}");
        }
    }

    /// <summary>Like Harness.Mutate, but cwd = the scratch repo instead of the fixture.</summary>
    static ProcResult Mutate(string dir, params string[] args) => Mutate(dir, null, args);

    static ProcResult Mutate(string dir, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var argv = new List<string> { "exec", Harness.MutateDll };
        argv.AddRange(args);
        argv.Add("--plain");
        return Harness.Run("dotnet", argv, dir, timeoutSec: 420, env);
    }

    static string GitOut(string dir, string rev)
    {
        var run = Harness.Run("git", ["rev-parse", rev], dir, timeoutSec: 60);
        return run.StdOut.Trim();
    }

    static void AppendNewMethod(string dir)
    {
        File.AppendAllText(Path.Combine(dir, "SinceScope", "Calc.cs"), NewMethod);
        File.AppendAllText(Path.Combine(dir, "SinceScope.Tests", "CalcTests.cs"), NewTest);
    }

    [Test]
    public async Task Scoped_run_reports_only_the_changed_lines()
    {
        var dir = SetUpRepo("since-scoped-run");
        AppendNewMethod(dir);
        // Where the appended code landed: everything at or below this line is "changed".
        var newCodeStartsAt = File.ReadAllLines(Path.Combine(dir, "SinceScope", "Calc.cs"))
            .TakeWhile(l => !l.Contains("class Extra")).Count();
        var json = Path.Combine(dir, "report.json");

        var run = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--since", "HEAD", "--json", json, "--no-html");

        await Assert.That(run.TimedOut).IsFalse();
        var rows = Harness.ParseReport(json);
        // Mul's arithmetic mutant is in and killed (its appended test ran)…
        await Assert.That(rows).Contains(r => r.Mutato == "Arithmetic" && r.Status == "Killed");
        // …and every reported mutant sits inside the appended region: nothing from the
        // untouched Add/Sub bodies leaked into the scoped report.
        await Assert.That(rows).IsNotEmpty();
        await Assert.That(rows.All(r => r.Line >= newCodeStartsAt))
            .IsTrue()
            .Because($"mutants below line {newCodeStartsAt} are outside the diff: "
                + string.Join("; ", rows.Where(r => r.Line < newCodeStartsAt)));
        await Assert.That(run.StdOut).Contains("--since HEAD:");
        // The score is the diff's, so the summary and the report both say so.
        await Assert.That(run.StdOut).Contains("  scope     Changed lines only, since HEAD (");
        await Assert.That(DiffIn(json)["label"]!.GetValue<string>()).StartsWith("Changed lines only, since HEAD (");
    }

    /// <summary>One boundary no test checks, among five mutants: 80% is below the break, and still would pass with that
    /// one killed, so the run exits 0 and says why.</summary>
    [Test]
    public async Task One_miss_on_a_diff_is_excused_and_said()
    {
        var dir = SetUpRepo("since-excused-miss");
        File.AppendAllText(Path.Combine(dir, "SinceScope", "Calc.cs"), """

            public static class Discount
            {
                public static int Percent(int items)
                {
                    if (items > 10)
                    {
                        return 20;
                    }
                    return items * 2;
                }
            }
            """);
        File.AppendAllText(Path.Combine(dir, "SinceScope.Tests", "CalcTests.cs"), """

            public class DiscountTests
            {
                [Fact]
                public void Many_items_get_the_most() => Assert.Equal(20, SinceScope.Discount.Percent(11));

                [Fact]
                public void Few_items_get_two_percent_each() => Assert.Equal(6, SinceScope.Discount.Percent(3));
            }
            """);
        var json = Path.Combine(dir, "report.json");

        var run = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--since", "HEAD", "--threshold-break", "99", "--json", json, "--no-html");

        await Assert.That(run.TimedOut).IsFalse();
        await Assert.That(Harness.ParseReport(json).Count(r => r.Status == "Survived")).IsEqualTo(1)
            .Because(run.Merged);
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Merged);
        await Assert.That(run.StdOut).Contains("below break (99%), one miss excused on a diff");
        await Assert.That(DiffIn(json)["breakExcused"]!.GetValue<string>())
            .IsEqualTo("below break (99%), one miss excused on a diff");
    }

    /// <summary>The changed file is excluded, so the build has nothing; the stop says why rather than blaming the
    /// changed lines alone.</summary>
    [Test]
    public async Task A_change_exclude_files_leaves_out_says_so()
    {
        var dir = SetUpRepo("since-excluded");
        AppendNewMethod(dir);

        var run = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--since", "HEAD", "--exclude-files", "Calc.cs", "--no-html");

        await Assert.That(run.TimedOut).IsFalse();
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Merged);
        await Assert.That(run.StdOut).Contains(": 1 file excluded by exclude-files — nothing to mutate")
            .Because(run.Merged);
        await Assert.That(run.StdOut).DoesNotContain("baseline green");
    }

    [Test]
    public async Task Clean_tree_passes_without_building()
    {
        var dir = SetUpRepo("since-clean-tree");
        var json = Path.Combine(dir, "report.json");
        var summary = Path.Combine(Harness.ScratchDir("since-clean-tree-summary"), "summary.md");

        var run = Mutate(dir, new Dictionary<string, string>
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_STEP_SUMMARY"] = summary,
        }, "--project", Target, "--test-project", Tests,
            "--since", "HEAD", "--json", json, "--no-html");

        await Assert.That(run.ExitCode).IsEqualTo(0);
        await Assert.That(run.StdOut).Contains("nothing to mutate");
        // Exited before any build or baseline — the empty-diff check is pre-build.
        await Assert.That(run.StdOut).DoesNotContain("baseline");
        // The empty report is still a well-formed artifact for CI parsers, and says why it is empty.
        await Assert.That(Harness.ParseReport(json)).IsEmpty();
        await Assert.That(DiffIn(json)["nothingToMutate"]!.GetValue<string>()).IsEqualTo("no .cs or .fs changes");
        await Assert.That(File.ReadAllText(summary)).StartsWith("### ⚪ Mutato: nothing to mutate in the diff");
    }

    static JsonNode DiffIn(string json) => JsonNode.Parse(File.ReadAllText(json))!["config"]!["diff"]!;

    /// <summary>A clean tree still checks the selectors: a typo must stop the run, not pass with it.</summary>
    [Test]
    public async Task Clean_tree_still_checks_the_selectors()
    {
        var dir = SetUpRepo("since-clean-selectors");

        var miss = Mutate(dir, "--project", Target, "--test-project", Tests, "--since", "HEAD", "--filter",
            "SinceScope.Clac", "--no-html");
        var hit = Mutate(dir, "--project", Target, "--test-project", Tests, "--since", "HEAD", "--filter",
            "SinceScope.Calc", "--no-html");

        await Assert.That(miss.ExitCode).IsEqualTo(1).Because(miss.Merged);
        await Assert.That(miss.Merged).Contains("--filter entry 'SinceScope.Clac' names no");
        await Assert.That(hit.ExitCode).IsEqualTo(0).Because(hit.Merged);
        await Assert.That(hit.StdOut).Contains("SinceScope.Calc matched, but has no mutants in the changed lines")
            .Because(hit.Merged);
        await Assert.That(hit.StdOut).DoesNotContain("baseline green");
    }

    /// <summary>A GitHub Actions job as mutato sees one: the variables and the event payload, over a checkout two
    /// commits deep of the merge GitHub makes of a pull request.</summary>
    [Test]
    public async Task Since_auto_in_the_config_scopes_a_pull_request_job_to_its_change_and_a_push_to_everything()
    {
        var origin = SetUpRepo("since-auto-origin");
        Git(origin, "checkout", "-b", "feature");
        AppendNewMethod(origin);
        Git(origin, "commit", "-am", "change");
        Git(origin, "checkout", "main");
        File.WriteAllText(Path.Combine(origin, "SinceScope", "Elsewhere.cs"),
            "namespace SinceScope;\npublic static class Elsewhere { public static int Two(int a) { return a + 2; } }\n");
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", "main moved on");
        Git(origin, "merge", "--no-ff", "-m", "merge", "feature");
        var dir = Path.Combine(origin, "..", "since-auto-job");
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
        Git(origin, "clone", "--depth=2", new Uri(origin).AbsoluteUri, dir);
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".mutato"));
        File.WriteAllText(Path.Combine(dir, ".mutato", "config.json"),
            $$"""
             { "projects": ["{{Target}}"], "test-projects": ["{{Tests}}"], "since": "auto" }
             """);
        var payload = Path.Combine(origin, "..", "since-auto-event.json");
        File.WriteAllText(payload, $$"""
            {"pull_request":{"number":7,"head":{"sha":"{{GitOut(origin, "feature")}}"},"base":{"ref":"main"} } }
            """);
        var json = Path.Combine(dir, "report.json");

        Dictionary<string, string> Job(string eventName) => new()
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_EVENT_NAME"] = eventName,
            ["MUTATO_NO_GITHUB_ANNOTATIONS"] = "1",
        };

        var pullRequest = Mutate(dir, new Dictionary<string, string>(Job("pull_request"))
        {
            ["GITHUB_EVENT_PATH"] = payload,
        }, "--json", json, "--no-html");

        await Assert.That(pullRequest.StdOut).Contains(
                $"--since auto: pull request #7 into main, whose merge commit is checked out: comparing with {GitOut(dir, "HEAD^1")[..12]}")
            .Because(pullRequest.Merged);
        var rows = Harness.ParseReport(json);
        await Assert.That(rows).Contains(r => r.Mutato == "Arithmetic" && r.Status == "Killed");
        var newCodeStartsAt = File.ReadAllLines(Path.Combine(dir, "SinceScope", "Calc.cs"))
            .TakeWhile(l => !l.Contains("class Extra")).Count();
        await Assert.That(rows.Where(r => r.Line < newCodeStartsAt)).IsEmpty();

        var push = Mutate(dir, Job("push"), "--json", json, "--no-html");

        await Assert
            .That(push.StdOut)
            .Contains("--since auto: the push event has no pull request")
            .Because(push.Merged);
        await Assert.That(Harness.ParseReport(json).Count).IsGreaterThan(rows.Count);
    }

    [Test]
    public async Task Bad_ref_fails_fast_with_an_actionable_error()
    {
        var dir = SetUpRepo("since-bad-ref");

        var run = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--since", "no-such-ref", "--no-html");

        await Assert.That(run.ExitCode).IsEqualTo(1);
        await Assert.That(run.StdErr).Contains("unknown ref");
        await Assert.That(run.StdOut).DoesNotContain("building");
    }

    /// <summary>
    /// The config file is a second, independent binding of the same input, and a `since` key
    /// that parses into a field nobody reads narrows nothing while the run still looks right.
    /// Both halves run here rather than borrowing
    /// <see cref="Clean_tree_passes_without_building"/> for the must-zero: that one passes
    /// `--since HEAD` on the command line, so it proves the FLAG binds and would stay green
    /// against a key that never reached the run plan. Neither run below passes a scoping
    /// argument at all, so anything that scopes them came through the file. See
    /// <see cref="SelectionSentinelTests"/> for the `filter`/`files` pairs, which live where
    /// a git repo isn't needed.
    /// </summary>
    [Test]
    public async Task Config_file_since_key_binds_the_same_scope_as_the_flag()
    {
        var dir = SetUpRepo("since-config-key");
        Directory.CreateDirectory(Path.Combine(dir, ".mutato"));
        File.WriteAllText(Path.Combine(dir, ".mutato", "config.json"),
            $$"""
             { "projects": ["{{Target}}"], "test-projects": ["{{Tests}}"], "since": "HEAD" }
             """);
        var json = Path.Combine(dir, "report.json");

        // Must-zero, on the committed tree: an unbound key leaves the run unscoped, which
        // builds and scores the whole of Calc.cs instead of stopping pre-build.
        var clean = Mutate(dir, "--json", json, "--no-html");
        await Assert.That(clean.TimedOut).IsFalse();
        await Assert.That(clean.ExitCode).IsEqualTo(0).Because(clean.Merged);
        await Assert.That(clean.StdOut).Contains("nothing to mutate")
            .Because("the `since` key never bound — a clean tree ran as an unscoped run:\n" + clean.Merged);
        await Assert.That(clean.StdOut).DoesNotContain("baseline");
        await Assert.That(Harness.ParseReport(json)).IsEmpty();

        // Positive companion: one method's worth of diff, and only that method is reported.
        AppendNewMethod(dir);
        var newCodeStartsAt = File.ReadAllLines(Path.Combine(dir, "SinceScope", "Calc.cs"))
            .TakeWhile(l => !l.Contains("class Extra")).Count();

        var run = Mutate(dir, "--json", json, "--no-html");

        await Assert.That(run.TimedOut).IsFalse();
        var rows = Harness.ParseReport(json);
        await Assert.That(rows).IsNotEmpty().Because("an unbound key would still report the whole file, "
            + "so an EMPTY report means over-narrowing, not a missing binding:\n" + run.Merged);
        await Assert.That(rows.All(r => r.Line >= newCodeStartsAt))
            .IsTrue()
            .Because($"the `since` key never bound — untouched Add/Sub mutants (below line {newCodeStartsAt}) "
                + "are in the report: " + string.Join("; ", rows.Where(r => r.Line < newCodeStartsAt)));
    }

    [Test]
    public async Task Full_run_after_scoped_run_is_not_served_the_scoped_catalog()
    {
        // The stamp's `since:` line: a scoped run persists a SUBSET catalog; a following full
        // run must not reuse it.
        var dir = SetUpRepo("since-then-full");
        AppendNewMethod(dir);
        var json = Path.Combine(dir, "report.json");

        var scoped = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--since", "HEAD", "--json", json, "--no-html");
        await Assert.That(scoped.TimedOut).IsFalse();
        var scopedRows = Harness.ParseReport(json);

        var full = Mutate(dir, "--project", Target, "--test-project", Tests,
            "--json", json, "--no-html");
        await Assert.That(full.TimedOut).IsFalse();
        var fullRows = Harness.ParseReport(json);

        // The full run sees the untouched methods again (Add/Sub arithmetic mutants).
        await Assert.That(fullRows.Count).IsGreaterThan(scopedRows.Count);
        await Assert.That(fullRows).Contains(r => r.Line < scopedRows.Min(x => x.Line));
    }
}
