using System.Globalization;
using System.Text.Json;
using Xunit.Runner.Common;
using Xunit.Sdk;

namespace Mutato;

/// <summary>
/// An xUnit v3 suite's runner settings as its own Microsoft.Testing.Platform entry point loads them (#679): the
/// suite's xunit.runner.json first, then the <c>"xUnit"</c> section of <c>&lt;assembly&gt;.testconfig.json</c> over
/// it, key by key. A suite on MTP keeps its settings in testconfig.json (Humanizer pins
/// <c>parallelizeTestCollections: false</c> there), so a host that read only xunit.runner.json ran its collections in
/// parallel and the baseline went red.
/// <para>
/// A port of xUnit's <c>Xunit.MicrosoftTestingPlatform.TestConfig.Parse</c> (src/common/MicrosoftTestingPlatform),
/// which reads MTP's <c>IConfiguration</c>, over MTP's JSON configuration provider: the file MTP loads without
/// <c>--config-file</c> is the test application's name with <c>.testconfig.json</c>, keys are case-insensitive,
/// comments and trailing commas are allowed, and every value reaches xUnit as a string. The 3.x host compiles this
/// against xUnit 3.2.2 (the version it binds), the 4.x driver against 4.x with <c>MUTATO_XUNIT4</c>, where 4.x's reader
/// differs.
/// </para>
/// </summary>
internal static class XunitTestConfig
{
    /// <summary>The file MTP reads beside the test application when no <c>--config-file</c> is given.</summary>
    public static string PathFor(string testDll) =>
        Path.Combine(Path.GetDirectoryName(testDll)!, Path.GetFileNameWithoutExtension(testDll) + ".testconfig.json");

    /// <summary>Load <paramref name="testDll"/>'s settings into <paramref name="config"/> in xUnit's MTP order.</summary>
    public static void Load(TestAssemblyConfiguration config, string testDll)
    {
        ConfigReader_Json.Load(config, testDll);
        var path = PathFor(testDll);
        if (File.Exists(path))
        {
            Apply(config, Read(path));
        }
    }

    /// <summary>The scalar values of <paramref name="path"/>, flattened to MTP configuration keys
    /// (<c>xUnit:parallelizeTestCollections</c>). A file MTP would refuse (bad JSON, a duplicate key) stops the run
    /// here too, since the suite's own runner would not start on it either.</summary>
    internal static Dictionary<string, string?> Read(string path)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException($"the top-level element is {doc.RootElement.ValueKind}, not an object");
            }
            Flatten(doc.RootElement, null, values, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            throw new InvalidOperationException(
                $"cannot read the suite's Microsoft.Testing.Platform settings in {path}: {e.Message}", e);
        }
        return values;
    }

    /// <param name="properties">Every property path seen so far. MTP refuses a path that appears twice in any case
    /// (two <c>"xUnit"</c> sections, say) before it looks inside either.</param>
    private static void Flatten(JsonElement element, string? prefix, Dictionary<string, string?> values,
        HashSet<string> properties)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var path = prefix is null ? property.Name : prefix + ":" + property.Name;
                    if (!properties.Add(path))
                    {
                        throw new FormatException($"the key '{path}' is duplicated");
                    }
                    Flatten(property.Value, path, values, properties);
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, prefix + ":" + index.ToString(CultureInfo.InvariantCulture), values, properties);
                    index++;
                }
                break;
            default:
                // MTP stores JsonElement.ToString(): a string's text, a number's or a boolean's literal, "" for null.
                if (!values.TryAdd(prefix!, element.ToString()))
                {
                    throw new FormatException($"the key '{prefix}' is duplicated");
                }
                break;
        }
    }

    /// <summary>xUnit's <c>TestConfig.Parse</c>: each key it knows, parsed as it parses it, over what is already
    /// in <paramref name="config"/>. A value it would not parse leaves the setting alone.</summary>
    internal static void Apply(TestAssemblyConfiguration config, IReadOnlyDictionary<string, string?> values)
    {
        string? Get(string key) => values.GetValueOrDefault("xUnit:" + key);

        if (int.TryParse(Get("assertEquivalentMaxDepth"), out var assertEquivalentMaxDepth)
            && assertEquivalentMaxDepth >= 1)
        {
            config.AssertEquivalentMaxDepth = assertEquivalentMaxDepth;
        }

        if (Get("culture") is { } culture)
        {
            config.Culture = culture.ToUpperInvariant() switch
            {
                "DEFAULT" => null,
                "INVARIANT" => "",
                _ => culture,
            };
        }

        if (TryParseBool(Get("diagnosticMessages"), out var diagnosticMessages))
        {
            config.DiagnosticMessages = diagnosticMessages;
        }

        if (Enum.TryParse<ExplicitOption>(Get("explicit"), ignoreCase: true, out var @explicit))
        {
            config.ExplicitOption = @explicit;
        }

        if (TryParseBool(Get("failSkips"), out var failSkips))
        {
            config.FailSkips = failSkips;
        }

        if (TryParseBool(Get("failWarns"), out var failWarns))
        {
            config.FailTestsWithWarnings = failWarns;
        }

        if (TryParseBool(Get("internalDiagnosticMessages"), out var internalDiagnosticMessages))
        {
            config.InternalDiagnosticMessages = internalDiagnosticMessages;
        }

        if (int.TryParse(Get("longRunningTestSeconds"), out var longRunningTestSeconds) && longRunningTestSeconds >= 1)
        {
            config.LongRunningTestSeconds = longRunningTestSeconds;
        }

        if (Get("maxParallelThreads") is { } maxParallelThreads)
        {
            var multiplier = 0m;
            switch (maxParallelThreads.ToUpperInvariant())
            {
                case "DEFAULT":
                case "0":
                    config.MaxParallelThreads = null;
                    break;
                case "UNLIMITED":
                case "-1":
                    config.MaxParallelThreads = -1;
                    break;
                default:
                    var match = ConfigUtility.MultiplierStyleMaxParallelThreadsRegex.Match(maxParallelThreads);
                    // Invariant, with ',' read as '.', so a suite reads the same in any locale.
                    var isMultiplier = match.Success
                        && decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out multiplier);
#if MUTATO_XUNIT4
                    // 4.x rejects a zero multiplier and never rounds a non-zero one down to 0 ("default").
                    isMultiplier &= multiplier > 0;
                    var multiplied = Math.Max(1, (int)(multiplier * Environment.ProcessorCount));
#else
                    var multiplied = (int)(multiplier * Environment.ProcessorCount);
#endif
                    if (isMultiplier)
                    {
                        config.MaxParallelThreads = multiplied;
                    }
                    else if (int.TryParse(maxParallelThreads, out var threads) && threads >= -1)
                    {
                        config.MaxParallelThreads = threads;
                    }
                    break;
            }
        }

        if (Enum.TryParse<TestMethodDisplay>(Get("methodDisplay"), ignoreCase: true, out var methodDisplay))
        {
            config.MethodDisplay = methodDisplay;
        }

        if (Enum.TryParse<TestMethodDisplayOptions>(Get("methodDisplayOptions"), ignoreCase: true,
                out var methodDisplayOptions))
        {
            config.MethodDisplayOptions = methodDisplayOptions;
        }

        if (Enum.TryParse<ParallelAlgorithm>(Get("parallelAlgorithm"), ignoreCase: true, out var parallelAlgorithm))
        {
            config.ParallelAlgorithm = parallelAlgorithm;
        }

#if MUTATO_XUNIT4
        if (Enum.TryParse<ParallelMode>(Get("parallelMode"), ignoreCase: true, out var parallelMode))
        {
            config.ParallelMode = parallelMode;
        }

        // 4.x: the older key only decides when nothing has set the mode, xunit.runner.json included.
        if (TryParseBool(Get("parallelizeTestCollections"), out var parallelizeTestCollections))
        {
            config.ParallelMode ??= parallelizeTestCollections ? ParallelMode.Collections : ParallelMode.None;
        }
#else
        if (TryParseBool(Get("parallelizeTestCollections"), out var parallelizeTestCollections))
        {
            config.ParallelizeTestCollections = parallelizeTestCollections;
        }
#endif

        if (TryParseBool(Get("preEnumerateTheories"), out var preEnumerateTheories))
        {
            config.PreEnumerateTheories = preEnumerateTheories;
        }

        if (int.TryParse(Get("printMaxEnumerableLength"), out var printMaxEnumerableLength)
            && printMaxEnumerableLength >= 0)
        {
            config.PrintMaxEnumerableLength = printMaxEnumerableLength;
        }

        if (int.TryParse(Get("printMaxObjectDepth"), out var printMaxObjectDepth) && printMaxObjectDepth >= 0)
        {
            config.PrintMaxObjectDepth = printMaxObjectDepth;
        }

        if (int.TryParse(Get("printMaxObjectMemberCount"), out var printMaxObjectMemberCount)
            && printMaxObjectMemberCount >= 0)
        {
            config.PrintMaxObjectMemberCount = printMaxObjectMemberCount;
        }

        if (int.TryParse(Get("printMaxStringLength"), out var printMaxStringLength) && printMaxStringLength >= 0)
        {
            config.PrintMaxStringLength = printMaxStringLength;
        }

        if (int.TryParse(Get("seed"), NumberStyles.None, NumberFormatInfo.CurrentInfo, out var seed))
        {
            config.Seed = seed;
        }

#if MUTATO_XUNIT4
        if (int.TryParse(Get("shutdownForegroundThreadWaitSeconds"), out var shutdownWait) && shutdownWait > 0)
        {
            config.ShutdownForegroundThreadWaitSeconds = shutdownWait;
        }
#endif

        if (TryParseBool(Get("showLiveOutput"), out var showLiveOutput))
        {
            config.ShowLiveOutput = showLiveOutput;
        }

        if (TryParseBool(Get("stopOnFail"), out var stopOnFail))
        {
            config.StopOnFail = stopOnFail;
        }

#if MUTATO_XUNIT4
        if (TryParseBool(Get("synchronousReporting"), out var synchronousReporting))
        {
            config.SynchronousMessageReporting = synchronousReporting;
        }
#endif
    }

    private static bool TryParseBool(string? value, out bool result)
    {
        bool? parsed = value?.ToUpperInvariant() switch
        {
            "ON" or "TRUE" or "1" => true,
            "OFF" or "FALSE" or "0" => false,
            _ => null,
        };
        result = parsed ?? false;
        return parsed is not null;
    }
}
