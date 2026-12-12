using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mutato.Playground.Wasm;

[SupportedOSPlatform("browser")]
public static partial class PlaygroundExports
{
    private const string SnippetPath = "/playground/Snippet.cs";

    private static readonly CSharpParseOptions ParseOpts = new(
        LanguageVersion.Preview,
        preprocessorSymbols: [
            "NET",
            "NET5_0_OR_GREATER",
            "NET6_0_OR_GREATER",
            "NET8_0_OR_GREATER",
            "NET10_0_OR_GREATER",
            "NETCOREAPP2_1_OR_GREATER",
        ]);

    private static readonly SyntaxTree GlobalUsingsTree = CSharpSyntaxTree.ParseText(
        """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """,
        ParseOpts,
        "/playground/obj/GlobalUsings.g.cs");

    private static readonly string MutatoVersion = ReadVersion();
    private static readonly Lazy<SyntaxTree> RuntimeTree = new(BuildRuntimeTree);
    private static IReadOnlyList<MetadataReference> references = [];

    [JSExport]
    public static int LoadReferences(byte[] zipBytes)
    {
        var loaded = new List<MetadataReference>();
        using var stream = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var entryStream = entry.Open();
            using var ms = new MemoryStream((int)entry.Length);
            entryStream.CopyTo(ms);
            loaded.Add(MetadataReference.CreateFromImage(ms.ToArray()));
        }

        references = loaded;
        return loaded.Count;
    }

    [JSExport]
    public static string GetInfo()
    {
        var operators = GatedOperators.All
            .Where(op => GatedOperators.HonouredBy(op, InstrumentationFrontEnd.Csc))
            .Select(op => new OperatorInfoDto(
                GatedOperators.Name(op),
                GatedOperators.Description(op)))
            .ToArray();

        var info = new PlaygroundInfoDto(
            MutatoVersion,
            references.Count,
            operators);

        return JsonSerializer.Serialize(info, PlaygroundJsonContext.Default.PlaygroundInfoDto);
    }

    [JSExport]
    public static string Mutate(string requestJson)
    {
        var sw = Stopwatch.StartNew();
        var request = JsonSerializer.Deserialize(requestJson, PlaygroundJsonContext.Default.MutateRequestDto)
            ?? new MutateRequestDto();

        var code = request.Code ?? string.Empty;
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(code, Encoding.UTF8), ParseOpts, SnippetPath);
        var root = tree.GetRoot();
        var hasTopLevelStatements = root.ChildNodes().OfType<GlobalStatementSyntax>().Any();

        var compileOpts = new CSharpCompilationOptions(
            hasTopLevelStatements ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: request.Nullable ? NullableContextOptions.Enable : NullableContextOptions.Disable,
            allowUnsafe: true,
            deterministic: true,
            concurrentBuild: false);

        var pristine = CSharpCompilation.Create(
            "PlaygroundSnippet",
            [tree, GlobalUsingsTree],
            references,
            compileOpts);

        var diagnostics = pristine.GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Where(d => d.Location.SourceTree == tree || !d.Location.IsInSource)
            .Select(d =>
            {
                var span = d.Location.IsInSource
                    ? d.Location.GetLineSpan()
                    : default;
                return new DiagnosticDto(
                    d.Id,
                    d.Severity == DiagnosticSeverity.Error ? "error" : "warning",
                    d.GetMessage(),
                    span.StartLinePosition.Line + 1,
                    span.StartLinePosition.Character + 1,
                    span.EndLinePosition.Line + 1,
                    span.EndLinePosition.Character + 1);
            })
            .ToArray();

        var hasErrors = diagnostics.Any(d => d.Severity == "error");
        var log = new List<string>();
        var ledger = new RecoveryLedger();
        var pathToTree = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase)
        {
            [SnippetPath] = tree,
        };

        var gatedSet = GatedOperators.Parse(string.Join(",", request.Gated ?? []));
        var rewriteOptions = new RewriteOptions(
            TypeMatches: _ => true,
            Gated: gatedSet,
            NumericLiterals: request.NumericLiterals,
            DataDetail: request.DataDetail,
            Guards: request.Guards,
            IgnoreMethods: request.IgnoreMethods,
            AwaitGuard: request.AwaitGuard,
            TypeInitBrackets: request.TypeInitBrackets);

        var (mutatedTrees, catalog) = RewriteCore.Rewrite(
            pristine,
            [SnippetPath],
            pathToTree,
            ParseOpts,
            rewriteOptions,
            log.Add,
            ledger);

        var runtimeTree = RuntimeTree.Value;
        var backstopDropped = 0;

        if (request.Backstop && mutatedTrees.Count > 0 && !hasErrors)
        {
            backstopDropped = Backstop.Prune(
                pristine,
                mutatedTrees,
                references,
                compileOpts,
                runtimeTree,
                catalog,
                log.Add,
                ledger);
        }

        var recovery = ledger.Build(catalog);
        var rewrittenCode = mutatedTrees.TryGetValue(SnippetPath, out var mutatedTree)
            ? mutatedTree.GetText().ToString()
            : code;

        var mutantDtos = catalog
            .Select(m => new MutantDto(
                m.Id,
                m.DeclaringType,
                m.MethodName,
                m.Category,
                m.Symbol,
                m.Replacement,
                m.StartLine,
                m.StartColumn,
                m.EndLine,
                m.EndColumn,
                m.LineText,
                m.Data,
                m.StaticInit,
                m.Idiom,
                m.LazyInit))
            .ToArray();

        var losses = recovery.Files
            .SelectMany(f => f.Losses)
            .Select(l => new RecoveryLossDto(l.Reason, l.Dropped, l.Reverted, l.Diagnostic))
            .ToArray();

        var excluded = recovery.Excluded
            .Select(e => new RecoveryExclusionDto(e.Reason, e.Kind, e.Count))
            .ToArray();

        sw.Stop();

        var response = new MutateResponseDto(
            MutatoVersion,
            sw.ElapsedMilliseconds,
            hasErrors,
            diagnostics,
            mutantDtos,
            rewrittenCode,
            mutatedTrees.Count > 0,
            new RecoveryDto(
                recovery.Collected,
                recovery.Kept,
                backstopDropped,
                losses,
                excluded),
            log.ToArray());

        return JsonSerializer.Serialize(response, PlaygroundJsonContext.Default.MutateResponseDto);
    }

    private static SyntaxTree BuildRuntimeTree()
    {
        var runtimeRoot = new RuntimeVisibilityRewriter()
            .Visit(CSharpSyntaxTree.ParseText(Injected.Source, ParseOpts).GetRoot())!;
        return CSharpSyntaxTree.ParseText(runtimeRoot.ToFullString(), ParseOpts, "/playground/MutantContext.g.cs");
    }

    private static string ReadVersion()
    {
        var info = typeof(PlaygroundExports).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }

        return typeof(PlaygroundExports).Assembly.GetName().Version?.ToString(3) ?? "dev";
    }
}

internal sealed record OperatorInfoDto(string Name, string Description);

internal sealed record PlaygroundInfoDto(
    string Version,
    int ReferenceCount,
    OperatorInfoDto[] GatedOperators);

internal sealed record MutateRequestDto(
    string? Code = null,
    string[]? Gated = null,
    bool NumericLiterals = false,
    bool DataDetail = false,
    bool Guards = true,
    bool AwaitGuard = true,
    bool TypeInitBrackets = true,
    bool Backstop = true,
    bool Nullable = true,
    string[]? IgnoreMethods = null);

internal sealed record DiagnosticDto(
    string Id,
    string Severity,
    string Message,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn);

internal sealed record MutantDto(
    int Id,
    string DeclaringType,
    string MethodName,
    string Category,
    string Symbol,
    string Replacement,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string LineText,
    bool Data,
    bool StaticInit,
    string? Idiom,
    bool LazyInit);

internal sealed record RecoveryLossDto(
    string Reason,
    int Dropped,
    bool Reverted,
    string Diagnostic);

internal sealed record RecoveryExclusionDto(
    string Reason,
    string Kind,
    int Count);

internal sealed record RecoveryDto(
    int Collected,
    int Kept,
    int BackstopDropped,
    RecoveryLossDto[] Losses,
    RecoveryExclusionDto[] Excluded);

internal sealed record MutateResponseDto(
    string MutatoVersion,
    long ElapsedMs,
    bool HasCompileErrors,
    DiagnosticDto[] Diagnostics,
    MutantDto[] Mutants,
    string RewrittenCode,
    bool WasRewritten,
    RecoveryDto Recovery,
    string[] Log);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PlaygroundInfoDto))]
[JsonSerializable(typeof(MutateRequestDto))]
[JsonSerializable(typeof(MutateResponseDto))]
internal sealed partial class PlaygroundJsonContext : JsonSerializerContext;
