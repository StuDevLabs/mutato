using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Setup;

internal sealed record MSTestConfiguration(
    string TestConfig, string? RunSettings, string? SourceRunSettings, string? InlineSettingsHash, string? Filter,
    IReadOnlyDictionary<string, string> EnvironmentVariables, int? MinimumExpectedTests,
    IReadOnlyList<string> DroppedOptions)
{
    /// <summary>The testconfig.json command-line options a worker keeps: the platform's own that change neither which
    /// tests run nor what an exit code means, and MSTest's. Every other one belongs to an extension the worker doesn't
    /// load (TRX, coverage, dumps, retry), and MTP would refuse it; filter, settings and the test-count limits are
    /// taken out and handled apart.</summary>
    private static readonly HashSet<string> KeptOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "test-parameter",
        "results-directory",
        "no-banner",
        "diagnostic",
        "diagnostic-file-prefix",
        "diagnostic-output-directory",
        "diagnostic-verbosity",
        "diagnostic-synchronous-write"
    };

    private const string InlineSettingsVariable = "TESTINGPLATFORM_EXPERIMENTAL_VSTEST_RUNSETTINGS";
    private const string SettingsFileVariable = "TESTINGPLATFORM_VSTESTBRIDGE_RUNSETTINGS_FILE";

    public static MSTestConfiguration Prepare(string tests, string? projectSettings, TestSelection? selection)
    {
        var sourceConfig = Path.ChangeExtension(tests, ".testconfig.json");
        var config = File.Exists(sourceConfig)
            ? JsonNode.Parse(File.ReadAllText(sourceConfig), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new FormatException($"Expected an object in {sourceConfig}.")
            : new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        var options = config["commandLineOptions"]?.AsObject();
        var settings = projectSettings ?? OptionValue(options?["settings"]);
        var inline = settings is null ? Environment.GetEnvironmentVariable(InlineSettingsVariable) : null;
        if (settings is null && string.IsNullOrEmpty(inline))
        {
            settings = Environment.GetEnvironmentVariable(SettingsFileVariable);
        }

        XDocument? xml = null;
        if (!string.IsNullOrEmpty(settings))
        {
            settings = Path.GetFullPath(settings, Path.GetDirectoryName(tests)!);
            xml = XDocument.Load(settings);
        }
        else if (!string.IsNullOrEmpty(inline))
        {
            xml = XDocument.Parse(inline);
        }

        // MTP normally relaunches the test app to apply these variables. Supply them before the worker starts
        // instead: the new process must retain the agent, instrumented target and result stream.
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (config["environmentVariables"] is { } variables)
        {
            foreach (var (name, value) in variables.AsObject())
            {
                AddVariable(name, value is JsonValue scalar ? scalar.ToString()
                    : throw new FormatException("Expected a scalar testconfig.json environment variable."));
            }
            config.Remove("environmentVariables");
        }

        string? stagedSettings = null;
        if (xml is not null)
        {
            var root = xml.Element("RunSettings") ?? throw new FormatException("Expected a RunSettings root element.");
            var runConfiguration = root.Element("RunConfiguration");
            if (runConfiguration is null)
            {
                runConfiguration = new XElement("RunConfiguration");
                root.Add(runConfiguration);
            }
            if (runConfiguration.Element("EnvironmentVariables") is { } elements)
            {
                foreach (var variable in elements.Elements())
                {
                    AddVariable(variable.Name.ToString(), variable.Value);
                }
                elements.Remove();
            }
            runConfiguration.SetElementValue("DisableParallelization", "true");
            stagedSettings = RunTemp.Current.NewFile("mstest-runsettings");
            xml.Save(stagedSettings);
        }

        // MSTest uses the XML switch when there is no JSON mstest section. Adding one for an XML-only suite
        // would make its native runner treat the two configurations as conflicting.
        if (xml is null || config["mstest"] is not null)
        {
            var mstest = ObjectAt(config, "mstest");
            ObjectAt(mstest, "parallelism")["enabled"] = false;
        }

        var filter = OptionValue(options?["filter"]);
        if (selection?.MSTestClassFilter(TestSelection.CandidateClasses(tests)) is { } classes)
        {
            filter = string.IsNullOrEmpty(filter) ? classes : $"({filter})&({classes})";
        }

        // A floor on the tests a run executes holds for the whole suite, never for a rerun of a few: the baseline
        // checks it (when it runs the whole suite), the workers' runs don't.
        int? minimum = null;
        if (options?["minimum-expected-tests"] is { } floor)
        {
            minimum = int.TryParse(OptionValue(floor), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 0
                ? n
                : throw new FormatException(
                    $"minimum-expected-tests must be a whole number of tests, not {floor.ToJsonString()}.");
        }
        options?.Remove("filter");
        options?.Remove("settings");
        options?.Remove("minimum-expected-tests");
        // The native failure limit sets process-wide adapter state that would stop later warm runs.
        options?.Remove("maximum-failed-tests");
        var dropped = new List<string>();
        foreach (var name in options?.Select(o => o.Key).Where(k => !KeptOptions.Contains(k)).ToList() ?? [])
        {
            dropped.Add(name);
            options!.Remove(name);
        }

        var stagedConfig = RunTemp.Current.NewFile("mstest-testconfig");
        File.WriteAllText(stagedConfig, config.ToJsonString());
        return new MSTestConfiguration(stagedConfig, stagedSettings, settings,
            string.IsNullOrEmpty(inline) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inline))),
            filter, environment, minimum, dropped);

        void AddVariable(string name, string value)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(['=', '\0']) >= 0
                || name.StartsWith(EnvKnobs.Prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("MUTANT_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException(
                    $"The test settings cannot set environment variable '{name}' in a Mutato worker.");
            }
            environment[name] = value;
        }
    }

    private static JsonObject ObjectAt(JsonObject parent, string key)
    {
        if (parent[key] is null)
        {
            parent[key] = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        }
        return parent[key]!.AsObject();
    }

    private static string? OptionValue(JsonNode? node) =>
        (node is JsonArray { Count: 1 } values ? values[0] : node) switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            JsonValue value => value.ToJsonString(),
            var other => other.GetValue<string>(),
        };
}
