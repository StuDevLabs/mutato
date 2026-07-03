using System.Reflection;

// The runtime source injected into every mutated compilation, making the produced
// assembly SELF-CONTAINED — it carries its own MutantContext rather than /referencing
// Mutator.Runtime.dll. The injected copy is a distinct .NET type from the host's (or the
// opt-in hooks') copy, and that's by design: all copies alias the same corlib state
// cells via a process-global rendezvous (see MutantContext's class doc), so they behave
// as one. The cold subprocess seeds ActiveId via MUTANT_ACTIVE_ID.
//
// The source is the real src/Mutator.Runtime/MutantContext.cs, embedded as a resource
// (see the .csproj) so there is exactly ONE runtime and no drift. We prepend
// `#nullable enable` so the file's reference-type annotations are valid regardless of
// the target project's nullable setting (a `string?` under `<Nullable>disable</Nullable>`
// would otherwise warn — and break a target that treats warnings as errors).
static class Injected
{
    public static readonly string Source = Load();

    static string Load()
    {
        var asm = typeof(Injected).Assembly;
        using var stream = asm.GetManifestResourceStream("MutantContext.cs")
            ?? throw new InvalidOperationException("embedded MutantContext.cs resource not found");
        using var reader = new StreamReader(stream);
        return "#nullable enable" + Environment.NewLine + reader.ReadToEnd();
    }
}
