using Mono.Cecil;

namespace Mutator;

/// <summary>Options for an instrumentation pass.</summary>
public sealed class InstrumentOptions
{
    /// <summary>Restrict mutation to matching types (e.g. by namespace). Null = all.</summary>
    public Func<TypeDefinition, bool>? TypeFilter { get; init; }
    /// <summary>Enable numeric-literal mutation (n±1). Off by default — noisy.</summary>
    public bool NumericLiterals { get; init; }
}

/// <summary>
/// The engine entry point: scan an assembly for mutants, weave the schemata into
/// it, and write the instrumented copy to disk. Returns the mutant catalog (ids
/// baked into the output assembly, source resolved from the PDB). The instrumented
/// assembly references only <c>Mutator.Runtime</c> (MutantContext) — load it once
/// and flip mutants by writing <see cref="MutantContext.ActiveId"/>.
/// </summary>
public static class CecilInstrumenter
{
    public static IReadOnlyList<Mutant> Instrument(string inputDll, string outputDll, InstrumentOptions? options = null)
    {
        options ??= new InstrumentOptions();
        MutationOperators.NumericLiterals = options.NumericLiterals;

        bool hasPdb = File.Exists(Path.ChangeExtension(inputDll, ".pdb"));
        var readerParams = new ReaderParameters { InMemory = true, ReadSymbols = hasPdb };

        using var module = ModuleDefinition.ReadModule(inputDll, readerParams);

        var scanned = MutationScanner.Scan(module, options.TypeFilter);

        // Resolve source BEFORE weaving — splicing IL renumbers offsets and would
        // invalidate sequence-point lookups.
        var lineCache = new Dictionary<string, string[]>();
        var catalog = new List<Mutant>(scanned.Count);
        foreach (var cm in scanned)
        {
            catalog.Add(new Mutant
            {
                Id = cm.Id,
                DeclaringType = cm.Method.DeclaringType.Name,
                MethodName = cm.Method.Name,
                Operator = cm.Operator,
                Symbol = cm.Symbol,
                Source = hasPdb ? SourceMapper.Resolve(cm.Method, cm.Target, lineCache) : null,
            });
        }

        SchemataWriter.Weave(module, scanned);
        module.Write(outputDll);

        // The rewritten IL no longer matches the original PDB; drop it so a test
        // host doesn't bind stale symbols. (Source is already captured above.)
        var outPdb = Path.ChangeExtension(outputDll, ".pdb");
        if (File.Exists(outPdb)) File.Delete(outPdb);

        return catalog;
    }
}
