using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

/// <summary>
/// The analyzer config options csc hands its source generators, read from the rsp's
/// <c>/analyzerconfig</c> files (MSBuild passes the .editorconfig files and the global configs,
/// its generated one among them, all through that switch). A generator that reads
/// <c>build_property.*</c> (a project's RootNamespace, say, made visible by
/// <c>CompilerVisibleProperty</c>) emits nothing without them, so the in-process compilation
/// would lack every type it generates. The backstop would then judge mutants against error
/// types and pass ones the real csc rejects.
/// <para>Options resolve as csc resolves them: the global section of the merged global configs
/// for <see cref="AnalyzerConfigOptionsProvider.GlobalOptions"/>, and each file's matching
/// sections, by path, for a tree or an additional file. Keyed by path rather than by tree, so the
/// backstop's re-parsed copy of a file gets the same options as the original.</para>
/// <para>csc compiles a rewritten file from obj/…/mutants/, where neither the project's .editorconfig
/// files nor the generated global config's per-file sections reach it, so <see cref="Sections"/>
/// gives each such path back the options its original path has.</para>
/// </summary>
static class AnalyzerConfigs
{
    /// <summary>The provider for <paramref name="paths"/>, or null when none could be read.</summary>
    public static AnalyzerConfigOptionsProvider? Load(IEnumerable<string> paths, Action<string> log)
    {
        var configs = new List<AnalyzerConfig>();
        foreach (var path in paths)
        {
            try
            {
                using var stream = File.OpenRead(path);
                configs.Add(AnalyzerConfig.Parse(SourceText.From(stream), path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log($"[csc-mutato] analyzer config skipped {Path.GetFileName(path)}: {e.Message}");
            }
        }

        return configs.Count == 0 ? null : new Provider(AnalyzerConfigSet.Create(configs, out _));
    }

    /// <summary>Global config sections, one per file in <paramref name="rewritten"/> (original path to the path csc
    /// compiles it from), that hold the options the original path has beyond the global ones. Severity keys stay out:
    /// the mutated compile turns analyzer diagnostics off, and a per-file severity would turn them back on.</summary>
    public static string Sections(AnalyzerConfigOptionsProvider? options, IReadOnlyDictionary<string, string> rewritten)
    {
        if (options is not Provider provider)
        {
            return "";
        }

        var text = new StringBuilder();
        foreach (var (original, written) in rewritten.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            // A global config's section name is the file's full path, read up to the first `]`, `#` or `;`.
            var name = written.Replace('\\', '/');
            if (name.IndexOfAny(['[', ']', '#', ';']) >= 0)
            {
                continue;
            }

            var own = provider.For(original);
            var keys = own.Keys
                .Where(k => !k.EndsWith(".severity", StringComparison.OrdinalIgnoreCase)
                    && !k.StartsWith("dotnet_diagnostic.", StringComparison.OrdinalIgnoreCase)
                    && !k.StartsWith("dotnet_analyzer_diagnostic.", StringComparison.OrdinalIgnoreCase))
                .Where(k => !provider.GlobalOptions.TryGetValue(k, out var global) || global != Value(own, k))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            text.Append('\n').Append('[').Append(name).Append("]\n");
            foreach (var k in keys)
            {
                text.Append(k).Append(" = ").Append(Value(own, k)).Append('\n');
            }
        }

        return text.ToString();

        static string Value(AnalyzerConfigOptions o, string key) => o.TryGetValue(key, out var v) ? v : "";
    }

    private sealed class Provider(AnalyzerConfigSet set) : AnalyzerConfigOptionsProvider
    {
        private readonly ConcurrentDictionary<string, AnalyzerConfigOptions> byPath = new(StringComparer.Ordinal);

        public override AnalyzerConfigOptions GlobalOptions
        {
            get;
        } = new Options(set.GlobalConfigOptions.AnalyzerOptions);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => For(tree.FilePath);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => For(textFile.Path);

        public AnalyzerConfigOptions For(string path) =>
            byPath.GetOrAdd(path, p => new Options(set.GetOptionsForSourcePath(p).AnalyzerOptions));
    }

    private sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override IEnumerable<string> Keys => values.Keys;

        public override bool TryGetValue(
            string key,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) =>
            values.TryGetValue(key, out value);
    }
}
