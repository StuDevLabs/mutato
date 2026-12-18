using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.FSharp.Collections;
using Mutato;
using Fs = Mutato.FscWrapper.RewriteCore;

namespace FscRewriter.Tests;

/// <summary>
/// The C# and F# front-ends keep their own copies of the sibling tables, the carve-out registry, the gated rows and the
/// injected runtime's cells. This test reads both sides as rows and fails on a row one side has and the other lacks,
/// unless <see cref="KnownDifferences"/> lists it with its reason. An entry that no longer matches a difference fails
/// too, so the list stays current. It compares rows, not proofs: where C# proves a swap per overload with the semantic
/// model and F# screens it by name, the note sits beside the table.
/// </summary>
public class ParityTests
{
    /// <summary>Every row only one front-end has, prefixed with that side. A row ending in <c>*</c> covers every row it
    /// starts; only the <c>Debug</c> and <c>Trace</c> carve rows use one, since their members come from the BCL, not a
    /// table here. A <c>behaviour</c> row is a difference in what an operator emits, which no table shows: listed here so
    /// every difference is in one place, but not checked.</summary>
    internal static readonly (string Row, string Reason)[] KnownDifferences =
    [
        ("C# sibling Linq: Sum -> Max", "not ported to F#"),
        ("C# sibling Linq: Average -> Sum",
            "changes the result type over ints (double to int), so it is not closed under overload, F#'s only proof"),
        .. Each("C# sibling LinqExtended: ",
            "#414: C# binds each swap before offering it; `Except` with a comparer has no `Concat` twin and "
            + "`Count -> Sum` holds only over ints, so neither is closed under overload",
            "MaxBy -> MinBy", "MinBy -> MaxBy", "Order -> OrderDescending", "OrderDescending -> Order",
            "SkipLast -> TakeLast", "TakeLast -> SkipLast", "Append -> Prepend", "Prepend -> Append",
            "Union -> Intersect", "Intersect -> Union", "Concat -> Except", "Except -> Concat", "Count -> Sum"),
        .. Each("C# sibling Math: MathF.", "F# keys a static call on its qualifier and has no `MathF` row",
            "Min -> Max", "Max -> Min", "Floor -> Ceiling", "Ceiling -> Floor", "Round -> Truncate", "Truncate -> Round"),
        ("C# carve Call: System.Diagnostics.Debug.*", "not ported: F# carves `Debug.Assert`/`Fail` only"),
        ("C# carve Call: System.Diagnostics.Trace.*", "not ported: F# carves `Trace.Assert`/`Fail` only"),
        ("C# carve Call: System.GC.SuppressFinalize", "not ported to F#"),
        ("C# behaviour: the GuardFired cell is counted",
            "F# weaves no await guard (#540): an F# mutant that never completes a task rides the overstay watchdog "
            + "to a hard kill. The F# copy only creates the cell, so whichever copy loads first creates them all"),
        ("C# behaviour: the TypeInit cells are marked",
            "#825: fsc-mutato doesn't bracket an F# target's type initialization (`static let`, `static do`), so the F# "
            + "copy has no type-init hit to mark. It only creates the cells, as with GuardFired"),
        ("C# gated: guard-removal", "a C# row; not ported to F#"),
        ("C# gated: assignment-removal", "a C# row; not ported to F#"),
        ("C# gated: call-removal", "a C# row; not ported to F#"),
        ("C# gated: linq-unwrap", "a C# row; not ported to F#"),
        ("C# gated: math-methods", "F# ships its copy of the Math table default-on, ungated"),
        ("C# gated: date-time-units", "F# ships its copy of the DateTime tables default-on, ungated"),
        ("C# gated: numeric-unary", "a C# row; not ported to F#"),
        ("C# gated: for-increments", "a C# row; not ported to F#"),
        ("C# gated: pattern-bounds", "a C# row; not ported to F#"),
        ("C# gated: bare-if-conditions", "F# forces every if-condition under force-conditionals; it has no bare-only row"),
        ("C# gated: null-handling", "a C# row; not ported to F#"),
        ("F# gated: collection-literals", "an F# row; not ported to C#"),
        ("F# gated: option-defaults", "an F# row: `Option.defaultValue` has no C# spelling"),
        ("F# gated: blank-predicates", "an F# row; not ported to C#"),
        ("C# behaviour: String row marks an empty string",
            "C# mutates `\"\"` and `string.Empty` to a marker; the F# String row skips an empty string"),
        ("C# behaviour: InitializerValue (#553)",
            "C# gives a local's computed initializer the Return family's value; an F# `let` keeps its computed "
            + "value and only the call's arguments are mutated"),
        ("C# behaviour: range-table collapse (#613)",
            "a long `||` chain of constant ranges still mutates term by term in F#"),
        ("C# behaviour: DEBUG/TRACE [Conditional] methods are invariants (#764)",
            "C# carves a call whose resolved method's [Conditional] symbols are all DEBUG or TRACE; untyped F# sees no "
            + "attributes on a callee declared in another file, so only the `invariantTypes` rows are carved"),
        ("C# behaviour: disposal calls are invariants",
            "C# carves `Dispose()`, `Dispose(bool)` and `DisposeAsync()` on a type that is or implements "
            + "IDisposable / IAsyncDisposable; not ported to F#, whose idiom is `use`"),
        ("C# behaviour: [LoggerMessage] calls are carved",
            "C# carves a call whose resolved method carries `[LoggerMessage]`, like an ILogger `Log*` call; the "
            + "logging source generator is C#-only, and untyped F# sees no attributes on a callee declared elsewhere"),
        ("C# behaviour: diagnostic-only code gets no mutants",
            "C# leaves unmutated the pure parts of a diagnostic sink's arguments and the locals only sinks read "
            + "(docs/adr/0006); purity needs the bound tree and the BCL purity table, which F#'s untyped pass lacks"),
    ];

    [Test]
    public async Task Every_difference_between_the_front_ends_is_listed()
    {
        var cs = CsRows().ToHashSet();
        var fs = FsRows().ToHashSet();
        var differences = cs.Except(fs).Select(r => "C# " + r).Concat(fs.Except(cs).Select(r => "F# " + r)).ToList();

        var unlisted = differences.Where(d => !KnownDifferences.Any(k => Covers(k.Row, d))).Order().ToList();
        var stale = KnownDifferences
            .Where(k => !k.Row.Contains(" behaviour: ") && !differences.Any(d => Covers(k.Row, d)))
            .Select(k => k.Row)
            .ToList();

        await Assert.That(unlisted).IsEmpty()
            .Because("a row only one front-end has: port it, or list it in ParityTests.KnownDifferences with why");
        await Assert.That(stale).IsEmpty()
            .Because("the front-ends agree on these now: delete them from ParityTests.KnownDifferences");
    }

    static IEnumerable<(string Row, string Reason)> Each(string prefix, string reason, params string[] rows) =>
        rows.Select(r => (prefix + r, reason));

    static bool Covers(string known, string row) =>
        known.EndsWith('*') ? row.StartsWith(known[..^1], StringComparison.Ordinal) : row == known;

    static IEnumerable<string> CsRows()
    {
        // The first sibling is the swap; the rest are C#'s fallbacks for an overload the first has no twin for.
        (string, SiblingTable)[] tables =
        [
            ("Linq", SiblingSwap.Linq),
            ("LinqExtended", SiblingSwap.LinqExtended),
            .. new[] { SiblingSwap.StringMethods }.Concat(SiblingSwap.Math).Concat(SiblingSwap.DateTime)
                .Select(t => (t.Category, t)),
        ];
        foreach (var (label, t) in tables)
        {
            var qualifier = t.Kind == SiblingKind.Static
                ? t.ContainingType[(t.ContainingType.LastIndexOf('.') + 1)..] + "."
                : "";
            foreach (var (method, siblings) in t.Swaps)
            {
                yield return $"sibling {label}: {qualifier}{method} -> {siblings[0]}";
            }
        }

        foreach (var name in CarveOuts.LogMethods)
        {
            yield return $"carve Log: {name}";
        }

        foreach (var (type, verdict) in CarveOuts.DiagnosticTypes)
        {
            foreach (var member in Members(type))
            {
                if (verdict(member) is var carve and not Carve.None)
                {
                    yield return $"carve {carve}: {type}.{member}";
                }
            }
        }

        foreach (var cell in Cells("MutantContext.cs", typeof(ParityTests).Assembly))
        {
            yield return cell;
        }

        foreach (var op in GatedOperators.All.Where(op => GatedOperators.HonouredBy(op, InstrumentationFrontEnd.Csc)))
        {
            yield return $"gated: {GatedOperators.Name(op)}";
        }
    }

    static IEnumerable<string> FsRows()
    {
        foreach (var (method, (sibling, category)) in Fs.instanceMethodSwap)
        {
            yield return $"sibling {category}: {method} -> {sibling}";
        }

        foreach (var (type, (swaps, category)) in Fs.staticFnSwap)
        {
            foreach (var (method, sibling) in swaps)
            {
                yield return $"sibling {category}: {type}.{method} -> {sibling}";
            }
        }

        // The ILogger names are the C# list; the rest are F#'s own raise helpers, whose C# spelling is the
        // exception-constructor carve.
        foreach (var name in Fs.diagnosticMessageFns.Where(n => n.StartsWith("Log", StringComparison.Ordinal)))
        {
            yield return $"carve Log: {name}";
        }

        // F# has only the invariant verdict, read off the dotted name a call spells.
        foreach (var type in ProbedTypes())
        {
            foreach (var member in Members(type))
            {
                if (Fs.isInvariantHead([], ListModule.OfSeq(type.Split('.').Append(member))))
                {
                    yield return $"carve {Carve.Invariant}: {type}.{member}";
                }
            }
        }

        foreach (var cell in Cells("InjectedMutantContext.fs", typeof(Fs).Assembly))
        {
            yield return cell;
        }

        foreach (var op in GatedOperators.All.Where(op => GatedOperators.HonouredBy(op, InstrumentationFrontEnd.Fsc)))
        {
            yield return $"gated: {GatedOperators.Name(op)}";
        }
    }

    /// <summary>Every type either registry names, as C# keys it.</summary>
    static IEnumerable<string> ProbedTypes() =>
        CarveOuts.DiagnosticTypes.Keys.Union(Fs.invariantTypes.Select(t => $"{t.Value}.{t.Key}"));

    /// <summary>The registries key on the type and judge the member by name, so each type is probed with every
    /// method it declares.</summary>
    static IEnumerable<string> Members(string type)
    {
        Type[] bcl =
        [
            typeof(Debug), typeof(Trace), typeof(GC), typeof(ArgumentException), typeof(ArgumentNullException),
            typeof(ArgumentOutOfRangeException), typeof(ObjectDisposedException), typeof(CancellationToken),
        ];
        var t = bcl.SingleOrDefault(b => b.FullName == type)
            ?? throw new InvalidOperationException($"add {type} to ParityTests.Members");
        return t.GetMethods(
                BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Distinct();
    }

    /// <summary>The state cells a runtime copy names (<c>cells["ActiveId"]</c>, <c>d.["ActiveId"]</c>, F#'s
    /// <c>cell "SeenOnly"</c>).</summary>
    static IEnumerable<string> Cells(string resource, Assembly from)
    {
        using var reader = new StreamReader(from.GetManifestResourceStream(resource)!);
        return Regex
            .Matches(reader.ReadToEnd(), @"(?:\[|\bcell )""(\w+)""")
            .Select(m => $"cell: {m.Groups[1].Value}")
            .Distinct()
            .ToList();
    }
}
