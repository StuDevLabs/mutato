using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mutator;

/// <summary>
/// Resolves an IL mutation point back to source via the PDB sequence points Cecil
/// reads. Because a scanned mutant holds its own <see cref="Instruction"/>, this
/// is a direct per-instruction lookup — no (token, opcode, occurrence) join like
/// the old reflection path needed. Must be called while the module is open with
/// symbols and BEFORE weaving (which renumbers offsets).
/// </summary>
public static class SourceMapper
{
    /// <summary>The non-hidden sequence point governing <paramref name="target"/>
    /// (the last one at or before it), as a <see cref="SourceInfo"/> with the
    /// source line text. Null when no PDB / no sequence points.</summary>
    public static SourceInfo? Resolve(MethodDefinition method, Instruction target, Dictionary<string, string[]> lineCache)
    {
        var di = method.DebugInformation;
        if (di is null || !di.HasSequencePoints) return null;

        SequencePoint? owner = null;
        foreach (var ins in method.Body.Instructions)
        {
            var sp = di.GetSequencePoint(ins);
            if (sp is { IsHidden: false }) owner = sp;
            if (ReferenceEquals(ins, target)) break;
        }
        if (owner is null) return null;

        var file = owner.Document.Url;
        if (!lineCache.TryGetValue(file, out var lines))
            lineCache[file] = lines = File.Exists(file) ? File.ReadAllLines(file) : Array.Empty<string>();
        string lineText = owner.StartLine >= 1 && owner.StartLine <= lines.Length ? lines[owner.StartLine - 1] : "";
        return new SourceInfo(file, owner.StartLine, owner.StartColumn, owner.EndLine, owner.EndColumn, lineText);
    }
}
