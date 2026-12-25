using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// Shapes where a row's arm cannot compile and only the operands or the enclosing builder say
/// so: subtracting two points in time, composing with a function that is never <c>A -&gt; A</c>,
/// and the operator lines and join relation of a <c>query { }</c>. Each is screened at
/// collection, so the backstop drops nothing; each sits beside a near-miss that must keep its
/// mutant.
/// </summary>
public class OperandScreenTests
{
    private const string Shapes = """
        namespace Probe

        open System

        module Dates =
            let ageSeconds (now: DateTimeOffset) (createdAt: DateTimeOffset) = (now - createdAt).TotalSeconds
            let sinceNow (createdAt: DateTime) = (DateTime.UtcNow - createdAt).TotalHours
            let earlier (now: DateTime) = now - TimeSpan.FromHours 1.0

        module Composed =
            let lift (f: int -> string) : int -> string option = f >> Some
            let joinNonBlank (parts: string option list) =
                parts
                |> List.choose id
                |> List.filter (String.IsNullOrWhiteSpace >> not)
                |> String.concat " · "
            let inc (x: int) : int = x + 1
            let dbl (x: int) : int = x * 2
            let pinned: int -> int = inc >> dbl

        module Queries =
            type Line = { Id: int; InvoiceId: int; Amount: decimal }
            type Invoice = { Id: int; Number: string }
            type Request = { Status: string; CompletedAt: Nullable<DateTimeOffset> }

            let numbersWithPositiveLines (lines: Line list) (invoices: Invoice list) =
                query {
                    for line in lines do
                        join invoice in invoices on (line.InvoiceId + 1 = invoice.Id)
                        where (line.Amount > 0m)
                        select invoice.Number
                        distinct
                }
                |> Seq.toList

            let finishedBefore (before: DateTimeOffset) (rows: Request list) =
                query {
                    for row in rows do
                        where (
                            (row.Status = "Succeeded" || row.Status = "Failed")
                            && row.CompletedAt.Value < before
                        )
                        select row
                }
                |> Seq.length
        """;

    [Test]
    public async Task Every_offered_arm_compiles_and_the_near_misses_keep_theirs()
    {
        var r = Snippets.Rewrite(Shapes);

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        IEnumerable<CatalogMutant> In(string method, string category) =>
            r.Catalog.Where(m => m.MethodName == method && m.Category == category);

        // Two points in time subtract to a TimeSpan and have no `+`; a point minus a TimeSpan does.
        await Assert.That(In("ageSeconds", "Arithmetic").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("sinceNow", "Arithmetic").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("earlier", "Arithmetic").Select(m => m.To).SequenceEqual(["+"])).IsTrue()
            .Because(r.Dump());

        await Assert.That(In("lift", "Composition").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("joinNonBlank", "Composition").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("pinned", "Composition").Count()).IsEqualTo(1).Because(r.Dump());

        // A query's lines are operators, not statements; its join relation must stay `=`, while
        // the operands inside the relation and the `where` condition are ordinary expressions.
        var queries = r.Catalog.Where(m => m.MethodName is "numbersWithPositiveLines" or "finishedBefore").ToList();
        await Assert.That(queries.Any(m => m.Category == "BlockRemoval")).IsFalse().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Equality").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Arithmetic").Select(m => m.To).SequenceEqual(["-"]))
            .IsTrue().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Comparison").Count()).IsEqualTo(2).Because(r.Dump());
        await Assert.That(In("finishedBefore", "Comparison").Count()).IsEqualTo(2).Because(r.Dump());
        await Assert.That(In("finishedBefore", "Logical").Count()).IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    public async Task A_date_annotation_reaches_only_the_binding_it_annotates()
    {
        var r = Snippets.Collect("""
            module Probe.Shadow

            open System

            let elapsed (x: DateTime) (y: DateTime) = (x - y).TotalDays
            let gap x y : int = x - y
            let shadowed (x: int) (y: int) = x - y
            let rebound (x: DateTime) =
                let x = 3
                1 - x
            let afterLambda (x: DateTime) =
                ignore (fun x -> x)
                (DateTime.UtcNow - x).TotalHours
            let afterMatch (x: DateTime) (o: int option) =
                match o with
                | Some x -> ignore x
                | None -> ()
                (DateTime.UtcNow - x).TotalHours
            """);

        int Arithmetic(string method) => r.Catalog.Count(m => m.MethodName == method && m.Category == "Arithmetic");

        await Assert.That(Arithmetic("elapsed")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(Arithmetic("gap")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(Arithmetic("shadowed")).IsEqualTo(1).Because(r.Dump());
        // An unannotated `let` hides the parameter's annotation: its `x` is not a date.
        await Assert.That(Arithmetic("rebound")).IsEqualTo(1).Because(r.Dump());
        // A lambda's parameter and a `match` case's name reach only their own body: after it,
        // `x` is the parameter, a date, again.
        await Assert.That(Arithmetic("afterLambda")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(Arithmetic("afterMatch")).IsEqualTo(0).Because(r.Dump());
    }

    [Test]
    public async Task An_alias_declared_in_many_modules_is_read_once()
    {
        var modules = string.Concat(Enumerable.Range(1, 10).Select(i => $"""

            module A{i} =
                type Job = Domain.Job
            """));
        var r = Snippets.Collect($$"""
            module Probe.Aliases

            open System

            module Domain =
                type Job = { DueAt: DateTimeOffset }
            {{modules}}

            open Domain

            let lateness (job: Job) = (DateTimeOffset.UtcNow - job.DueAt).TotalHours
            let earlier (job: Job) = job.DueAt - TimeSpan.FromHours 1.0
            """);

        int Arithmetic(string method) => r.Catalog.Count(m => m.MethodName == method && m.Category == "Arithmetic");

        await Assert.That(Arithmetic("lateness")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(Arithmetic("earlier")).IsEqualTo(1).Because(r.Dump());
    }

    private const string NotComposed = """
        module Probe.NotComposed

        open System

        let negateAfter (f: bool -> bool) : bool -> bool = f >> not
        let blank: string -> bool = String.IsNullOrWhiteSpace >> not
        """;

    [Test]
    public async Task Not_swaps_only_with_a_partner_the_typed_tier_shows_is_bool_to_bool()
    {
        var typed = Snippets.Rewrite(NotComposed, typedTier: true);
        var composed = typed.Catalog.Where(m => m.Category == "Composition").Select(m => m.MethodName).ToList();
        await Assert.That(composed.SequenceEqual(["negateAfter"])).IsTrue().Because(typed.Dump());
        await Assert.That(typed.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(typed.Dump());

        var untyped = Snippets.Collect(NotComposed);
        await Assert.That(untyped.Catalog.Any(m => m.Category == "Composition")).IsFalse().Because(untyped.Dump());
    }

    /// <summary>Declared in a file of its own, as a project's model types are: the date screen
    /// and the abbreviation must read them from there.</summary>
    private const string ModelTypes = """
        module Probe.Model

        open System

        type Job = { CreatedAt: DateTimeOffset; DueAt: DateTimeOffset }
        type JobAlias = Job
        type Cents = int64
        """;

    private const string ArithmeticSites = """
        module Probe.Arithmetic

        open System
        open Probe.Model

        [<Measure>] type m
        [<Measure>] type s

        type Money = { Amount: int64 }
          with static member (+) (a: Money, b: Money) = { Amount = a.Amount + b.Amount }

        type Tag = { Value: string }

        type Vec = { X: int }
          with
            static member (+) (a: Vec, b: Vec) = { X = a.X + b.X }
            static member (-) (a: Vec, b: Vec) = { X = a.X - b.X }

        type Pt = { P: float }
          with
            static member (+) (a: Pt, b: Pt) : Pt = { P = a.P + b.P }
            static member (-) (a: Pt, b: Pt) : float = a.P - b.P

        type Scaled = { S: float }
          with
            static member (*) (a: Scaled, k: float) : Scaled = { S = a.S * k }
            static member (/) (a: Scaled, k: float) : Scaled = { S = a.S / k }

        type Label = { L: string }
          with static member (+) (prefix: string, l: Label) : Label = { L = prefix + l.L }

        type Mixed = { Mx: float }
          with
            static member (+) (a: Mixed, b: Mixed) : Mixed = { Mx = a.Mx + b.Mx }
            static member (+) (a: Mixed, k: float) : Mixed = { Mx = a.Mx + k }
            static member (-) (a: Mixed, b: Mixed) : Mixed = { Mx = a.Mx - b.Mx }

        type Offset = { Off: float }
        type OffsetAlias = Offset

        type Ledger = { Lg: float }
          with
            static member (+) (a: Ledger, o: OffsetAlias) : Ledger = { Lg = a.Lg + o.Off }
            static member (-) (a: Ledger, b: Ledger) : Ledger = { Lg = a.Lg - b.Lg }

        type Amount = { Amt: float }
          with
            static member (+) (a: Amount, o: Offset) : Amount = { Amt = a.Amt + o.Off }
            static member (-) (a: Amount, o: Offset) : Amount = { Amt = a.Amt - o.Off }

        let concat (a: string) (b: string) = a + b
        let scale (k: float) (t: TimeSpan) = k * t
        let ratio (a: TimeSpan) (b: TimeSpan) = a / b
        let speed (d: float<m>) (t: float<s>) : float<m/s> = d / t
        let area (a: float<m>) (b: float<m>) : float<m^2> = a * b
        let remainder (a: float<m>) (b: float<m>) = a % b
        let total (a: Money) (b: Money) = a + b
        let ageSeconds (job: Job) = (DateTimeOffset.UtcNow - job.CreatedAt).TotalSeconds
        let delay (job: Job) = max TimeSpan.Zero (job.DueAt - DateTimeOffset.UtcNow)
        let overdue (now: DateTimeOffset) (job: Job) = job.DueAt - now
        let joined (a: Pt) (b: Pt) = a + b
        let apart (a: Pt) (b: Pt) : float = a - b
        let prefixed (prefix: string) (l: Label) = prefix + l
        let lateBy (job: JobAlias) = DateTimeOffset.UtcNow - job.DueAt

        let earlier (now: DateTime) = now - TimeSpan.FromHours 1.0
        let halve (t: TimeSpan) = t / 2.0
        let lengthen (d: float<m>) = d * 2.0
        let farther (a: float<m>) (b: float<m>) = a + b
        let difference (a: Set<int>) (b: Set<int>) = a - b
        let shifted (a: Vec) (b: Vec) = a + b
        let sum (a: Cents) (b: Cents) = a + b
        let count (n: int) = n * 3
        let grow (a: Scaled) = a * 2.0
        let backdate (a: Amount) (o: Offset) = a - o
        let combine (a: Mixed) (b: Mixed) = a + b
        let nudge (a: Mixed) = a + 1.0
        let post (a: Ledger) (o: Offset) = a + o
        let bump (o: int option) = o.Value + 1
        """;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_arithmetic_swap_is_offered_only_where_its_operator_exists_at_the_same_type(bool typedTier)
    {
        var r = Snippets.Rewrite(ArithmeticSites, typedTier: typedTier, extraSources: ("Model.fs", ModelTypes));

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsEqualTo(typedTier).Because(r.Dump());

        string[] Arms(string method) =>
            r.Catalog.Where(m => m.MethodName == method && m.Category == "Arithmetic").Select(m => m.To).ToArray();

        // `string` has no `-`, so its `+` swaps its operands instead.
        await Assert.That(Arms("concat")).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "concat" && m.Category == "StringConcat"))
            .IsEqualTo(1).Because(r.Dump());

        // No `float / TimeSpan`, no `TimeSpan * TimeSpan`; a unit changes under `*` and `/`, and
        // `%` → `*` squares it; a type that declares only `+`; points in time, read from a
        // record declared in another file (through an abbreviation too), that subtract to a
        // `TimeSpan`; a type whose `+` and `-` return different types; and a `string + Label`
        // with no `Label + string` and no `-`; nor `Mixed + float`, which has no `-`; nor
        // `Ledger + Offset`, declared through an abbreviation, with only `Ledger - Ledger`.
        foreach (var method in new[]
        {
            "scale",
            "ratio",
            "speed",
            "area",
            "remainder",
            "total",
            "ageSeconds",
            "delay",
            "overdue",
            "joined",
            "apart",
            "prefixed",
            "lateBy",
            "nudge",
            "post"
        })
        {
            await Assert.That(Arms(method)).IsEmpty().Because($"{method}:\n{r.Dump()}");
        }

        await Assert.That(r.Catalog.Any(m => m.MethodName == "prefixed" && m.Category == "StringConcat")).IsFalse()
            .Because(r.Dump());

        // The near misses: each swap compiles at the operands' type, so each keeps its arm;
        // `Amount - Offset` finds its `+` on `Amount`, though `Offset` declares none, and
        // `Mixed + Mixed` has its `-` whatever `Mixed + float` lacks.
        foreach (var (method, arm) in new[]
        {
            ("earlier", "+"),
            ("halve", "*"),
            ("lengthen", "/"),
            ("farther", "-"),
            ("difference", "+"),
            ("shifted", "-"),
            ("sum", "-"),
            ("count", "/"),
            ("bump", "-"),
            ("grow", "/"),
            ("backdate", "+"),
            ("combine", "-"),
        })
        {
            await Assert.That(Arms(method).SequenceEqual([arm])).IsTrue().Because($"{method}:\n{r.Dump()}");
        }
    }

    private const string CompositionSites = """
        module Probe.Compositions

        let length (s: string) = s.Length
        let positive (n: int) = n > 0
        let trim (s: string) : string = s.Trim()
        let lower (s: string) : string = s.ToLowerInvariant()

        let userFunctions (s: string) = (length >> positive) s
        let leftCompose (s: string) = (positive << length) s
        let lambda (n: int) = ((fun (x: int) -> string x) >> length) n
        let moduleFunctions (xs: int list list) = (List.concat >> List.length) xs
        let optionFunctions (s: string) = (Option.ofObj >> Option.isSome) s
        let twice = trim >> trim
        let mixed: int list -> int seq = List.rev >> Seq.sort
        let shadowedParameter trim = trim >> lower
        let shadowedLambda = fun trim -> trim >> lower
        let render (xs: list<_>) : list<_> = List.map string xs
        let lengths (xs: list<_>) : list<_> = List.map String.length xs
        let holes (xs: int list) = (render >> lengths) xs

        let normalise (s: string) = (trim >> lower) s
        let ordered (xs: int list) = (List.rev >> List.sort) xs
        let chained = trim >> lower >> trim
        """;

    private const string NamesModule = """
        module Probe.Names

        module Prefix =
            let [<Literal>] Dash = "--"
            let width = 3

        let suffix = ".config"
        """;

    private const string TextSites = """
        module Probe.Text

        open System
        open Probe.Names

        type Label = { L: string }
          with static member (+) (prefix: string, l: Label) : Label = { L = prefix + l.L }

        let help = "help"
        let [<Literal>] Mark = "!"
        let render (n: int) = n.ToString()

        let moduleValue pick = pick 1 + help
        let literalValue pick = pick 1 + Mark
        let otherFile pick = pick 1 + Prefix.Dash
        let opened pick = pick 1 + suffix
        let fromMatch (o: string option) name =
            let prefix =
                match o with
                | None -> Prefix.Dash
                | Some p -> p.Trim()
            prefix + (render name)
        let fromIf (c: bool) name =
            let prefix = if c then "a" else render 1
            prefix + render name
        let throughNames name =
            let first = "a"
            let second = first
            let third = second + render 1
            third + render name
        let chained (a: int) (b: int) = render a + "x" + render b
        let called (n: int) other = other () + n.ToString()
        let newLine other = other () + Environment.NewLine
        let labelled (l: Label) =
            let prefix = "p"
            prefix + l

        let number (n: int) =
            let step = 2
            n + step
        let otherNumber (n: int) = n + Prefix.width
        let mixed (n: int) = n * 2 + n % 3
        let hidden (help: int) = help + 1
        let rebound (n: int) =
            let help = n
            help + 1
        let unwrapped (work: Async<int>) =
            async {
                let! help = work
                return help + 1
            }
        """;

    private const string OwnModules = """
        module Probe.Own

        module Environment =
            let NewLine = 3

        module String =
            let Join (a: int, b: int) = a * b
        """;

    private const string OwnModuleSites = """
        module Probe.OwnSites

        open System
        open Probe.Own

        let ownValue (n: int) = n + Environment.NewLine
        let ownFunction (n: int) = n + String.Join(n, 2)
        let bclValue other = other () + System.Environment.NewLine
        let bclFunction other = other () + String.Concat("a", "b")
        """;

    /// <summary>A project's own <c>Environment</c> or <c>String</c> module decides what the names it declares are.
    /// </summary>
    [Test]
    public async Task A_module_named_as_a_bcl_type_hides_the_members_it_declares()
    {
        var r = Snippets.Rewrite(OwnModuleSites, extraSources: ("Own.fs", OwnModules));

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
        foreach (var (method, minuses) in new[]
        {
            ("ownValue", 1),
            ("ownFunction", 1),
            ("bclValue", 0),
            ("bclFunction", 0),
        })
        {
            await Assert.That(r.Catalog.Count(m => m.MethodName == method && m.Category == "Arithmetic"))
                .IsEqualTo(minuses).Because($"{method}\n{r.Dump()}");
        }
    }

    /// <summary>Text an annotation doesn't name: a value of the file or of another file's module, a local bound to
    /// one, a sum of strings, a call that gives a string. Its <c>+</c> has no <c>-</c>, and swaps its operands
    /// instead; a number under the same name keeps its <c>-</c>.</summary>
    [Test]
    public async Task A_plus_on_strings_is_known_by_what_its_operands_are_bound_to()
    {
        var r = Snippets.Rewrite(TextSites, extraSources: ("Names.fs", NamesModule));

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        int Count(string method, string category) =>
            r.Catalog.Count(m => m.MethodName == method && m.Category == category);

        foreach (var method in new[]
        {
            "moduleValue",
            "literalValue",
            "otherFile",
            "fromMatch",
            "fromIf",
            "called",
            "newLine",
        })
        {
            await Assert.That(Count(method, "Arithmetic")).IsEqualTo(0).Because($"{method}\n{r.Dump()}");
            await Assert.That(Count(method, "StringConcat")).IsEqualTo(1).Because($"{method}\n{r.Dump()}");
        }
        // A local's own sum is the local's, not the function's.
        foreach (var (method, sums) in new[] { ("third", 1), ("throughNames", 1), ("chained", 2) })
        {
            await Assert.That(Count(method, "Arithmetic")).IsEqualTo(0).Because($"{method}\n{r.Dump()}");
            await Assert.That(Count(method, "StringConcat")).IsEqualTo(sums).Because($"{method}\n{r.Dump()}");
        }
        // Bound in no way this file shows, or to a type that takes a string on one side only: no swap either way.
        foreach (var method in new[] { "opened", "labelled" })
        {
            await Assert.That(Count(method, "Arithmetic") + Count(method, "StringConcat")).IsEqualTo(0)
                .Because($"{method}\n{r.Dump()}");
        }
        await Assert.That(Count("mixed", "Arithmetic")).IsEqualTo(3).Because(r.Dump());
        foreach (var method in new[] { "number", "otherNumber", "hidden", "rebound", "unwrapped" })
        {
            await Assert.That(Count(method, "Arithmetic")).IsEqualTo(1).Because($"{method}\n{r.Dump()}");
        }
    }

    /// <summary>Each value names the one before it twice, so reading them afresh at every use doubles the work per
    /// line.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_long_chain_of_sums_is_read_once_per_value(CancellationToken cancel)
    {
        var lines = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"    let x{i} = x{i - 1} + x{i - 1}"));

        var r = await Task.Run(() => Snippets.Collect($"module Probe.Chain\n\nlet run (x0: int) =\n{lines}\n    x60\n"),
            cancel).WaitAsync(cancel);

        await Assert.That(r.Catalog.Count(m => m.Category == "Arithmetic")).IsEqualTo(60).Because(r.Dump());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_composition_swaps_only_operands_shown_to_be_A_to_A(bool typedTier)
    {
        var r = Snippets.Rewrite(CompositionSites, typedTier: typedTier);

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsEqualTo(typedTier).Because(r.Dump());

        int Composed(string method) => r.Catalog.Count(m => m.MethodName == method && m.Category == "Composition");

        // None of these operands is `A -> A`, and `trim >> trim` swaps to itself. A `list` and a
        // `seq` stage are `A -> A` for two different `A`s, a parameter or lambda's `trim` is
        // not the annotated one, and each `list<_>` annotation is a list of its own element.
        foreach (var method in new[]
        {
            "userFunctions",
            "leftCompose",
            "lambda",
            "moduleFunctions",
            "optionFunctions",
            "twice",
            "mixed",
            "shadowedParameter",
            "shadowedLambda",
            "holes"
        })
        {
            await Assert.That(Composed(method)).IsEqualTo(0).Because($"{method}:\n{r.Dump()}");
        }

        // Annotated `string -> string` functions and collection stages that keep their type swap
        // anywhere, an unannotated binding's result too, and a chain swaps at every link.
        await Assert.That(Composed("normalise")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(Composed("ordered")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(Composed("chained")).IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    public async Task Statement_removal_still_reaches_the_lines_of_other_computation_expressions()
    {
        var r = Snippets.Collect("""
            module Probe.Effects

            let log = ResizeArray<string>()

            let run () =
                async {
                    log.Add "start"
                    return log.Count
                }
            """);

        await Assert.That(r.Catalog.Count(m => m.Category == "BlockRemoval")).IsEqualTo(1).Because(r.Dump());
    }
}
