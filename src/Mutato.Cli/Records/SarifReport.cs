using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// The run's test gaps as a SARIF 2.1.0 log, for the code-scanning services and editors that read one: a result for
/// each surviving mutant (a warning) and each one no test reaches (a note), under a rule for each operator. Killed
/// mutants, and those the score leaves out, have no result: GitHub shows every result as an alert, whatever its
/// <c>kind</c> or <c>suppressions</c> say.
/// Spec: https://docs.oasis-open.org/sarif/sarif/v2.1.0/sarif-v2.1.0.html
/// </summary>
internal static class SarifReport
{
    private const string SrcRoot = "%SRCROOT%";

    /// <param name="repoRoot">The folder result paths are relative to: the root of the checkout, which is what a
    /// code-scanning service matches them against. A file outside it keeps its absolute URI.</param>
    /// <param name="handles">Each mutant's handle (<see cref="MutantHandles"/>), which names it across runs.</param>
    /// <param name="targetOf">Each mutant's target in a run with several; null with one.</param>
    /// <param name="aborted">The run was stopped, so the log holds only what it had scored.</param>
    /// <param name="noScore">Why the run gives no score. Its verdicts measure nothing, so the log has no results.
    /// </param>
    public static string Build(
        RunOutcome outcome,
        string repoRoot,
        IReadOnlyDictionary<int, string>? handles = null,
        Func<Mutant, string>? targetOf = null,
        DiffScope? diff = null,
        bool aborted = false,
        string? noScore = null)
    {
        var rules = MutationOperators.Categories;
        var ruleIndex = rules.Select((category, i) => (category, i))
            .ToDictionary(x => x.category, x => x.i, StringComparer.Ordinal);
        var locations = new Dictionary<string, (string Uri, bool InRepo)>(StringComparer.Ordinal);

        (string Uri, bool InRepo) Location(string file) => locations.TryGetValue(file, out var known) ? known
            : locations[file] = PathCanon.Within(repoRoot, file) is { } path
                ? (string.Join('/', path.Split('/').Select(Uri.EscapeDataString)), true)
                : (new Uri(Path.GetFullPath(file)).AbsoluteUri, false);

        var results = new JsonArray();
        var gaps = noScore is not null ? []
            : outcome.Survivors
                .Concat(outcome.Catalog.Where(m => !m.IsData && outcome.StatusOf(m) == MutantStatus.NoCoverage))
                .Where(m => m.Source is not null);
        foreach (var (m, (uri, inRepo)) in gaps.Select(m => (m, Location(m.Source!.File)))
            .OrderBy(x => x.Item2.Uri, StringComparer.Ordinal)
            .ThenBy(x => x.m.Source!.StartLine).ThenBy(x => x.m.Source!.StartColumn).ThenBy(x => x.m.Id))
        {
            var s = m.Source!;
            var uncovered = outcome.StatusOf(m) == MutantStatus.NoCoverage;
            var target = targetOf?.Invoke(m);
            var artifact = new JsonObject { ["uri"] = uri };
            if (inRepo)
            {
                artifact["uriBaseId"] = SrcRoot;
            }

            var result = new JsonObject { ["ruleId"] = MutationOperators.Name(m.Operator) };
            if (ruleIndex.TryGetValue(m.Operator, out var index))
            {
                result["ruleIndex"] = index;
            }
            result["level"] = uncovered ? "note" : "warning";
            result["message"] = new JsonObject { ["text"] = Message(m, uncovered) };
            result["locations"] = new JsonArray(new JsonObject
            {
                ["physicalLocation"] = new JsonObject
                {
                    ["artifactLocation"] = artifact,
                    ["region"] = new JsonObject
                    {
                        ["startLine"] = s.StartLine,
                        ["startColumn"] = s.StartColumn,
                        ["endLine"] = s.EndLine,
                        ["endColumn"] = s.EndColumn,
                    },
                },
            });
            var properties = new JsonObject
            {
                ["status"] = ReportSchema.Status(outcome.StatusOf(m)),
                ["change"] = m.Symbol,
            };
            if (m.Replacement is not null)
            {
                // Not a SARIF "fix", which a viewer offers to apply: this is the fault, not its repair.
                properties["replacement"] = m.Replacement;
            }
            if (target is not null)
            {
                properties["target"] = target;
            }
            if (handles?.GetValueOrDefault(m.Id) is { } handle)
            {
                // Left out of primaryLocationLineHash, GitHub's own key: its upload action works that one out, and
                // warns about every result that already has another value there.
                result["partialFingerprints"] = new JsonObject { ["mutantHandle/v1"] = handle };
                properties["handle"] = handle;
            }
            result["properties"] = properties;
            results.Add(result);
        }

        var invocation = new JsonObject { ["executionSuccessful"] = !aborted && noScore is null };
        if (noScore is not null)
        {
            invocation["toolExecutionNotifications"] = Notification("error", $"The run gives no score: {noScore}.");
        }
        else if (aborted)
        {
            invocation["toolExecutionNotifications"] = Notification("warning",
                $"The run was stopped before it ended: {outcome.Pending} of {outcome.Scored} mutants were never scored.");
        }

        var run = new JsonObject
        {
            ["tool"] = new JsonObject
            {
                ["driver"] = new JsonObject
                {
                    ["name"] = "mutato",
                    ["semanticVersion"] = ToolVersion.Current,
                    ["informationUri"] = "https://mutato.dev",
                    ["rules"] = new JsonArray([.. rules.Select(Rule)]),
                },
            },
            ["invocations"] = new JsonArray(invocation),
            ["originalUriBaseIds"] = new JsonObject
            {
                [SrcRoot] = new JsonObject
                {
                    ["uri"] = new Uri(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot)) + "/").AbsoluteUri,
                },
            },
            ["columnKind"] = "utf16CodeUnits",
            ["results"] = results,
            ["properties"] = RunProperties(outcome, diff, noScore),
        };
        return new JsonObject
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(run),
        }.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>An operator as a rule. Its id is the name <c>exclude-operators</c> and disable comments take.</summary>
    private static JsonNode Rule(string category)
    {
        var id = MutationOperators.Name(category);
        var words = id.Replace('-', ' ');
        const string help = "Write a test that fails with the change, or tighten the one that should have noticed it. "
            + "Where no test could tell the two apart, a comment leaves the mutant out (C# only): ";
        var comment = $"// mutation disable once {id} : why";
        return new JsonObject
        {
            ["id"] = id,
            // The spec wants a name that isn't the id over again.
            ["name"] = category + "Mutant",
            ["shortDescription"] = new JsonObject { ["text"] = $"Undetected mutant: {words}" },
            ["fullDescription"] = new JsonObject
            {
                ["text"] = $"Mutato changed this code ({words}) and no test failed: the tests that run it don't check "
                    + "what the change affects, or no test runs it at all.",
            },
            ["helpUri"] = "https://mutato.dev/docs/operators/",
            ["help"] = new JsonObject
            {
                ["text"] = help + comment,
                ["markdown"] = $"{help}\n\n```csharp\n{comment}\n```\n\n"
                    + "See [Mutation operators](https://mutato.dev/docs/operators/).",
            },
            ["defaultConfiguration"] = new JsonObject { ["level"] = "warning" },
            ["properties"] = new JsonObject { ["tags"] = new JsonArray("mutation-testing", "test-gap") },
        };
    }

    /// <summary>One sentence, since GitHub titles the alert with the first. The code goes in as it is: the spec has a
    /// literal brace doubled, but viewers undo that only in a message with arguments.</summary>
    private static string Message(Mutant m, bool uncovered)
    {
        var change = m.Source is { StartLine: var start, EndLine: var end } src && start == end
            && m.Replacement is { } after
            ? $"`{MutantPresenter.Excerpt(src.SpanText)}` "
                + (after.Trim().Length == 0 ? "is removed" : $"becomes `{MutantPresenter.Excerpt(after)}`")
            : $"this code changes: {MutantPresenter.Excerpt(m.Symbol)}";
        var text = (uncovered ? "No test runs this code, so none fails when " : "No test fails when ") + change;
        // "handlers[0](e)" reads as a link in a SARIF message.
        return text.Replace("](", "] (", StringComparison.Ordinal);
    }

    private static JsonArray Notification(string level, string text) => new(new JsonObject
    {
        ["level"] = level,
        ["message"] = new JsonObject { ["text"] = text },
    });

    /// <summary>What the results alone can't say: how many mutants were killed or left out, and the diff a
    /// <c>--since</c> run covers.</summary>
    private static JsonObject RunProperties(RunOutcome outcome, DiffScope? diff, string? noScore)
    {
        var properties = new JsonObject
        {
            ["killed"] = outcome.Killed,
            ["survived"] = outcome.Survived,
            ["noCoverage"] = outcome.NoCoverage,
            ["unverified"] = outcome.Unverified,
            ["unconfirmed"] = outcome.Unconfirmed,
            ["ignored"] = outcome.Disabled.Count,
        };
        if (noScore is null && outcome.Killed + outcome.Survived + outcome.NoCoverage > 0)
        {
            properties["score"] = Math.Round(outcome.Score, 1);
        }
        if (diff is not null)
        {
            properties["diff"] = new JsonObject
            {
                ["label"] = diff.Label,
                ["since"] = diff.Since,
                ["base"] = diff.Base,
            };
        }
        return properties;
    }

    /// <summary>The root of the checkout a run in <paramref name="dir"/> is in, or <paramref name="dir"/> itself
    /// outside git.</summary>
    public static string RootOf(string dir) => HistoryStore.CheckoutRoot(PathCanon.Full(dir)) ?? dir;
}
