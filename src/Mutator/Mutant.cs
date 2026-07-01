namespace Mutator;

public enum MutantStatus { Pending, Killed, Survived, NoCoverage, Timeout, CompileError }

/// <summary>Source location + text for a mutant, recovered from the PDB.</summary>
public sealed record SourceInfo(
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText)
{
    public string Where => $"{System.IO.Path.GetFileName(File)}:{StartLine}:{StartColumn}";
    /// <summary>The source text covered by the sequence point span (single line only).</summary>
    public string SpanText =>
        StartLine == EndLine && StartColumn >= 1 && EndColumn <= LineText.Length + 1
            ? LineText[(StartColumn - 1)..(EndColumn - 1)]
            : LineText.Trim();
}

/// <summary>
/// A single discovered mutation, as a transport POCO — no IL/Cecil types. The
/// engine scans + weaves on a live Cecil module (where the mutant id is baked
/// into the instrumented assembly) and emits these for coverage, verdicts and
/// reporting. Identity is the (declaring type, method) the mutation lives in;
/// the precise IL point is already encoded in the instrumented assembly via the
/// id, so nothing here needs to round-trip back to an instruction.
/// </summary>
public sealed class Mutant
{
    public required int Id { get; init; }
    public required string DeclaringType { get; init; }
    public required string MethodName { get; init; }
    public required string Operator { get; init; }   // e.g. "Arithmetic"
    public required string Symbol { get; init; }      // e.g. "+  ->  -"

    public MutantStatus Status { get; set; } = MutantStatus.Pending;
    public long TestMillis { get; set; }
    public int CoveringTests { get; set; }

    /// <summary>Source location + text, when a PDB is available (else null).</summary>
    public SourceInfo? Source { get; set; }

    public string Location => Source?.Where ?? $"{DeclaringType}.{MethodName}";
    public override string ToString() => $"#{Id} {Location}  {Operator}: {Symbol}";
}
