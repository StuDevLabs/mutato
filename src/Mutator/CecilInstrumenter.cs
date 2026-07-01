using Mono.Cecil;

namespace Mutator;

/// <summary>Options for an instrumentation pass.</summary>
public sealed class InstrumentOptions
{
    /// <summary>Restrict mutation to matching types (e.g. by namespace). Null = all.</summary>
    public Func<TypeDefinition, bool>? TypeFilter { get; init; }
    /// <summary>Enable numeric-literal mutation (n±1). Off by default — noisy.</summary>
    public bool NumericLiterals { get; init; }
    /// <summary>
    /// Optional IL verifier backstop: given the just-written assembly path, returns
    /// the set of methods (keyed <c>TypeFullName::MethodName</c>) whose woven IL is
    /// unverifiable. Those methods' mutants are dropped and the assembly re-woven,
    /// so the engine never SHIPS invalid IL even if an operator has a latent bug.
    /// Null = skip verification (single pass).
    /// </summary>
    public Func<string, IReadOnlySet<string>>? Verify { get; init; }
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

        // Verification backstop: dry-weave to a temp file, verify, and collect the
        // methods with invalid IL; repeat until clean (a method with all its mutants
        // dropped isn't woven at all, so it reverts to valid original IL).
        var excluded = new HashSet<string>();
        if (options.Verify is not null)
        {
            var temp = outputDll + ".verify.tmp";
            for (int attempt = 0; attempt < 4; attempt++)
            {
                WeaveTo(inputDll, temp, options.TypeFilter, excluded, out _, out _);
                var bad = options.Verify(temp);
                if (bad.Count == 0) break;
                foreach (var b in bad) excluded.Add(b);
            }
            try { File.Delete(temp); File.Delete(Path.ChangeExtension(temp, ".pdb")); } catch { }
        }

        // Final pass: scan (excluding unverifiable methods) with STABLE ids, resolve
        // source, weave, write.
        var catalog = WeaveTo(inputDll, outputDll, options.TypeFilter, excluded, out var hasPdb, out var scanned);

        // The rewritten IL no longer matches a pre-existing output PDB checksum in
        // the no-symbols case; drop a stale one. (When hasPdb we wrote a fresh PDB.)
        if (!hasPdb)
        {
            var outPdb = Path.ChangeExtension(outputDll, ".pdb");
            if (File.Exists(outPdb)) try { File.Delete(outPdb); } catch { }
        }
        return catalog;
    }

    /// <summary>Read pristine, scan (minus excluded methods), resolve source, weave, write.</summary>
    private static List<Mutant> WeaveTo(
        string inputDll, string outputDll, Func<TypeDefinition, bool>? typeFilter,
        IReadOnlySet<string> excluded, out bool hasPdb, out List<CecilMutant> scanned)
    {
        hasPdb = File.Exists(Path.ChangeExtension(inputDll, ".pdb"));
        using var module = ReadTolerant(inputDll, ref hasPdb);

        scanned = MutationScanner.Scan(module, typeFilter);
        if (excluded.Count > 0)
            scanned = scanned.Where(m => !excluded.Contains(Key(m.Method))).ToList();

        var lineCache = new Dictionary<string, string[]>();
        var catalog = new List<Mutant>(scanned.Count);
        foreach (var cm in scanned)
            catalog.Add(new Mutant
            {
                Id = cm.Id,
                DeclaringType = cm.Method.DeclaringType.Name,
                MethodName = cm.Method.Name,
                Operator = cm.Operator,
                Symbol = cm.Symbol,
                Source = hasPdb ? SourceMapper.Resolve(cm.Method, cm.Target, lineCache) : null,
            });

        SchemataWriter.Weave(module, scanned);
        module.Write(outputDll, new WriterParameters { WriteSymbols = hasPdb });
        return catalog;
    }

    /// <summary>The exclusion/verifier key for a method: <c>TypeFullName::MethodName</c>.</summary>
    public static string Key(MethodDefinition m) => m.DeclaringType.FullName + "::" + m.Name;

    // Read with symbols when a PDB is present, but tolerate a missing/mismatched/
    // unreadable PDB by falling back to no symbols rather than throwing.
    private static ModuleDefinition ReadTolerant(string dll, ref bool hasPdb)
    {
        if (hasPdb)
        {
            try { return ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true, ReadSymbols = true }); }
            catch { hasPdb = false; }
        }
        return ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true, ReadSymbols = false });
    }
}
