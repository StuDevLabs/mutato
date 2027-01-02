using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mutato.Gui.Model;

/// <summary>One line of the feed: when it happened (milliseconds since <c>hello</c>) and what.</summary>
public readonly record struct FeedLine(double Ms, FeedEvent Event);

public enum MutantStatus
{
    Pending,
    Killed,
    Survived,
    NoCoverage,
    Timeout,
    CompileError,

    /// <summary>A status a newer writer knows and this reader doesn't: shown as pending.</summary>
    Unknown,
}

public enum PhaseState
{
    Start,
    Done,
    Failed,
    Unknown,
}

public enum Route
{
    Warm,
    Cold,
    Unknown,
}

public enum WarmState
{
    Start,
    Done,
    Requeue,
    Unknown,
}

public enum ColdState
{
    Queue,
    Start,
    Suite,
    Done,
    Unknown,
}

public static class MutantStatusExtensions
{
    extension(MutantStatus status)
    {
        /// <summary>Whether this is a verdict rather than "not decided yet".</summary>
        public bool IsFinal => status is not (MutantStatus.Pending or MutantStatus.Unknown);

        public string Label => status switch
        {
            MutantStatus.Killed => "killed",
            MutantStatus.Survived => "survived",
            MutantStatus.NoCoverage => "no coverage",
            MutantStatus.Timeout => "timeout",
            MutantStatus.CompileError => "compile error",
            _ => "pending",
        };
    }
}

/// <summary>A stretch of source: 1-based lines and UTF-16 columns, the end column exclusive.</summary>
[JsonConverter(typeof(SourceSpanConverter))]
public readonly record struct SourceSpan(int StartLine, int StartColumn, int EndLine, int EndColumn);

public abstract record FeedEvent;

/// <summary>An event this reader doesn't know: the writer may add them freely.</summary>
public sealed record UnknownEvent : FeedEvent
{
    public static UnknownEvent Instance
    {
        get;
    } = new();
}

public sealed record HelloEvent(
    int Schema = 0, string? Version = null, string? Title = null, uint Lanes = 0, uint ColdSlots = 0) : FeedEvent;

public sealed record PhaseEvent(PhaseState State = PhaseState.Start, string? Detail = null) : FeedEvent
{
    public required string Name
    {
        get; init;
    }
}

public sealed record BuildEvent(int Done = 0, int Total = 0, string? Project = null) : FeedEvent;

public sealed record FileEntry(string Lang = "", string Text = "")
{
    public required string Path
    {
        get; init;
    }
}

/// <param name="File">Index into the catalog's files, or -1 for a mutant with no source mapping.</param>
public sealed record MutantEntry(
    int File = -1, SourceSpan? Span = null, string Op = "", string Symbol = "", string? Replacement = null,
    Route Route = Route.Warm, bool Data = false, string? Location = null)
{
    public required long Id
    {
        get; init;
    }
}

public sealed record CatalogEvent(
    string Root = "", IReadOnlyList<FileEntry>? Files = null, IReadOnlyList<MutantEntry>? Mutants = null) : FeedEvent;

public sealed record SuiteEvent(string Name = "", int Index = 0, int Count = 0, string? Stage = null) : FeedEvent;

public sealed record CoverageEvent(long Done = 0, long Total = 0) : FeedEvent;

public sealed record CoveredEvent(
    IReadOnlyList<long>? Uncovered = null, IReadOnlyDictionary<string, int>? Covering = null) : FeedEvent;

public sealed record BaselineEvent(bool Green = false, long Passed = 0, long Failed = 0, long Cases = 0) : FeedEvent;

public sealed record SweepEvent(
    long Warm = 0, long NoCoverage = 0, long Cold = 0, double? ColdHardKillMs = null) : FeedEvent;

public sealed record WarmEvent(MutantStatus? Status = null, bool Coop = false, bool Hard = false) : FeedEvent
{
    public required uint Lane
    {
        get; init;
    }
    public required long Id
    {
        get; init;
    }
    public required WarmState State
    {
        get; init;
    }
}

public sealed record RespawnEvent : FeedEvent
{
    public required uint Lane
    {
        get; init;
    }
}

public sealed record ColdEvent(MutantStatus? Status = null) : FeedEvent
{
    public required long Id
    {
        get; init;
    }
    public required ColdState State
    {
        get; init;
    }
}

public sealed record EtaEvent : FeedEvent
{
    public required double LeftMs
    {
        get; init;
    }
}

public sealed record NoteEvent(string Text = "", bool Warn = false) : FeedEvent;

/// <param name="Reason">How the verdict was reached, in the run's own words.</param>
public sealed record VerdictEntry(
    string? KilledBy = null, string? Detail = null, string? Reason = null, double? ElapsedMs = null)
{
    public required long Id
    {
        get; init;
    }
    public required MutantStatus Status
    {
        get; init;
    }
}

public sealed record VerdictsEvent(IReadOnlyList<VerdictEntry>? Mutants = null) : FeedEvent;

public sealed record SummaryEvent(
    double? Score = null, long Killed = 0, long Survived = 0, long Timeout = 0, long NoCoverage = 0,
    long CompileError = 0, long Pending = 0) : FeedEvent;

public sealed record EndEvent(int ExitCode = 0) : FeedEvent;

/// <summary>
/// The GUI feed, schema 1: one JSON object per line (docs/run-gui/FEED.md). Unknown events, fields and states are
/// let through, so the writer can add data without a lockstep release.
/// </summary>
public static class Feed
{
    /// <summary>Reads one feed line. A blank line is null, and an event this reader doesn't know is
    /// <see cref="UnknownEvent"/>.</summary>
    /// <exception cref="JsonException">The line isn't JSON, or a field the event needs is missing or of another kind.
    /// </exception>
    public static FeedLine? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("ev", out var ev) || ev.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("A feed line is an object with an `ev` name.");
        }

        var ms = root.TryGetProperty("ms", out var at) && at.ValueKind == JsonValueKind.Number ? at.GetDouble() : 0;
        return new FeedLine(ms, Read(ev.GetString()!, root));
    }

    private static FeedEvent Read(string ev, JsonElement root)
    {
        var json = FeedJson.Default;
        FeedEvent? read = ev switch
        {
            "hello" => root.Deserialize(json.HelloEvent),
            "phase" => root.Deserialize(json.PhaseEvent),
            "build" => root.Deserialize(json.BuildEvent),
            "catalog" => root.Deserialize(json.CatalogEvent),
            "suite" => root.Deserialize(json.SuiteEvent),
            "coverage" => root.Deserialize(json.CoverageEvent),
            "covered" => root.Deserialize(json.CoveredEvent),
            "baseline" => root.Deserialize(json.BaselineEvent),
            "sweep" => root.Deserialize(json.SweepEvent),
            "warm" => root.Deserialize(json.WarmEvent),
            "respawn" => root.Deserialize(json.RespawnEvent),
            "cold" => root.Deserialize(json.ColdEvent),
            "eta" => root.Deserialize(json.EtaEvent),
            "note" => root.Deserialize(json.NoteEvent),
            "verdicts" => root.Deserialize(json.VerdictsEvent),
            "summary" => root.Deserialize(json.SummaryEvent),
            "end" => root.Deserialize(json.EndEvent),
            _ => UnknownEvent.Instance,
        };
        return read ?? UnknownEvent.Instance;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    RespectNullableAnnotations = true,
    Converters = [
        typeof(FeedNameConverter<MutantStatus>), typeof(FeedNameConverter<PhaseState>),
        typeof(FeedNameConverter<Route>), typeof(FeedNameConverter<WarmState>), typeof(FeedNameConverter<ColdState>),
    ])]
[JsonSerializable(typeof(HelloEvent))]
[JsonSerializable(typeof(PhaseEvent))]
[JsonSerializable(typeof(BuildEvent))]
[JsonSerializable(typeof(CatalogEvent))]
[JsonSerializable(typeof(SuiteEvent))]
[JsonSerializable(typeof(CoverageEvent))]
[JsonSerializable(typeof(CoveredEvent))]
[JsonSerializable(typeof(BaselineEvent))]
[JsonSerializable(typeof(SweepEvent))]
[JsonSerializable(typeof(WarmEvent))]
[JsonSerializable(typeof(RespawnEvent))]
[JsonSerializable(typeof(ColdEvent))]
[JsonSerializable(typeof(EtaEvent))]
[JsonSerializable(typeof(NoteEvent))]
[JsonSerializable(typeof(VerdictsEvent))]
[JsonSerializable(typeof(SummaryEvent))]
[JsonSerializable(typeof(EndEvent))]
internal sealed partial class FeedJson : JsonSerializerContext;

/// <summary>Reads a snake_case name as the enum's value, and one it doesn't know as its <c>Unknown</c>.</summary>
internal sealed class FeedNameConverter<T> : JsonConverter<T> where T : struct, Enum
{
    private static readonly Dictionary<string, T> Names = Enum.GetValues<T>()
        .Where(static v => v.ToString() != "Unknown")
        .ToDictionary(static v => JsonNamingPolicy.SnakeCaseLower.ConvertName(v.ToString()));

    private static readonly T Unknown = Enum.Parse<T>("Unknown");

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? Names.GetValueOrDefault(reader.GetString()!, Unknown)
            : throw new JsonException($"A {typeof(T).Name} is a name.");

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString()));
}

/// <summary>Reads <c>[start_line, start_col, end_line, end_col]</c>.</summary>
internal sealed class SourceSpanConverter : JsonConverter<SourceSpan>
{
    public override SourceSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("A span is four numbers.");
        }
        var span = new SourceSpan(Next(ref reader), Next(ref reader), Next(ref reader), Next(ref reader));
        return reader.Read() && reader.TokenType == JsonTokenType.EndArray
            ? span
            : throw new JsonException("A span is four numbers.");
    }

    private static int Next(ref Utf8JsonReader reader) =>
        reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var n) && n >= 0
            ? n
            : throw new JsonException("A span is four numbers.");

    public override void Write(Utf8JsonWriter writer, SourceSpan value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.StartLine);
        writer.WriteNumberValue(value.StartColumn);
        writer.WriteNumberValue(value.EndLine);
        writer.WriteNumberValue(value.EndColumn);
        writer.WriteEndArray();
    }
}
