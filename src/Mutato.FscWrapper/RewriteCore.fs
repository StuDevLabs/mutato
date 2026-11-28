module Mutato.FscWrapper.RewriteCore

// FS0057: FSharpLexer is marked experimental in FCS. It is the only supported way to get
// token ranges, and the pin (43.12.204) is explicit — a shape change surfaces as a
// compile break here, not as wrong emitted code.
#nowarn "57"

// The F# rewrite core (E36 phase 3, promoted). Given the expanded fsc argv: parse each
// user source with FSharp.Compiler.Service (untyped AST only), collect tranche-1 and
// tranche-2 operator candidates with declaring-scope attribution, splice per-mutant schemata
// textually by AST range, prepend the injected runtime, and run a compile-error
// backstop against the REAL fsc (the judge IS the emitter — no FCS version-skew
// verdicts). Returns the rewritten argv for Program.fs to forward.
//
// Layout-sensitivity rules (M3, superseding the collapse era): a multi-line branch copy
// keeps its own line structure and is shifted RIGHT by one constant indent delta — the
// distance its first character travelled when the schema opener was spliced in front of
// it. Relative columns inside the copy are therefore preserved exactly, so every offside
// context the copy owns survives; the shift is always rightward, which no offside rule
// objects to, and the copy sits inside `( … )` besides. The screen that remains is the
// narrow one re-indentation genuinely cannot serve: multi-line string literals (indent
// lands INSIDE the value) and line-leading `#` directives. An FCS parse gate still
// catches what slips through before any fsc probe is spent.

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.CodeAnalysis.ProjectSnapshot
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open FSharp.Compiler.Tokenization

// ---------- typed tier (M6, docs/FSHARP-TYPED-TIER-COST.md §5) ----------

/// Per-file symbol-use index from ONE whole-project `ParseAndCheckProject`, keyed by the
/// use's start position — which is what every syntactic candidate already has in hand.
/// Deliberately narrow: it answers the questions the untyped AST gets *wrong*, and holds
/// only the uses that answer them, so the dictionary stays a rounding error against a
/// project's tens of thousands of symbol uses.
type TypeIndex =
    {
        /// (startLine, startColumn) of a `string`/`char`-typed value use.
        Stringish: HashSet<struct (int * int)>

        /// Canonical type key of a value use, keyed by the use's WHOLE range rather than its
        /// start. `Stringish` can afford start-keying because it only ever asks "is anything
        /// here a string" — but `x.Prop` produces TWO uses that start at the same column (the
        /// receiver `x`, and `Prop` whose range spans the whole `x.Prop`), and an exact
        /// same-type test that conflated them would compare the wrong pair. The end position
        /// separates them, and `SynExpr.Range` matches exactly one of the two by construction.
        Types: Dictionary<struct (int * int * int * int), string>

        /// Whole range of a use whose type is `A -> A -> _` with `A` free of generic
        /// parameters — a binary operator whose two operand positions are the SAME concrete
        /// type. Exchanging such an operator's operands cannot change the type of the
        /// application, which is the exact form of the pinned-result-type question (#239).
        SwapSafeOps: HashSet<struct (int * int * int * int)>

        /// Whole range of a use whose type is exactly `seq<_>` — `IEnumerable<_>` itself, not a
        /// `list`/`array`/`Dictionary` that merely satisfies it. Row 11's `Seq` half (#239):
        /// dropping a `Seq.*` stage is type-identical only when the pipeline's SOURCE is
        /// already a `seq`, because the original arm's `seq<'a>` is what the removed stage
        /// returns and F#'s flexible-type coercion into it happens inside the call.
        Sequences: HashSet<struct (int * int * int * int)>
    }

    static member Empty =
        {
            Stringish = HashSet()
            Types = Dictionary()
            SwapSafeOps = HashSet()
            Sequences = HashSet()
        }

    /// Recorded when one range carries two DIFFERENT canonical types. A canonical key always
    /// opens on `(` or a namespace character, so the leading space keeps this out of the
    /// value space entirely.
    static member Ambiguous = " ambiguous"

    member this.IsStringish(m: Range) =
        this.Stringish.Contains(struct (m.StartLine, m.StartColumn))

    /// The canonical type of the expression occupying exactly this range, or `None` when the
    /// typed pass did not run, did not resolve it, or could not canonicalise it. Every caller
    /// treats `None` as "decline to emit" — the tier's standing fail-open direction.
    member this.TryType(m: Range) =
        match this.Types.TryGetValue(struct (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn)) with
        // The ambiguity sentinel must not compare equal to ITSELF — two positions the index
        // could not resolve are not thereby the same type. Read it back out as unresolved.
        | true, k when k <> TypeIndex.Ambiguous -> Some k
        | _ -> None

    member this.IsSwapSafeOp(m: Range) =
        this.SwapSafeOps.Contains(struct (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn))

    member this.IsSeq(m: Range) =
        this.Sequences.Contains(struct (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn))

/// `string` and `char` reach FCS as F# type ABBREVIATIONS
/// (`Microsoft.FSharp.Core.string`), and an abbreviation has no CLR name at all —
/// `TryFullName` returns None, so a naive `Some "System.String"` match silently indexes
/// nothing and reads exactly like a project with no strings in it. Strip to the
/// underlying definition first. Guarded: the walk is over a chain the compiler owns, and
/// one malformed link must not cost the whole index.
///
/// **The compiler's own `StripAbbreviations()`, never a hand-rolled walk over
/// `TypeDefinition.AbbreviatedType`.** That property is the *declaration's* right-hand side,
/// so it carries the declaration's own generic PARAMETERS rather than this use's arguments:
/// `HttpContext option` strips to `Option<'T>`, `'T` is declined by `canonicalType`, and every
/// type with a generic abbreviation anywhere inside it silently falls out of the index. On
/// Giraffe that was `HttpHandler` — `HttpFunc -> HttpFunc`, and `HttpFuncResult` is
/// `Task<HttpContext option>` — so the whole middleware corpus indexed as unresolved while a
/// bare `string` still resolved and made the tier look like it was working. The sixth silent
/// no-op in this area (docs/FSHARP-TYPED-TIER-COST.md §5.2), and the only one where the
/// wrong answer came from an FCS property that has a correct sibling.
let internal stripAbbreviations (t: FSharpType) =
    try
        t.StripAbbreviations()
    with _ ->
        t

/// A structural key for a type, for the one question M6c's consumers ask: *are these two
/// expressions the same type?* Not a display form — two types are interchangeable here only
/// if their keys are equal, so the key must be canonical rather than readable.
/// `FSharpType.Format` is neither: it abbreviates, it elides namespaces by display context,
/// and it renders two unrelated generic parameters both as `'a`.
///
/// **Fails CLOSED**, unlike the index around it. `None` means "cannot canonicalise", and
/// every caller reads that as *decline to emit* — so an unrecognised shape costs one mutant,
/// never a wrong one. That is the same direction the syntactic screens err in, and it is what
/// makes the tier safe to consult from an emitter.
///
/// Generic parameters are declined rather than named. Two `'a`s are the same type only if
/// they resolve to the same parameter of the same enclosing generic, and a symbol use carries
/// no scope with which to check that — `Name` would happily equate the `'a` of one function
/// with the `'a` of another.
let rec internal canonicalType (depth: int) (t: FSharpType) : string option =
    // The recursion walks a graph the compiler owns; a pathological or cyclic instantiation
    // must cost this one lookup, not the build.
    if depth > 12 then
        None
    else
        try
            let t = stripAbbreviations t

            let args () =
                t.GenericArguments
                |> Seq.map (canonicalType (depth + 1))
                |> Seq.fold
                    (fun acc x ->
                        match acc, x with
                        | Some xs, Some k -> Some(k :: xs)
                        | _ -> None)
                    (Some [])
                |> Option.map List.rev

            if t.IsGenericParameter then
                None
            elif t.IsFunctionType then
                args () |> Option.map (fun a -> "(" + String.Join(" -> ", a) + ")")
            elif t.IsTupleType || t.IsStructTupleType then
                args () |> Option.map (fun a -> "(" + String.Join(" * ", a) + ")")
            elif t.HasTypeDefinition then
                match t.TypeDefinition.TryFullName with
                | Some n ->
                    args ()
                    |> Option.map (fun a ->
                        if List.isEmpty a then
                            n
                        else
                            n + "<" + String.Join(",", a) + ">")
                | None -> None
            else
                None
        with _ ->
            None

/// The canonical types of a curried function's first two argument positions, or `None` when
/// it does not have two or either one carries a generic parameter. The whole of the exact
/// pinned-result-type test (#239): a binary operator applied to `A` and `A` produces a result
/// the compiler fixes without reference to which operand went where, so exchanging them
/// cannot move the type of the site — and therefore cannot move the inferred signature of an
/// unannotated binding the site sits in result position of.
///
/// Asked of the OPERATOR rather than of the operands, which is what makes it answerable at
/// all: `setStatusCode 200 >=> x` has an application on its left, and an application is not a
/// symbol use, so no per-expression type exists for it (the boundary `sameTypeByIndex`
/// documents). The operator IS a use, and its declared type already says both operands are
/// `HttpHandler`.
///
/// Generic operators are declined rather than instantiated: `FSharpSymbolUse` carries no
/// instantiation, so `>>`'s type reads `('a -> 'b) -> ('b -> 'c) -> ('a -> 'c)` at every use
/// and `canonicalType` declines its parameters. That is the fail-closed direction — a `>>`
/// whose operands happen to share a type costs one mutant, never a whole file.
let internal operandTypes (t: FSharpType) =
    try
        let t = stripAbbreviations t

        if not t.IsFunctionType then
            None
        else
            let args = t.GenericArguments

            if args.Count < 2 then
                None
            else
                let rest = stripAbbreviations args.[1]

                if not rest.IsFunctionType || rest.GenericArguments.Count < 2 then
                    None
                else
                    match canonicalType 0 args.[0], canonicalType 0 rest.GenericArguments.[0] with
                    | Some a, Some b -> Some(a, b)
                    | _ -> None
    with _ ->
        None

/// Is this type `seq<_>` ITSELF? Row 11's `Seq` half (#239). Deliberately not "is it
/// enumerable": an `int list` satisfies `seq<int>` by coercion, and coercion is exactly what
/// makes dropping the stage a type CHANGE rather than a mutation.
let internal isSeqType (t: FSharpType) =
    try
        let t = stripAbbreviations t

        t.HasTypeDefinition
        && t.TypeDefinition.TryFullName = Some "System.Collections.Generic.IEnumerable`1"
    with _ ->
        false

// ---------- catalog transport (matches the CLI's WrapMutant shape exactly) ----------

type CatalogMutant =
    {
        Id: int
        DeclaringType: string
        MethodName: string
        Category: string
        Symbol: string
        Replacement: string
        File: string
        StartLine: int
        StartColumn: int
        EndLine: int
        EndColumn: int
        LineText: string
        Data: bool
        /// A hash of the code of the binding the mutant sits in (see `memberHash`): the run history reuses a
        /// verdict only while it is unchanged. Matches the C# front-end's catalog `Member`.
        Member: string
    }

// ---------- recovery record (#238) — the catalog's missing denominator ----------
//
// The catalog is a flat array of SURVIVING mutants, so everything the recovery paths
// throw away leaves no trace but a `say` line in build output. That makes the F# score
// unqualified: `883 mutants … 74.7%` reads as a statement about the library when it is
// one about the 42.1% of it that survived instrumentation (this record's own reading of
// Fantomas.Core: 873 of 2,076 candidates kept).
//
// This travels as a SIDECAR (`<catalog>.recovery`) rather than as a field on the catalog,
// which is a JSON array at the top level — the same shape and the same reason as the
// `.generated` sidecar the C# side already writes. Every existing catalog consumer is
// untouched by construction. csc-mutato writes the same record since #430
// (`Mutato.CscWrapper/Recovery.cs`) — keep the two shapes field for field.
//
// A bail writes one of these too. That is the other half: a bail writes no catalog at
// all, which on the CLI side is byte-identical to a project that genuinely had nothing
// to mutate.

/// Arms thrown away at ONE gate, with the diagnostic that caused it. `Reverted` marks the
/// wholesale case — the file's every remaining arm went, the culprit unidentified.
type RecoveryLoss =
    {
        Reason: string // "parse-gate" | "backstop" | "budget-exhausted"
        Dropped: int
        Reverted: bool
        Diagnostic: string
    }

type RecoveryFile =
    {
        File: string
        Collected: int
        Kept: int
        Losses: RecoveryLoss[]
    }

/// `Outcome` is "ok" or "bail"; on a bail `Reason` carries the verdict and every file's
/// `Kept` is zero, because a bail forwards the ORIGINAL argv and nothing is instrumented.
type RecoveryRecord =
    {
        Outcome: string
        Reason: string
        Collected: int
        Kept: int
        Files: RecoveryFile[]
    }

// ---------- text/offset helpers ----------

type private FileText = { Text: string; LineStarts: int[] }

let private mkFileText (text: string) =
    let starts = ResizeArray<int>()
    starts.Add 0

    for i in 0 .. text.Length - 1 do
        if text.[i] = '\n' then
            starts.Add(i + 1)

    {
        Text = text
        LineStarts = starts.ToArray()
    }

/// FCS ranges are 1-based lines / 0-based columns.
let private offsetAt (ft: FileText) (line: int) (col: int) =
    if line < 1 || line > ft.LineStarts.Length then
        -1
    else
        let off = ft.LineStarts.[line - 1] + col
        if off > ft.Text.Length then -1 else off

/// The 0-based column an absolute offset sits at — the other half of the indent delta.
let private columnAt (ft: FileText) (off: int) =
    let i = Array.BinarySearch(ft.LineStarts, off)
    let line = if i >= 0 then i else (~~~i) - 1
    off - ft.LineStarts.[line]

/// The 1-based line an absolute offset sits on.
let private lineAt (ft: FileText) (off: int) =
    let i = Array.BinarySearch(ft.LineStarts, off)
    (if i >= 0 then i else (~~~i) - 1) + 1

let private lineTextAt (ft: FileText) (line: int) =
    if line < 1 || line > ft.LineStarts.Length then
        ""
    else
        let s = ft.LineStarts.[line - 1]

        let e =
            if line < ft.LineStarts.Length then
                ft.LineStarts.[line]
            else
                ft.Text.Length

        ft.Text.Substring(s, e - s).TrimEnd('\r', '\n')

// ---------- candidates ----------

/// One catalogued mutant: a replacement, the sub-range of the site it replaces, and the id
/// the Sel-chain dispatches on. N of these share a Cand — the site is collected once, and
/// the site's whole slice is copied once per Mut into the schema chain.
///
/// The RANGE belongs here rather than on the Cand, and that is not tidiness: two candidates
/// over the same span are sorted by `nest` into a parent and a child, and `render` splices a
/// sub-range replacement into the gaps BETWEEN a site's children — so a parent whose child
/// covers its whole slice has no gap left, and its arm renders identical to the original.
/// Catalogued, dispatched, unkillable. That is the M1 phantom reached from a third direction
/// (M1 found it in duplicate lambda bodies, T1 in whole-span rows), and the answer is the
/// same one M2 reached: a SITE owns a replacement SET, and a replacement is a range plus a
/// text. `--pattern-constants` is the first row that needs it — N constants inside one
/// `match` are N mutants of the one site, since the match IS the site.
/// `Display` is the Symbol column's left-hand side — the text this replacement replaces,
/// which is per-MUT for the same reason the range is. It was a per-CAND `display` argument
/// until #191, threaded through every row; every row passed the source text at its own
/// replacement range, so it is derived here instead of asked for.
type private Mut =
    {
        Id: int
        NewOp: string
        OpStart: int
        OpEnd: int
        Display: string
    }

type private Cand =
    {
        Muts: Mut list
        Start: int
        End: int
        Category: string
        DeclaringType: string
        MethodName: string
        /// See `CatalogMutant.Member`.
        Member: string
        Line: int
        Col: int
        EndLine: int
        EndCol: int
        MultiLine: bool
        /// Text emitted immediately BEFORE the schema's opening paren. Empty for every row
        /// but row 14, which needs `do ` — see the `SynExpr.Sequential` branch.
        Prefix: string
        /// Text wrapped around the ELSE (original) arm — `("ignore (", ")")` for row 14, `("", "")`
        /// everywhere else. Row 14 replaces a STATEMENT head with `()`, so the two `if` arms are
        /// `unit` (mutated) against the head's own type (original); when that head is non-unit —
        /// legal, only an FS0020 warning — the arms fail to unify (FS0001). `ignore` collapses the
        /// original arm to `unit` without altering its side effects. See the `SynExpr.Sequential`
        /// branch.
        ElseWrap: string * string
    }

/// The replacement SET per operator — every entry becomes its own catalogued mutant at
/// the site, dispatched by the Sel-chain (see `render`). Keyed by the operator names the
/// parser produces for infix applications; categories match the C# engine's catalog
/// vocabulary.
///
/// Comparisons carry {boundary shift, negation} — byte-identical to the C# engine's pair
/// (`Support.cs:601-604`) and to Stryker's `LessThanBoundary`/`LessThanNegation`. M2 shipped
/// a third arm, the direction flip, and #198 retired it: for `a < b` the shift `<=` differs
/// only at `a = b`, the flip `>` only at `a <> b`, and the negation `>=` everywhere — so
/// with all three emitted the negation's kill-set is the union of its siblings' and one arm
/// is redundant by construction. The pair that survives is a coarse probe gating a fine one:
/// the negation asks whether the site's result is observed at all, the shift whether the
/// edge is exercised. The flip is the arm F# added, so F# is where it goes.
let private opSwap =
    dict
        [
            "op_Addition", ([ "-" ], "Arithmetic")
            "op_Subtraction", ([ "+" ], "Arithmetic")
            "op_Multiply", ([ "/" ], "Arithmetic")
            "op_Division", ([ "*" ], "Arithmetic")
            "op_Modulus", ([ "*" ], "Arithmetic")
            "op_LessThan", ([ "<="; ">=" ], "Comparison")
            "op_LessThanOrEqual", ([ "<"; ">" ], "Comparison")
            "op_GreaterThan", ([ ">="; "<=" ], "Comparison")
            "op_GreaterThanOrEqual", ([ ">"; "<" ], "Comparison")
            "op_Equality", ([ "<>" ], "Equality")
            "op_Inequality", ([ "=" ], "Equality")
            "op_BooleanAnd", ([ "||" ], "Logical")
            "op_BooleanOr", ([ "&&" ], "Logical")
        ]

let private opIdent (e: SynExpr) =
    match e with
    | SynExpr.Ident id -> Some(id.idText, id.idRange)
    | SynExpr.LongIdent(_, SynLongIdent([ id ], _, _), _, m) -> Some(id.idText, m)
    | _ -> None

// ---------- tranche 2: the module-function tables (rows 10 and 11) ----------
// Both rows key on a MODULE-QUALIFIED name — `List.exists`, `Seq.filter` — which is what
// makes them textual: the qualifier names the signature, so the swap needs no types. An
// unqualified `exists` (from `open List`, or a user function of the same name) is left
// alone; the qualifier IS the evidence.

/// The collection modules whose members share one signature per name — `List.exists`,
/// `Array.exists` and `Seq.exists` differ only in the collection they take.
let private seqModules =
    HashSet<string>([ "List"; "Array"; "Seq" ], StringComparer.Ordinal)

/// Row 10 — sibling swaps valid in ALL of `List`/`Array`/`Seq`: each pair is present in
/// every one of the three modules with IDENTICAL signatures, so a compiling original
/// guarantees a compiling sibling — the same closure property M2's relational set rests on,
/// and the reason this row can ship untyped.
///
/// Two of the roadmap's fourteen pairs are NOT in the table, because they fail G1 outright:
///  * `fold ↔ foldBack` — the folder's arguments are the other way round
///    (`('s -> 'a -> 's) -> 's -> 'a list -> 's` against `('a -> 's -> 's) -> 'a list -> 's -> 's`),
///    so the swap is a type error except where the state and element types coincide;
///  * `filter ↔ except` — `except` takes the items to remove (`seq<'a>`), not a predicate.
/// Both were ranked from name symmetry rather than from signatures. A pair that only
/// sometimes type-checks is the worst kind for F#, where the failure unit is the whole file.
let private seqFnSwap =
    dict
        [
            "exists", "forall"
            "forall", "exists"
            "head", "last"
            "last", "head"
            "tryHead", "tryLast"
            "tryLast", "tryHead"
            "find", "findBack"
            "findBack", "find"
            "findIndex", "findIndexBack"
            "findIndexBack", "findIndex"
            "tryFind", "tryFindBack"
            "tryFindBack", "tryFind"
            "tryFindIndex", "tryFindIndexBack"
            "tryFindIndexBack", "tryFindIndex"
            "sort", "sortDescending"
            "sortDescending", "sort"
            "sortBy", "sortByDescending"
            "sortByDescending", "sortBy"
            "max", "min"
            "min", "max"
            "maxBy", "minBy"
            "minBy", "maxBy"
            "take", "skip"
            "skip", "take"
            "takeWhile", "skipWhile"
            "skipWhile", "takeWhile"
            "reduce", "reduceBack"
            "reduceBack", "reduce"
        ]

/// Row 10, the "where it fits" half: `Option` and `Result` carry the same-signature pairs
/// their own surface offers. `isSome`/`isNone` and `isOk`/`isError` are the sharpest
/// mutants in the row — a single token, exactly inverted semantics, `'a option -> bool`
/// either way.
///
/// `ValueOption` shares the table rather than getting its own: FSharp.Core gives the struct
/// module the same four names at the same shapes (`'a voption` in place of `'a option`), so
/// the closure property the row rests on holds there identically. #281's finding is that
/// `voption` is invisible everywhere the set was ranked on Giraffe, and this is the same
/// blindness one row over.
let private optionFnSwap =
    dict
        [
            "exists", "forall"
            "forall", "exists"
            "isSome", "isNone"
            "isNone", "isSome"
        ]

let private resultFnSwap = dict [ "isOk", "isError"; "isError", "isOk" ]

/// Row 8 — the option-construction case keyed to the empty case of its OWN option type.
/// `Some`/`None` and `ValueSome`/`ValueNone` are two spellings of one law and one category;
/// what they are not is interchangeable, `option` and `voption` being distinct types.
let private optionNone = dict [ "Some", "None"; "ValueSome", "ValueNone" ]

let private moduleFnSibling (moduleName: string) (fnName: string) =
    let table =
        if seqModules.Contains moduleName then
            Some seqFnSwap
        elif moduleName = "Option" || moduleName = "ValueOption" then
            Some optionFnSwap
        elif moduleName = "Result" then
            Some resultFnSwap
        else
            None

    match table with
    | Some t ->
        match t.TryGetValue fnName with
        | true, v -> Some v
        | _ -> None
    | None -> None

/// The modules whose stages row 11 may DELETE. `Seq` is deliberately absent, and the reason
/// is the schema rather than the pipeline: a whole-span replacement becomes one arm of an
/// `if`, so it must be type-IDENTICAL to the slice it replaces, not merely acceptable to
/// whatever consumes it. `List.filter p` is exactly `'a list -> 'a list`, so deleting it
/// leaves the two arms agreeing; `Seq.filter p` takes `#seq` and returns `seq`, so on the
/// `int[]` or `int list` that F# happily coerces into it the arms come out `int array`
/// against `int seq` and the site fails to compile (measured — FS0001 on exactly this
/// shape). Whether the input is already a `seq` is not decidable without types, which is
/// what makes `Seq` stages a typed-tier row rather than an untyped one — they ship under
/// `isSeqSource` (#239), so this set is the half that needs no types at all.
let private pipelineStageModules =
    HashSet<string>([ "List"; "Array" ], StringComparer.Ordinal)

/// Row 12 — the composition operators. Matched on the source TOKEN rather than on the
/// mangled operator name, because half the row is user-defined: `>>`/`<<` are FSharp.Core's
/// (`op_ComposeRight`/`op_ComposeLeft`), while `>=>`/`<=<` are the Kleisli spelling every
/// F# web/effect library defines for itself (Giraffe's `HttpHandler` composition, FSharpPlus,
/// Suave). The token is the same in either case and needs no name table.
let private composeOps =
    HashSet<string>([ ">>"; "<<"; ">=>"; "<=<" ], StringComparer.Ordinal)

/// Row 11 — the endomorphic pipeline stages, each with the number of arguments that must
/// already be APPLIED for the stage to be `'a coll -> 'a coll`. `List.filter` on its own is
/// not a stage; `List.filter p` is. Arity is the other half of the type argument:
/// under-applied, the site is a partial application and dropping it changes the pipeline's
/// type; over-applied, it is not the stage shape at all.
let private pipelineStageArity =
    dict
        [
            "rev", 0
            "sort", 0
            "sortDescending", 0
            "distinct", 0
            "sortBy", 1
            "sortByDescending", 1
            "sortWith", 1
            "distinctBy", 1
            "filter", 1
            "where", 1
            "truncate", 1
            "take", 1
            "skip", 1
            "takeWhile", 1
            "skipWhile", 1
        ]

// ---------- tranche 3: the BCL surface (rows 15-17) ----------
// F# calls the same BCL C# does, so these rows are the C# roadmap's tranche-1 row 2 (string
// methods) and tranche-3 rows 11-12 (`Math.*`, `DateTime`/`TimeSpan` unit swaps), plus the
// one BCL table the C# front-end had shipped before them — its `SiblingSwap.Linq`, in the instance
// spelling F# reaches through `System.Linq`.
//
// **One law, two spellings**, the same resolution the M5 carve-out registry reached: the
// front-ends share no assembly, and a third deployed dll carrying thirty strings would buy
// less than it costs. Row 15's C# half is `SiblingSwap.StringMethods` in
// `Mutato.CscWrapper/SiblingSwap.cs` (#410), and row 17's is `SiblingSwap.Math` (#419) and
// `SiblingSwap.DateTime` (#420) there, each copied from the tables below entry for entry.
// Change one, change the other.
//
// What C# proves with the semantic model, this front-end proves by CLOSURE UNDER OVERLOAD:
// every pair below has an arity-and-type-matching sibling for each of the original's
// overloads, so a compiling original guarantees a compiling swap — the same property that
// makes M2's relational set and row 10's collection siblings drop-free. The one pair that
// is closed only above zero arguments is named in `siblingNeedsArgument`. A receiver that
// is not the BCL type at all (a user `StartsWith`) is the backstop's business: the sibling
// is missing, so the arm is an FS0039 on the mutated line and drops attributably — none of
// these swaps changes the site's result TYPE, which is what keeps the failure local (the
// row-12 side of the rows 12/13 boundary, not the row-13 side).

/// Instance-method sibling swaps: `s.StartsWith(p)` → `s.EndsWith(p)`. A single-token
/// replacement inside the call, like row 10's module-qualified names — no expression
/// duplication and no layout risk, whatever the argument list looks like.
///
/// The SITE is the whole application, never the member access on its own, and that is not a
/// style choice: `Math.Floor` on its own is a method GROUP, and a schema that dispatches
/// between two of them (`(if … then Math.Ceiling else Math.Floor) x`) is FS0041, "a unique
/// overload could not be determined". Row 10 gets away with the bare name because an F#
/// module function IS a value; a .NET method is not one until it is applied.
let private instanceMethodSwap =
    dict
        [
            // Row 15 — System.String. Every pair is mirrored across the whole overload set
            // (`StartsWith(string)`, `(string, StringComparison)`, `(char)` … all have an
            // `EndsWith` twin), and every pair returns what its sibling returns. The C# copy is
            // `SiblingSwap.StringMethods` (Mutato.CscWrapper/SiblingSwap.cs): keep the two in step.
            // The tables match, but C# emits less from the same one: it proves each site's
            // overload has a twin, so it skips net10's `IndexOf(char, StringComparison)`, which
            // has no `LastIndexOf` twin (here, a compile error on the mutated line that the
            // backstop drops). It also skips `IndexOf`/`LastIndexOf` used as a whole-string
            // existence test (`<> -1`, `>= 0`): both methods agree there, so the corpus read
            // those mutants as equivalents (docs/wayfinder/STRING-METHOD-SWAP.md).
            "StartsWith", ("EndsWith", "StringMethod")
            "EndsWith", ("StartsWith", "StringMethod")
            "ToUpper", ("ToLower", "StringMethod")
            "ToLower", ("ToUpper", "StringMethod")
            "ToUpperInvariant", ("ToLowerInvariant", "StringMethod")
            "ToLowerInvariant", ("ToUpperInvariant", "StringMethod")
            "TrimStart", ("TrimEnd", "StringMethod")
            "TrimEnd", ("TrimStart", "StringMethod")
            "PadLeft", ("PadRight", "StringMethod")
            "PadRight", ("PadLeft", "StringMethod")
            "IndexOf", ("LastIndexOf", "StringMethod")
            "LastIndexOf", ("IndexOf", "StringMethod")
            // Row 17, instance half — `DateTime`/`DateTimeOffset`/`TimeSpan` arithmetic. The
            // float-taking adders are one closed family and the int-taking ones another, so the
            // pairs never cross between them: `AddDays 1.5` is legal, `AddMonths 1.5` is not.
            // The C# copy is `SiblingSwap.DateTime` (Mutato.CscWrapper/SiblingSwap.cs, #420): keep
            // the two in step. C# emits less from the same table: it skips a constant zero amount
            // (`AddDays(0)`), which is zero in every unit.
            "AddDays", ("AddHours", "DateTime")
            "AddHours", ("AddDays", "DateTime")
            "AddMinutes", ("AddSeconds", "DateTime")
            "AddSeconds", ("AddMinutes", "DateTime")
            "AddMilliseconds", ("AddSeconds", "DateTime")
            "AddYears", ("AddMonths", "DateTime")
            "AddMonths", ("AddYears", "DateTime")
            // The C# front-end's own `SiblingSwap.Linq` table, read as instance calls. Idiomatic F# reaches
            // for `Seq.*` (row 10) far more often, so this is the thin half of the row — but it
            // is the one table this tranche genuinely REUSES rather than originates, and it costs
            // nothing to carry. `Count → LongCount` stays out for the reason the C# table names:
            // it changes the result type. Not yet mirrored here: C#'s `SiblingSwap.LinqExtended`
            // (#414: `MaxBy`/`MinBy`, `Order`/`OrderDescending`, `SkipLast`/`TakeLast`,
            // `Append`/`Prepend`, `Union`/`Intersect`, `Concat`/`Except`, `Count → Sum`). C# binds
            // each of those before offering it; `Except` with a comparer has no `Concat` twin and
            // `Count → Sum` holds only over ints, so neither is closed under overload.
            "First", ("Last", "Linq")
            "Last", ("First", "Linq")
            "FirstOrDefault", ("LastOrDefault", "Linq")
            "LastOrDefault", ("FirstOrDefault", "Linq")
            "Single", ("First", "Linq")
            "SingleOrDefault", ("FirstOrDefault", "Linq")
            "Min", ("Max", "Linq")
            "Max", ("Min", "Linq")
            "OrderBy", ("OrderByDescending", "Linq")
            "OrderByDescending", ("OrderBy", "Linq")
            "ThenBy", ("ThenByDescending", "Linq")
            "ThenByDescending", ("ThenBy", "Linq")
            "Any", ("All", "Linq")
            "All", ("Any", "Linq")
            "Skip", ("Take", "Linq")
            "Take", ("Skip", "Linq")
            "SkipWhile", ("TakeWhile", "Linq")
            "TakeWhile", ("SkipWhile", "Linq")
        ]

/// Row 17's static half, keyed by the TYPE qualifying the call — the identifier immediately
/// left of the method name, which is `Math` in both `Math.Min(a, b)` and `System.Math.Min(a,
/// b)`. Consulted BEFORE `instanceMethodSwap`, because `Min`/`Max` are in both tables and one
/// site must not be collected twice.
///
/// **`Math.Round ↔ Math.Truncate` is closed only at one argument** (#419). `Round` has 1-, 2-
/// and 3-argument overloads (`digits`, `MidpointRounding`) while `Truncate` has only the
/// 1-argument form, so the swap compiles at some sites and not at others — the worst kind of
/// pair on F#, where the failure unit is the whole file. `siblingNeedsOneArgument` screens it
/// to the one-argument call, where both overloads (`float`, `decimal`) have a twin. `Abs`,
/// `Sign` and the trig family have no same-signature opposite at all.
///
/// The C# copies are `SiblingSwap.Math` (#419) and the `TimeSpan` table of
/// `SiblingSwap.DateTime` (#420) in Mutato.CscWrapper/SiblingSwap.cs: keep them in step. C#
/// proves each overload against the semantic model instead, so it also reads `MathF`, which
/// has no qualifier here, and it skips a rounding of an integral value
/// (`Math.Floor(float (a / b))`) and a zero `TimeSpan` amount as equivalents.
///
/// Every `TimeSpan.From*` factory but `FromTicks` takes a `float` and returns a `TimeSpan`,
/// so the unit swap is total; `FromTicks` is `int64` and has no same-typed sibling.
/// `DateTime.Now ↔ UtcNow` is NOT here — the C# roadmap G2-rejects it as an equivalent-mutant
/// factory, and a rejection is not resurrected by a new front-end.
let private staticFnSwap =
    dict
        [
            "Math",
            (dict
                [
                    "Min", "Max"
                    "Max", "Min"
                    "Floor", "Ceiling"
                    "Ceiling", "Floor"
                    "Round", "Truncate"
                    "Truncate", "Round"
                ],
             "Math")
            "TimeSpan",
            (dict
                [
                    "FromDays", "FromHours"
                    "FromHours", "FromDays"
                    "FromMinutes", "FromSeconds"
                    "FromSeconds", "FromMinutes"
                    "FromMilliseconds", "FromSeconds"
                ],
             "DateTime")
        ]

/// The one sibling in the table above that is not closed at zero arguments:
/// `Enumerable.All` always takes a predicate, while `Any` has both forms. This is the F#
/// spelling of the arity check the C# side runs against the semantic model (`SiblingExists`
/// in `Support.cs`, added there after `Any()` → `All()` emitted uncompilable calls on
/// Brighter); untyped, the only arity fact in reach is whether the call passes `()`.
let private siblingNeedsArgument =
    HashSet<string>([ "All" ], StringComparer.Ordinal)

/// The static pair that is closed only at ONE argument: `Math.Truncate` has no `digits` or
/// `MidpointRounding` overload, so `Round(x, 2)` has no swap and `Round(x)` does. Untyped, a
/// tupled argument is how the arity shows.
let private siblingNeedsOneArgument =
    HashSet<string>([ "Round"; "Truncate" ], StringComparer.Ordinal)

let private isOneArgument (arg: SynExpr) =
    match arg with
    | SynExpr.Paren(SynExpr.Tuple _, _, _, _)
    | SynExpr.Tuple _
    | SynExpr.Const(SynConst.Unit, _) -> false
    | _ -> true

/// Methods whose adjacent parameters share a type BY SIGNATURE, whatever the arguments are —
/// the second way row 13 can prove a pair same-typed without a compiler, and the operand-swap
/// half of row 16. Keyed by name AND by exact argument count, because the count is what fixes
/// the overload: both 2-argument `String.Replace` overloads are `(string, string)` or
/// `(char, char)`, while the 3-argument `Regex.Replace(input, pattern, replacement)` is a
/// different method this table deliberately does not claim.
let private sameTypeArgMethods = dict [ "Replace", 2 ]

// ---------- gated operators (#191) ----------
// The rubric's opt-in valve, mechanised. Every row below clears both law-gates and fails a
// Stage-2 floor — noise (N) or value (V) — so it ships behind a flag with the floor named,
// which is a disposition and never a rejection. Promotion to default-on takes measured
// corpus evidence: a survivor-noise ratio from a real run, not a re-argued a-priori walk.
//
// ONE env entry carries the whole set (`MUTATO_GATED`, a CSV of flag names) rather than one
// per row. The CLI still spells them as separate booleans, exactly as the C# front-end's
// `--numeric-literals` / `--data-detail` do — one law, two spellings again — and they
// collapse to a single list at the wrapper boundary, so the sixth gated row costs a table
// entry instead of a plumbing pass through six files. It is not a levels system: there are
// no tiers, only per-operator dispositions, which is the line #182 draws.

/// `--blank-predicates` — roadmap row 18, handed over from tranche 3 (#190) because it needed
/// a flag and tranche 3 had nowhere to put one. Floor **N**, the same one the C# walk gives
/// it: the two predicates differ only on whitespace-only input, which suites rarely pin, so
/// the row leans survivor. Closure under overload is trivial — each is the single
/// `string -> bool` static on `System.String`.
///
/// Kept apart from `staticFnSwap` rather than flagged inside it: a gated pair must be
/// invisible to the default walk, and a table the emitter consults unconditionally cannot
/// express that without a per-entry disposition column no other row needs.
let private gatedStaticFnSwap =
    dict
        [
            "String",
            (dict [ "IsNullOrEmpty", "IsNullOrWhiteSpace"; "IsNullOrWhiteSpace", "IsNullOrEmpty" ], "StringMethod")
        ]

/// `--option-defaults` — neutralising the fallback: `Option.defaultValue d x` → `d`,
/// `defaultArg x d` → `d`. Keyed by dotted callee name to the 0-based index of the DEFAULT
/// argument, which is also the replacement text.
///
/// Floor **N**: observable only where the `Some` path is both exercised and asserted, and
/// most defaulting code defaults on the common path. Type-total in exchange — both functions
/// return their default's own type, so the arm is type-IDENTICAL to the site (the tranche-2
/// law) and the row needs neither the pinned guard nor the typed tier.
///
/// The `voption` spellings ride along for the same reason `ValueOption` shares row 10's
/// sibling table: same names, same argument order, same totality (`defaultValueArg` is
/// `defaultArg` with a struct option). Adding them is a table entry, so #281 takes them
/// while it is in here; the row's own gated disposition is untouched.
let private optionDefaultArg =
    dict
        [
            "Option.defaultValue", 0
            "ValueOption.defaultValue", 0
            "defaultArg", 1
            "defaultValueArg", 1
        ]

/// The element count above which a collection literal stops being a literal and becomes a
/// data TABLE — the C# front-end's `DataTableMinElements` (`Mutato.CscWrapper/Support.cs`),
/// carried across verbatim so the two front-ends draw the boundary in the same place.
///
/// Above it, `--collection-literals` and `--pattern-constants` both decline the site and say
/// so in the log rather than emitting per-element mutants: that is the data-table problem in
/// its F# spelling, and its answer is the A3 collapse HOM, which this front-end does not have.
/// Not yet mirrored here either: C#'s range-table collapse (#613, `RangeTables.cs`), so a long
/// `||` chain of constant ranges still mutates term by term in F#.
let private SmallCollectionMax = 8

/// An APPLIED `.Method(…)` call in the two spellings F# gives one, reduced to what tranche 3
/// needs: the qualifying identifier (a type name for a static call, the receiver's own name
/// otherwise), the method's `Ident`, the range the RECEIVER TEXT occupies, the argument, and
/// the whole application.
///
/// The two spellings are not interchangeable and nothing in the source says which one you
/// have: FCS folds a dotted chain of plain identifiers into ONE `SynExpr.LongIdent`
/// (`s.StartsWith`, `Math.Min`, `h.Inner.Replace`), and reaches for `SynExpr.DotGet` only
/// when the receiver is an expression rather than a name (`f().Trim()`,
/// `(a + b).ToString()`). A branch that knows about `DotGet` alone collects **nothing** on
/// ordinary code — measured, on every fixture in `Tranche3Tests`.
///
/// The receiver range is built rather than taken, because in both spellings the receiver
/// TEXT and the receiver EXPRESSION differ: `h.Inner.Replace(a, b)` has `h` for an expression
/// and `h.Inner` for a receiver, so an arm built from the expression would silently drop the
/// `.Inner` — a mutant that compiles and means something else, the one failure mode no gate
/// catches.
let private bclCall (e: SynExpr) =
    match e with
    | SynExpr.App(_, false, SynExpr.LongIdent(_, SynLongIdent(ids, _, _), _, _), arg, mFull) when List.length ids >= 2 ->
        let n = List.length ids
        Some(ids.[n - 2].idText, List.last ids, Range.unionRanges ids.[0].idRange ids.[n - 2].idRange, arg, mFull)
    | SynExpr.App(_, false, SynExpr.DotGet(objExpr, _, SynLongIdent(ids, _, _), _), arg, mFull) when not ids.IsEmpty ->
        let n = List.length ids

        let recv =
            if n = 1 then
                objExpr.Range
            else
                Range.unionRanges objExpr.Range ids.[n - 2].idRange

        Some((if n >= 2 then ids.[n - 2].idText else ""), List.last ids, recv, arg, mFull)
    | _ -> None

// ---------- carve-out registry (M5) ----------
// Two rules, both applied at COLLECTION time so a carved literal never reaches the
// backstop: one is a type law that would otherwise cost whole-file reverts, the other the
// never-asserted-text rule the C# front-end already runs.
//
// One registry, two spellings. The C# half is `Mutato.CscWrapper/CarveOuts.cs` (#409),
// consulted by String and BlockRemoval the way `diagnosticMessageFns` / `printOnlyFns`
// are consulted here by the literal carve and `isDiagnosticHead`, and the two are
// deliberately kept in step by hand: the front-ends share no assembly, and a third
// deployed dll carrying twenty strings would buy less than it costs. Change one, change
// the other. Not yet mirrored here: C#'s `Trace.*` (bar `Assert`/`Fail`), `Debug.Write*` and
// `GC.SuppressFinalize` rows, and the marker C# gives an empty string (`""`, `string.Empty`),
// which the String row below skips. Invariants (`Carve.Invariant`) are `isInvariantCall`.
// Not a carve-out, but not yet mirrored here either: C#'s await guard (#540,
// `Mutato.CscWrapper/AwaitGuard.cs`), which routes every wait on a task through
// `MutantContext.Guard`; F# weaves no guard (see InjectedMutantContext.fs), so an F# mutant
// that never completes a task still rides the overstay watchdog to a hard kill.
// Nor C#'s default-on InitializerValue row (#553, `Mutato.CscWrapper/InitializerValue.cs`):
// a local's computed initializer there takes the Return family's value (`!(e)`, `0`, `""`,
// `null` for an annotated `T?`), so the result of a BCL or library call is mutated. Here a
// `let` binding keeps its computed value, and only the call's arguments are mutated.

/// The 0-based index of the FORMAT argument per printf-family function. Emptying it is a
/// **type error**, not a mutant: the literal's type is a `PrintfFormat<…>` whose type
/// arguments encode the conversion specifiers, so `sprintf "%s" x` → `sprintf "" x` fails
/// to compile. G1-rejected in the roadmap, carved out here.
/// Positional rather than blanket: `sprintf "%s" "plain"` still mutates `"plain"`.
///
/// A format-POSITION registry and nothing more — seven of these thirteen raise, or write
/// somewhere the caller owns, so nothing may read it as a statement of what a call *does*.
/// That question is `printOnlyFns`', and reading this dictionary for it was #290.
let private printfFormatArg =
    dict
        [
            "printf", 0
            "printfn", 0
            "sprintf", 0
            "eprintf", 0
            "eprintfn", 0
            "failwithf", 0
            "fprintf", 1
            "fprintfn", 1
            "bprintf", 1
            "kprintf", 1
            "ksprintf", 1
            "kfprintf", 2
            "kbprintf", 2
        ]

/// The type characters F#'s `Printf` module accepts after a conversion's flags, width and
/// precision — the C-shaped numeric set plus F#'s own `%A`/`%O` (structured/object), `%a`
/// (a custom `TextWriter -> 'T -> unit` formatter), `%t` (a thunk) and `%B` (binary, F# 8).
///
/// A string scanned by `IndexOf` is the membership test at this size: 21 chars is three
/// vector compares, where a `HashSet<char>` pays a hash and an indirection per probe and
/// measured 2× slower on 72M lookups. The set is a constant, so it never leaves L1.
let private printfTypeChars = "bscdiuxXoBeEfFgGMOAat"

/// Does this literal's text carry a printf conversion specifier?
///
/// The name-INDEPENDENT half of the printf law. `printfFormatArg` knows the BCL's thirteen
/// functions, and that is all a name list can ever know: every substantial F# codebase
/// wraps printf (`dprintf`, `logf`, `tracef`, `debugf`), and each wrapper escapes the list
/// and takes the format literal's type law with it — 71 of Fantomas.FCS's 90 attributable
/// drops were one `dprintf` (#214). A specifier is a distinctive enough shape to key on
/// directly.
///
/// Scans for `%`, then the F# conversion grammar: flags `[-+0 #]*`, width `[0-9]*` or `*`,
/// optional `.` precision, then a type character. `%%` is the escape for a literal percent
/// — it carries no argument, so an all-`%%` literal empties to a format of the same type
/// and is deliberately NOT matched; both of its characters are consumed so the second `%`
/// cannot start a phantom conversion.
///
/// Tuned to err WIDE, per the registry's standing asymmetry: an over-screened literal costs
/// exactly one mutant, while an under-screened one costs a backstop drop and — if it is the
/// only candidate in its file — the whole file. `"50% off"` reads as `% o` (space flag,
/// octal) and loses its mutant; that is the trade, taken knowingly.
let internal hasPrintfSpecifier (s: string) =
    let mutable i = 0
    let mutable found = false

    while not found && i < s.Length do
        if s.[i] <> '%' then
            i <- i + 1
        else
            let mutable j = i + 1

            while j < s.Length
                  && (s.[j] = '-' || s.[j] = '+' || s.[j] = '0' || s.[j] = ' ' || s.[j] = '#') do
                j <- j + 1

            if j < s.Length && s.[j] = '*' then
                j <- j + 1
            else
                while j < s.Length && Char.IsDigit s.[j] do
                    j <- j + 1

            if j < s.Length && s.[j] = '.' then
                j <- j + 1

                if j < s.Length && s.[j] = '*' then
                    j <- j + 1
                else
                    while j < s.Length && Char.IsDigit s.[j] do
                        j <- j + 1

            if j < s.Length && printfTypeChars.IndexOf s.[j] >= 0 then
                found <- true

            i <- if j < s.Length && s.[j] = '%' then j + 1 else i + 1

    found

/// Message-carrying functions whose string arguments are human-facing diagnostic text no
/// assertion inspects — blanking them manufactures survivors. The F# spelling of the C#
/// exception-ctor / `ILogger.Log*` / `Debug.Assert` carve-out; `failwithf` appears here as
/// well as above so its *value* arguments are covered too, not just its format.
let private diagnosticMessageFns =
    HashSet<string>(
        [
            "failwith"
            "failwithf"
            "invalidArg"
            "invalidOp"
            "nullArg"
            // ILogger — the exact C# list.
            "Log"
            "LogTrace"
            "LogDebug"
            "LogInformation"
            "LogWarning"
            "LogError"
            "LogCritical"
        ],
        StringComparer.Ordinal
    )

/// The names a diagnostic statement may be SCREENED on: the printf functions that write to
/// this process's console, plus `sprintf`, which writes nowhere at all.
///
/// Written out by hand rather than derived from `printfFormatArg` minus the raisers, because
/// that dictionary answers *where the format argument is* — a type law — and says nothing
/// about what the call does. Seven of its thirteen names are effectful in a way a test can
/// see: `kprintf`/`ksprintf`/`kfprintf`/`kbprintf` hand the formatted string to a
/// **continuation**, which may raise or mutate (`if c then Printf.kprintf (fun s -> raise
/// (Exception s)) "bad %d" n` is a guard, not a print), and `fprintf`/`fprintfn`/`bprintf`
/// write into a writer or buffer the **caller** owns — which is how `Fantomas.FCS`'s
/// `Parse.fs` builds the parse error a user reads, `if not foundInContext then Printf.bprintf
/// os "…"`. `failwithf` is the same objection from the raising side: it carries a format, so
/// it lives in `printfFormatArg`, and `if c then failwithf "…"` is control flow.
///
/// The whitelist is the fail-CLOSED direction, and this set is where that asymmetry is
/// spent: a name it declines costs one manufactured survivor, which the score shows, while a
/// name it should have declined costs a real mutant, which nothing shows (#290).
let private printOnlyFns =
    HashSet<string>([ "printf"; "printfn"; "eprintf"; "eprintfn"; "sprintf" ], StringComparer.Ordinal)

/// The applied function's dotted name and its arguments in source order — the shape both
/// carve-outs key on. Unwinds the App spine (`f a b` nests left), resolves the head
/// through `Ident`/`LongIdent`/`DotGet`/`TypeApp`, and flattens a single parenthesised
/// tuple argument so `Debug.Assert(cond, "msg")` reads positionally exactly like
/// `failwithf fmt x`. Infix applications are not calls — they are the operator branch's
/// business — so `isInfix = true` ends the spine.
///
/// The third component is whether that flattening happened, i.e. whether the call is
/// TUPLED rather than curried. Every consumer but wrapper discovery ignores it; discovery
/// needs it because an F# printf wrapper is curried by construction, and `s.Replace("%2F",
/// "/")` reads exactly like a two-argument format call once the tuple is flattened away.
let private appCallEx (e: SynExpr) : (string list * SynExpr list * bool) option =
    let rec headNames (h: SynExpr) =
        match h with
        | SynExpr.Ident id -> [ id.idText ]
        | SynExpr.LongIdent(longDotId = SynLongIdent(ids, _, _)) -> ids |> List.map (fun i -> i.idText)
        | SynExpr.DotGet(longDotId = SynLongIdent(ids, _, _)) -> ids |> List.map (fun i -> i.idText)
        | SynExpr.TypeApp(expr = inner) -> headNames inner
        | SynExpr.Paren(inner, _, _, _) -> headNames inner
        | _ -> []

    let rec spine (h: SynExpr) (acc: SynExpr list) =
        match h with
        | SynExpr.App(_, false, f, x, _) -> spine f (x :: acc)
        | _ -> h, acc

    match e with
    | SynExpr.App(_, false, _, _, _) ->
        let head, args = spine e []

        match headNames head with
        | [] -> None
        | names ->
            let flat, tupled =
                match args with
                | [ SynExpr.Paren(SynExpr.Tuple(false, xs, _, _), _, _, _) ] -> xs, true
                | _ -> args, false

            Some(names, flat, tupled)
    | _ -> None

let private appCall (e: SynExpr) : (string list * SynExpr list) option =
    match appCallEx e with
    | Some(names, args, _) -> Some(names, args)
    | None -> None

/// Literal spans no literal-class operator may target, and the printf WRAPPERS this file
/// declares itself to have. Computed once per file from the same expression list the
/// collector walks — never discovered through the backstop, which is the whole point: a
/// format literal routed into a probe risks a whole-file revert, and a message literal that
/// survives is noise the score has to carry.
///
/// The second result is #277's half 1. A name list can only ever know the BCL's thirteen
/// printf functions (#214), so the same shape that carves a format literal — a curried
/// application whose bare string argument carries a conversion specifier — names its callee
/// a printf wrapper *in this file*, and the wrapper then earns the two things a BCL name
/// gets: its format argument carved whether or not that particular literal carries a
/// specifier, and its statement form read as diagnostic by row 14's N floor.
///
/// **Per file, and by USE rather than by declaration.** `dprintf` is declared in
/// `ildiag.fs` and used 101 times in `LexFilter.fs`, so a declaration-side test would have
/// to be a cross-file pass — and under `--files` scoping the declaring file may not even be
/// parsed. Per-file use-discovery needs neither.
let private carvedSpans (ft: FileText) (exprs: ResizeArray<SynExpr>) : HashSet<int * int> * HashSet<string> =
    let acc = HashSet<int * int>()

    let stringLit (e: SynExpr) =
        match e with
        | SynExpr.Const(SynConst.String(text, _, _), m) -> Some(text, m)
        | SynExpr.Paren(SynExpr.Const(SynConst.String(text, _, _), m), _, _, _) -> Some(text, m)
        | _ -> None

    let addIfString (e: SynExpr) =
        match stringLit e with
        | Some(_, m) ->
            let s = offsetAt ft m.StartLine m.StartColumn
            let e2 = offsetAt ft m.EndLine m.EndColumn

            if s >= 0 && e2 > s then
                acc.Add(s, e2) |> ignore
        | None -> ()

    /// The name-independent printf rule: a literal carrying a conversion specifier is a
    /// format wherever it is applied, so a wrapper the name list has never heard of is
    /// screened by the shape of its argument instead of by its own name.
    ///
    /// Positionless on purpose. Restricting the scan to arguments that have another
    /// argument after them would look tighter and screen nothing extra — the priced Giraffe
    /// over-carve, `str.Replace("%2F", "/")`, is argument 0 of 2 — while losing every
    /// format that ends its application: `xs |> List.iter (logf "%d")`, `n |> logf "%d"`,
    /// `List.init 1000 (logf "%i")`. Those are the wrapper's own type law, and a mutant
    /// there is an FS0001 and a whole-file revert. What the scan does cost is a plain data
    /// literal that happens to read as a conversion — `logf "%s" "%d"` carves both — which
    /// is one mutant, the cheap side of the registry's standing asymmetry.
    let addIfFormat (e: SynExpr) =
        match stringLit e with
        | Some(text, _) when hasPrintfSpecifier text -> addIfString e
        | _ -> ()
    // ---- #277 half 1: printf-wrapper discovery, and the veto that bounds it ----
    // `wrapperIdx` is the discovery: callee name -> the argument POSITIONS a specifier
    // carrying literal was found at. Positional, exactly as the BCL registry is, so a
    // wrapper's non-format arguments keep their mutants.
    let wrapperIdx = Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
    // Specifier-FREE string arguments of a curried call, held until discovery finishes: a
    // wrapper's format argument is a message literal wherever it appears, and most of them
    // carry no specifier at all (30 of Fantomas.FCS's `dprintf` literals).
    let pending = ResizeArray<string * int * SynExpr>()
    // The veto's three inputs. A never-returning wrapper types as `'a`, so it fits every
    // unit position a printer does and no use-site shape separates them — but `'a` also
    // fits every VALUE position, and a printer cannot. So a discovered name is admitted
    // only if every maximal application of it in the file sits in a position that discards
    // its result; one use as a value is proof it is not a printer. Fail-CLOSED, and that is
    // the opposite of the literal carve-out's asymmetry on purpose: an under-discovered
    // wrapper costs manufactured survivors, which the score shows, while an over-discovered
    // one costs a real mutant, which nothing shows.
    let appRanges = Dictionary<string, ResizeArray<int * int>>(StringComparer.Ordinal)
    let nonMaximal = HashSet<int * int>()
    let unitCtx = HashSet<int * int>()

    let spanOf (m: Range) =
        let s = offsetAt ft m.StartLine m.StartColumn
        let e = offsetAt ft m.EndLine m.EndColumn
        (s, e)
    // A discarding position PROPAGATES into the result positions of whatever occupies it,
    // exactly as the pinned-result-type guard's `markResults` propagates the other way: if
    // `if debug then (match x with A -> dprintf "…" | _ -> ())` discards, so does each arm
    // of that match. Without this the veto is unusable — `LexFilter.fs` writes 100 of its
    // 101 calls as a bare `if … then dprintf` and the hundred-and-first inside a match,
    // and one escape vetoes the name for the whole file.
    let rec addUnitCtx (e: SynExpr) =
        unitCtx.Add(spanOf e.Range) |> ignore

        match e with
        | SynExpr.Paren(inner, _, _, _) -> addUnitCtx inner
        | SynExpr.LetOrUse lu -> addUnitCtx lu.Body
        | SynExpr.Sequential(expr2 = t) -> addUnitCtx t
        | SynExpr.IfThenElse(thenExpr = t; elseExpr = el) ->
            addUnitCtx t
            Option.iter addUnitCtx el
        | SynExpr.Match(clauses = cs) ->
            for SynMatchClause(resultExpr = r) in cs do
                addUnitCtx r
        | SynExpr.TryWith(tryExpr = t) -> addUnitCtx t
        | SynExpr.TryFinally(tryExpr = t) -> addUnitCtx t
        | _ -> ()

    for e in exprs do
        // The positions whose occupant's RESULT is discarded. An else-less `if` is the one
        // that matters here — all 101 of `LexFilter.fs`'s statements are `if debug then
        // dprintf …` — and it is `unit`-typed by construction, so its then-branch is a
        // discarding position wherever the `if` itself sits.
        match e with
        | SynExpr.Sequential(isTrueSeq = true; expr1 = h) -> addUnitCtx h
        | SynExpr.IfThenElse(thenExpr = t; elseExpr = None) -> addUnitCtx t
        | SynExpr.Do(expr = d) -> addUnitCtx d
        | SynExpr.While(doExpr = b) -> addUnitCtx b
        | SynExpr.For(doBody = b) -> addUnitCtx b
        | SynExpr.ForEach(bodyExpr = b) -> addUnitCtx b
        | _ -> ()
        // `f a b` nests left, so the inner `f a` reaches this loop as its own App. Only the
        // MAXIMAL application says anything about where the call's result goes.
        match e with
        | SynExpr.App(_, false, f, _, _) -> nonMaximal.Add(spanOf f.Range) |> ignore
        | _ -> ()

        match appCallEx e with
        | Some(names, args, tupled) ->
            let name = List.last names

            match appRanges.TryGetValue name with
            | true, r -> r.Add(spanOf e.Range)
            | _ ->
                let r = ResizeArray<int * int>()
                r.Add(spanOf e.Range)
                appRanges.[name] <- r
            // Discovery. Curried, because F#'s printf family is curried by construction and
            // a tuple flattens into something indistinguishable from one — the priced
            // Giraffe over-carve `str.Replace("%2F", "/")` reads as a two-argument format
            // call otherwise. And the literal must be BARE: `s.Contains("%d")` is a
            // one-argument method call, and its `Paren` is the tell. #214 declined this
            // narrowing for the literal carve, where under-screening costs a whole FILE;
            // discovery's two failure directions both cost single mutants, so the trade
            // that decided it there does not reach here.
            if not tupled then
                args
                |> List.iteri (fun i a ->
                    match a with
                    | SynExpr.Const(SynConst.String(text, _, _), _) ->
                        if hasPrintfSpecifier text then
                            match wrapperIdx.TryGetValue name with
                            | true, s -> s.Add i |> ignore
                            | _ -> wrapperIdx.[name] <- HashSet<int>([ i ])
                        else
                            pending.Add(name, i, a)
                    | _ -> ())

            match printfFormatArg.TryGetValue name with
            | true, i when List.length args > i -> addIfString args.[i]
            | _ -> ()

            for a in args do
                addIfFormat a
            // `Debug.Assert(cond, "msg")` — the receiver may be imported or fully
            // qualified, so match on the name immediately left of `Assert`.
            let isDebugAssert =
                name = "Assert" && (names |> List.rev |> List.tryItem 1) = Some "Debug"
            // `ArgumentException "x"` / `raise (InvalidOperationException "x")`: an F#
            // constructor application is an ordinary call, so the C# `new *Exception(…)`
            // rule becomes a suffix test on the applied name.
            if
                diagnosticMessageFns.Contains name
                || isDebugAssert
                || name.EndsWith("Exception", StringComparison.Ordinal)
            then
                for a in args do
                    addIfString a
        | None -> ()
    // A discovered wrapper's format argument is a format at EVERY call site, not only at
    // the ones that happen to carry a specifier — which is the whole of the 32 no-coverage
    // `String` rows #243 measured on `LexFilter.fs`. Carved for every discovered wrapper,
    // veto or no: `failf "plain"` empties to a message of the same type, so it compiles,
    // and a message no assertion inspects is what the registry exists to carve.
    for (name, i, a) in pending do
        match wrapperIdx.TryGetValue name with
        | true, idxs when idxs.Contains i -> addIfString a
        | _ -> ()

    let printers = HashSet<string>(StringComparer.Ordinal)

    for KeyValue(name, _) in wrapperIdx do
        // Discovery keys on a format literal, and every BCL printf function carries one — so
        // `failwithf` discovers itself, and so does `Printf.bprintf sb "%s" p`, walking
        // straight back in through the side door `printOnlyFns` was written to close. A name
        // the registry already knows is admitted on the whitelist's terms or not at all,
        // whatever shape its call sites take. Discovery exists for names the registry has
        // never heard of.
        let escapes =
            diagnosticMessageFns.Contains name
            || (printfFormatArg.ContainsKey name && not (printOnlyFns.Contains name))
            || match appRanges.TryGetValue name with
               | true, uses ->
                   uses
                   |> Seq.exists (fun r -> not (nonMaximal.Contains r) && not (unitCtx.Contains r))
               | _ -> false

        if not escapes then
            printers.Add name |> ignore

    acc, printers

// ---------- named-argument / property-setter screen ----------
// F# spells three different things `=`, and the untyped AST reports all three as
// `App(op_Equality, …)`: an equality TEST, a named ARGUMENT, and an object-initialiser
// property SETTER. Only the first is an expression; mutating either of the others emits
// something that is not F# (`Type(a = b, c = d)` degrades into a comparison, so the
// constructor loses its arguments; `?x = e` does not even parse, because the site's range
// opens after the `?` and the schema lands between the sigil and the identifier).
//
// The screen runs at COLLECTION time and errs WIDE, because the two directions cost
// wildly different amounts: on F# the unit of failure is the whole-FILE revert, so one
// bad `=` candidate takes every other mutant in its file with it — 45 of Giraffe's 58 M5
// drops came from four such sites — while an over-screened `=` costs exactly one mutant.
//
// Two shapes, one unambiguous and one not:
//  * `?ident = e` — the LHS is a `LongIdent` carrying `isOptional`, which nothing else in
//    the language produces. Screened wherever it appears.
//  * `Type(Prop = v, …)` / `x.M(name = v, …)` — syntactically identical to `f (a = b)`,
//    which IS a real equality and must survive, so the screen keys on the argument
//    position plus one of two marks: a METHOD-ISH head (a dotted name, a `DotGet`
//    receiver, or a juxtaposed `Atomic` application — `Type(…)` / `x.M(…)` written
//    without a space, which is how F# spells a call), or a PascalCase LHS identifier,
//    which is a property name rather than a local value. `Some (a = b)` has neither and
//    keeps its mutant; `f(a = b)` written closed-up loses one, which is the trade.

/// The `lhs = rhs` infix application: the `=` token's range, and the LHS expression.
let private (|EqApp|_|) (e: SynExpr) =
    match e with
    | SynExpr.App(_, _, SynExpr.App(_, true, opExpr, lhs, _), _, _) ->
        match opIdent opExpr with
        | Some("op_Equality", mOp) -> Some(mOp, lhs)
        | _ -> None
    | _ -> None

/// A bare identifier and whether it carried the `?` optional sigil — the only thing a
/// named argument or a property setter can have on its left.
let private (|BareIdent|_|) (e: SynExpr) =
    match e with
    | SynExpr.Ident id -> Some(false, id.idText)
    | SynExpr.LongIdent(isOpt, SynLongIdent([ id ], _, _), _, _) -> Some(isOpt, id.idText)
    | _ -> None

/// The BCL types whose members declare an invariant, and the namespace each lives in.
let private invariantTypes =
    dict
        [
            "Debug", "System.Diagnostics"
            "Trace", "System.Diagnostics"
            "ArgumentException", "System"
            "ArgumentNullException", "System"
            "ArgumentOutOfRangeException", "System"
            "ObjectDisposedException", "System"
        ]

/// A declared invariant's head: `Debug.Assert`, `Trace.Assert`, their `Fail`s, and the BCL
/// `ThrowIf*` argument guards (`ArgumentNullException.ThrowIfNull x`). The C# registry's
/// `Carve.Invariant`, and the same reasoning: an invariant states what the code relies on, a
/// suite need not test that it holds, and every mutant inside one is either unkillable on a
/// green baseline (removal) or coverage-shaped (a flipped condition fires on valid input).
///
/// C# resolves the containing type; untyped F# cannot, so a look-alike is screened by name. A
/// qualified head must name the BCL namespace (`System.Diagnostics.Debug.Assert`); a bare one
/// (`Debug.Assert`) must not name a type or module this file declares, `declared`. A
/// look-alike declared in ANOTHER file and opened here still matches: that is the residue.
///
/// `token.ThrowIfCancellationRequested()` is an invariant too (C#'s
/// `System.Threading.CancellationToken` row). Its receiver is a value, not a type, so it is
/// matched by the member name alone, on any receiver: an expression receiver
/// (`(getToken ()).ThrowIfCancellationRequested()`) reaches here as the bare member name. A
/// user method or function of that name is carved with it.
let private isInvariantHead (declared: HashSet<string>) (names: string list) =
    match List.rev names with
    | "ThrowIfCancellationRequested" :: _ -> true
    | name :: ty :: qualifier ->
        match invariantTypes.TryGetValue ty with
        | true, ns ->
            let isMember =
                if ns = "System" then
                    name.StartsWith("ThrowIf", StringComparison.Ordinal)
                else
                    name = "Assert" || name = "Fail"

            let resolves =
                match qualifier with
                | [] -> not (declared.Contains ty)
                | q -> String.Join(".", List.rev q) = ns

            isMember && resolves
        | _ -> false
    | _ -> false

/// Is this expression a call to an invariant? Applied directly (`Debug.Assert(c, "m")`) or
/// piped, either way round: `x |> ArgumentNullException.ThrowIfNull`,
/// `ArgumentNullException.ThrowIfNull <| x`. `appCall` stops at an infix application, so the
/// pipe is read here or the whole call goes unscreened.
let private isInvariantCall (declared: HashSet<string>) (e: SynExpr) =
    let rec names (h: SynExpr) =
        match appCall h with
        | Some(ns, _) -> ns
        | None ->
            match h with
            | SynExpr.Ident id -> [ id.idText ]
            | SynExpr.LongIdent(longDotId = SynLongIdent(ids, _, _))
            | SynExpr.DotGet(longDotId = SynLongIdent(ids, _, _)) -> ids |> List.map (fun i -> i.idText)
            | SynExpr.TypeApp(expr = inner)
            | SynExpr.Paren(inner, _, _, _) -> names inner
            | _ -> []

    let head (h: SynExpr) =
        match names h with
        | [] -> false
        | ns -> isInvariantHead declared ns

    match e with
    | SynExpr.App(_, _, SynExpr.App(_, true, opExpr, lhs, _), rhs, _) ->
        match opIdent opExpr with
        | Some("op_PipeRight", _) -> head rhs
        | Some("op_PipeLeft", _) -> head lhs
        | _ -> false
    | _ ->
        match appCall e with
        | Some(ns, _) -> isInvariantHead declared ns
        | None -> false

/// The source spans of every invariant call in the file. No candidate inside one is emitted,
/// whatever its operator, and that includes removing the call itself.
let private invariantSpans (ft: FileText) (declared: HashSet<string>) (exprs: ResizeArray<SynExpr>) : (int * int) list =
    [
        for e in exprs do
            if isInvariantCall declared e then
                let m = e.Range
                let s = offsetAt ft m.StartLine m.StartColumn
                let e2 = offsetAt ft m.EndLine m.EndColumn

                if s >= 0 && e2 > s then
                    yield s, e2
    ]

/// `M(name = v)`: a one-argument call whose argument is named. A name-only sibling swap keeps
/// the name, so it binds only where the twin's parameter is spelled the same, which
/// `Math.Round(a)` and `Math.Truncate(d)` are not (#419).
let private isNamedArgument (arg: SynExpr) =
    match arg with
    | SynExpr.Paren(EqApp(_, BareIdent _), _, _, _) -> true
    | _ -> false

/// `=` tokens no Equality mutant may target. Same shape as `carvedSpans` — one set of
/// source spans per file — but keyed on the operator token rather than the whole site, so
/// the operands keep their own candidates: the `>` in `Settings(Indent = (a > b))` is
/// still a mutant.
let private namedArgEqSpans (ft: FileText) (exprs: ResizeArray<SynExpr>) : HashSet<int * int> =
    let acc = HashSet<int * int>()

    let add (mOp: Range) =
        let s = offsetAt ft mOp.StartLine mOp.StartColumn
        let e = offsetAt ft mOp.EndLine mOp.EndColumn

        if s >= 0 && e > s then
            acc.Add(s, e) |> ignore

    let rec methodish (h: SynExpr) =
        match h with
        | SynExpr.DotGet _ -> true
        | SynExpr.LongIdent(longDotId = SynLongIdent(ids, _, _)) -> List.length ids > 1
        | SynExpr.TypeApp(expr = inner) -> methodish inner
        | _ -> false
    // `callish` says the head is certainly a method or constructor, which settles the
    // ambiguous shapes on its own; otherwise a PascalCase LHS has to carry it.
    let screenArg (callish: bool) (arg: SynExpr) =
        match arg with
        | SynExpr.Paren(inner, _, _, _) ->
            let elems =
                match inner with
                | SynExpr.Tuple(false, xs, _, _) -> xs
                | x -> [ x ]

            for x in elems do
                match x with
                | EqApp(mOp, BareIdent(_, name)) when callish || (name.Length > 0 && Char.IsUpper name.[0]) -> add mOp
                | _ -> ()
        | _ -> ()

    for e in exprs do
        match e with
        | EqApp(mOp, BareIdent(true, _)) -> add mOp
        | _ -> ()

        match e with
        | SynExpr.App(atomic, false, head, arg, _) -> screenArg (atomic = ExprAtomicFlag.Atomic || methodish head) arg
        // `new T(…)` is its own node, not an App — and it is a constructor by
        // construction, so the head test has nothing left to decide. Giraffe writes both
        // of its remaining setter sites this way (`new XmlReaderSettings(DtdProcessing =
        // …)`, `new StreamReader(body, encoding = …, leaveOpen = …)`).
        | SynExpr.New(expr = arg) -> screenArg true arg
        | _ -> ()

    acc

// ---------- tranche 2 screens (row 14) ----------

/// Spans of list/array COMPREHENSION bodies, where `;` between two expressions separates
/// two ELEMENTS rather than two statements. `[ a; b ]` parses as a `SynExpr.Sequential`,
/// indistinguishable from `printfn "a"; f ()`, and row 14 replacing the head with `()`
/// turns `[ 1; 2 ]` into `[ (); 2 ]` — a type error, which on F# risks the whole file.
/// One span per comprehension: the nested Sequentials of a three-element list all sit
/// inside it, so containment screens the lot.
let private comprehensionSpans (ft: FileText) (exprs: ResizeArray<SynExpr>) : (int * int) list =
    let acc = ResizeArray<int * int>()

    for e in exprs do
        match e with
        | SynExpr.ArrayOrListComputed(_, inner, _) ->
            let s = offsetAt ft inner.Range.StartLine inner.Range.StartColumn
            let en = offsetAt ft inner.Range.EndLine inner.Range.EndColumn

            if s >= 0 && en > s then
                acc.Add(s, en)
        | _ -> ()

    List.ofSeq acc

/// Spans of computation-expression KEYWORD constructs — `do!`, `let!`, `use!`, `yield`,
/// `return!`, `match!`, `while!`. None of them is an expression: they mean something only
/// to their builder, so no wrapper makes `(if … else do! x)` legal (FS0750), and row 14
/// must not schematise a statement that contains one — which a head can, since `a; do! b`
/// sometimes parses as a nested Sequential rather than as two siblings.
///
/// Found by union-case NAME rather than by a hand-written list of `SynExpr` cases: FCS adds
/// these over time (`while!` arrived in F# 8), and a case this file has never heard of must
/// screen itself out rather than reach the user's build as a compile error.
let private ceConstructSpans (ft: FileText) (exprs: ResizeArray<SynExpr>) : (int * int) list =
    let acc = ResizeArray<int * int>()

    for e in exprs do
        let case = e.GetType().Name

        if
            case.EndsWith("Bang", StringComparison.Ordinal)
            || case.StartsWith("YieldOrReturn", StringComparison.Ordinal)
        then
            let s = offsetAt ft e.Range.StartLine e.Range.StartColumn
            let en = offsetAt ft e.Range.EndLine e.Range.EndColumn

            if s >= 0 && en > s then
                acc.Add(s, en)

    List.ofSeq acc

/// Row 14's N floor: a statement that only writes human-facing diagnostic text is one no
/// assertion inspects, so removing it manufactures a survivor. The M5 registry's second
/// consumer — the same two name sets, read as CALLS this time rather than as the arguments
/// of one, plus whatever `carvedSpans` discovered this file to wrap them in (#277).
///
/// It reads `printOnlyFns`, not `printfFormatArg`: the BARE form asks the same question the
/// unwrap does about what the call DOES, and got it wrong the same way for as long as it has
/// existed — `bprintf os "…"` as a sequential head writes into a caller-owned buffer and was
/// screened as if it wrote to a console (#290). The two heads now differ by exactly what
/// they should: raising a diagnostic is a statement no assertion inspects, and is not
/// something an `if` may be unwrapped through.
let private isDiagnosticHead (printers: HashSet<string>) (e: SynExpr) =
    match appCall e with
    | Some(names, _) ->
        let name = List.last names

        printOnlyFns.Contains name
        || diagnosticMessageFns.Contains name
        || printers.Contains name
    | None -> false

/// The same question of a call the row is about to look THROUGH an `if` at, which is a
/// narrower one: unwrapping is sound only where the call is diagnostic *and returns*.
/// `if c then failwith "…"` is control flow and removing it is a real mutant, so the two
/// heads differ by exactly `diagnosticMessageFns` — everything that raises rather than
/// writes. (An invariant is let through by `isPrintOnly`'s caller-supplied `inv` instead:
/// `if c then Debug.Fail "…"` is a guarded invariant, removed no more than the call.)
let private isPrintHead (printers: HashSet<string>) (e: SynExpr) =
    match appCall e with
    | Some(names, _) ->
        let name = List.last names
        printOnlyFns.Contains name || printers.Contains name
    | None -> false

/// A match SCRUTINEE the look-through may pass under only if it cannot itself carry an
/// effect: removing `if c then (match e with …)` removes `e` too, so a call there is a real
/// mutant however diagnostic the arms are. Conservative on purpose — a name or literal (and
/// the parens/tuples of them) is where the corpus's one guarded match sits (`match
/// addBlockEnd with …`), and anything that could be a call keeps its statement's mutant,
/// the fail-CLOSED direction the veto section already commits this screen to.
let rec private isInertScrutinee (e: SynExpr) =
    match e with
    | SynExpr.Ident _
    | SynExpr.LongIdent _
    | SynExpr.Const _ -> true
    | SynExpr.Paren(inner, _, _, _) -> isInertScrutinee inner
    | SynExpr.Tuple(false, xs, _, _) -> xs |> List.forall isInertScrutinee
    | _ -> false

/// Everything a guarded diagnostic statement may be made of: the calls themselves, `()`,
/// and the else-less conditionals, matches and sequences that hold them. Recursive because
/// `LexFilter.fs` writes one of its hundred-and-one as
/// `if debug then (match addBlockEnd with AddBlockEnd -> dprintf "…" | _ -> ())` — a
/// statement that still only writes text, and a rule that stopped at the first `if` would
/// leave it behind as the row's last manufactured survivor.
let rec private isPrintOnly (printers: HashSet<string>) (inv: SynExpr -> bool) (e: SynExpr) =
    match e with
    | SynExpr.Paren(inner, _, _, _) -> isPrintOnly printers inv inner
    | SynExpr.Const(SynConst.Unit, _) -> true
    | SynExpr.IfThenElse(thenExpr = t; elseExpr = None) -> isPrintOnly printers inv t
    | SynExpr.IfThenElse(thenExpr = t; elseExpr = Some el) -> isPrintOnly printers inv t && isPrintOnly printers inv el
    // The scrutinee runs whether or not any arm does, so it must be inert before the arms
    // decide the whole `match` writes only text — else removing the guarding `if` drops the
    // scrutinee's effect, a real mutant.
    | SynExpr.Match(expr = scrut; clauses = cs) when isInertScrutinee scrut ->
        cs
        |> List.forall (fun (SynMatchClause(resultExpr = r)) -> isPrintOnly printers inv r)
    | SynExpr.Sequential(expr1 = a; expr2 = b) -> isPrintOnly printers inv a && isPrintOnly printers inv b
    | _ -> isPrintHead printers e || inv e

/// `if debug then dprintf "…"` — the whole statement, not the call inside it. The head of
/// the sequential is a `SynExpr.IfThenElse`, so `appCall` reads it as no call at all and
/// the registry was never consulted: 101 of `LexFilter.fs`'s mutants, 74 of them
/// manufactured survivors (#243).
///
/// The look-through is entered only from an ELSE-LESS `if`, which is the shape that makes
/// the statement a guarded diagnostic rather than a branch. An `if/else` in statement
/// position is two behaviours and row 14 keeps asking about it, even when both arms print —
/// removing the pair is a question about the guard, not about the text.
let private isDiagnosticStatement (printers: HashSet<string>) (inv: SynExpr -> bool) (e: SynExpr) =
    let rec entry (x: SynExpr) =
        match x with
        | SynExpr.Paren(inner, _, _, _) -> entry inner
        | SynExpr.IfThenElse(thenExpr = t; elseExpr = None) -> isPrintOnly printers inv t
        | _ -> isDiagnosticHead printers x || inv x

    entry e

/// String/char concat has no '-' — skip rather than lean on the backstop for the single
/// most common uncompilable shape. The literal cases are decidable syntactically; a
/// string-typed *variable* is not, and used to cost 8 of Giraffe's drops (M5's drop
/// taxonomy) plus whatever else shared their files, since the unit of failure is the
/// whole file. `types` answers that case exactly, and is empty when the typed pass
/// failed open — in which case this degrades to the pre-M6 syntactic screen.
let rec private isStringish (types: TypeIndex) (e: SynExpr) =
    match e with
    | SynExpr.Const(SynConst.String _, _)
    | SynExpr.Const(SynConst.Char _, _)
    | SynExpr.InterpolatedString _ -> true
    | SynExpr.Paren(inner, _, _, _) -> isStringish types inner
    // Keyed by `e.Range`, which is where FCS reports the symbol use for these shapes: for a
    // qualified value/member (`Mod.value`, `x.Prop`) the use's Range starts at the whole
    // expression, i.e. its receiver — the SAME position as `e.Range` — NOT at the trailing
    // identifier. Keying off the last component instead silently misses both (verified: the
    // typed-tier test's joinProps/joinQuals are screened only under `e.Range`).
    | SynExpr.Ident _
    | SynExpr.LongIdent _
    | SynExpr.DotGet _ -> types.IsStringish e.Range
    | _ -> false

/// `--collection-literals` — the elements of a plain collection LITERAL, in both spellings
/// FCS gives one. `[ a; b ]` does not arrive as a list of elements at all: it is an
/// `ArrayOrListComputed` wrapping a `Sequential` chain, the SAME node a comprehension uses,
/// so the parts are flattened and then screened. A `for`, a `yield` or a `let` part means
/// this is a comprehension and its "elements" are control flow, not values — removing one
/// there is a different mutation with a different law, and it is not this row's.
///
/// The screen is by union-case NAME rather than by an explicit `match`, for the reason
/// `ceConstructSpans` gives: FCS grows these over time, and a case list that has to compile
/// against every version cannot be spelled as patterns.
///
/// It is an ALLOW-list, and that direction is the point. A case this file has never heard of
/// screens the whole literal OUT, which is the cheap mistake to make: the closed direction
/// costs that one literal's mutants, while the open direction would count a future
/// CE-keyword construct as an element and remove it — a mutant that does not compile, and
/// the unit of failure for those is the WHOLE FILE. The two mistakes are not the same size,
/// so unknown means "not an element".
///
/// Classified against FCS 43.12: every case that can stand in element position is listed;
/// every statement, CE-keyword, assignment and parse-error case is not. Measured on the
/// Giraffe + FsToolkit corpus (203 files), the parts that actually occur are App · Ident ·
/// Const · Tuple · LongIdent · IndexRange · Record · InterpolatedString · Paren — all
/// listed — plus LetOrUse · YieldOrReturn · YieldOrReturnFrom · IfThenElse, all screened out.
let private elementCases =
    HashSet<string>(
        [
            "AddressOf"
            "AnonRecd"
            "App"
            "ArrayOrList"
            "ArrayOrListComputed"
            "Const"
            "DotGet"
            "DotIndexedGet"
            "DotLambda"
            "Downcast"
            "Dynamic"
            "Ident"
            "IndexRange"
            "InferredDowncast"
            "InferredUpcast"
            "InterpolatedString"
            "Lambda"
            "Lazy"
            "LongIdent"
            "MatchLambda"
            "New"
            "Null"
            "ObjExpr"
            "Paren"
            "Quote"
            "Record"
            "TraitCall"
            "Tuple"
            "TypeApp"
            "Typed"
            "TypeTest"
            "Upcast"
        ],
        StringComparer.Ordinal
    )

let private listElements (e: SynExpr) =
    let rec parts (x: SynExpr) acc =
        match x with
        | SynExpr.Sequential(expr1 = a; expr2 = b) -> parts a (parts b acc)
        | _ -> x :: acc

    let isValue (x: SynExpr) = elementCases.Contains(x.GetType().Name)

    match e with
    | SynExpr.ArrayOrList(_, elems, m) -> Some(elems, m)
    | SynExpr.ArrayOrListComputed(_, inner, m) ->
        let ps = parts inner []
        if ps |> List.forall isValue then Some(ps, m) else None
    | _ -> None

/// `--pattern-constants` — every constant appearing anywhere inside a match CLAUSE's pattern,
/// however deeply nested (`Some 'b'`, `[ 1; 2 ]`, `(a, "x")`, `'a' | 'b'`).
///
/// A generic field walk rather than an explicit case list, and this one is not a preference:
/// `SynPat` has twenty-odd cases with three different shapes of child (a pattern, a pattern
/// list, a `SynArgPats`), and an explicit walk that misses one silently collects nothing on
/// exactly the shape it missed — the failure family M6a named (see
/// docs/FSHARP-TYPED-TIER-COST.md §5.2). `SynExpr` ends the descent: a `SynPat.QuoteExpr`
/// holds an expression, whose constants are the emitter's business through `exprs`, not this
/// row's. Runs only under the flag, so its cost is opt-in with the row.
let private patternConsts (p: SynPat) : (Range * SynConst) list =
    let acc = ResizeArray<Range * SynConst>()
    let stack = Stack<obj>()
    stack.Push(box p)

    while stack.Count > 0 do
        match stack.Pop() with
        | null -> ()
        | o ->
            match o with
            | :? SynPat as x ->
                (match x with
                 | SynPat.Const(c, m) -> acc.Add(m, c)
                 | _ -> ())
            | _ -> ()

            match o with
            | :? SynExpr -> ()
            | _ ->
                let t = o.GetType()

                if FSharpType.IsUnion t then
                    for f in FSharpValue.GetUnionFields(o, t) |> snd do
                        stack.Push f
                elif FSharpType.IsRecord t then
                    for f in FSharpValue.GetRecordFields o do
                        stack.Push f
                elif FSharpType.IsTuple t then
                    for f in FSharpValue.GetTupleFields o do
                        stack.Push f

    List.ofSeq acc

// ---------- declaring-scope attribution ----------
// Two independent maps, both attributed by innermost-range containment:
//  * type scopes — a light MANUAL walk over the module/namespace/type structure
//    (the only place structural context exists), for DeclaringType and the --filter;
//  * binding scopes — collected during the generic expression walk below, for
//    MethodName (innermost binding wins; local functions attribute to themselves).

type private Scope = { Name: string; Start: int; End: int }

let private identPath (ids: Ident list) =
    String.Join(".", ids |> List.map (fun i -> i.idText))

let private typeScopes (ft: FileText) (input: ParsedInput) : Scope list =
    let acc = ResizeArray<Scope>()

    let scopeOf (name: string) (m: Range) =
        let s = offsetAt ft m.StartLine m.StartColumn
        let e = offsetAt ft m.EndLine m.EndColumn

        if s >= 0 && e > s then
            acc.Add { Name = name; Start = s; End = e }

    let rec decls (path: string) (ds: SynModuleDecl list) =
        for d in ds do
            match d with
            | SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = ids); decls = sub; range = m) ->
                let p =
                    if path = "" then
                        identPath ids
                    else
                        path + "." + identPath ids

                scopeOf p m
                decls p sub
            | SynModuleDecl.Types(defns, _) ->
                for SynTypeDefn(typeInfo = SynComponentInfo(longId = ids); range = tm) in defns do
                    scopeOf
                        (if path = "" then
                             identPath ids
                         else
                             path + "." + identPath ids)
                        tm
            | _ -> ()

    match input with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = mods)) ->
        for SynModuleOrNamespace(longId = ids; kind = kind; decls = ds; range = m) in mods do
            let p = identPath ids

            match kind with
            | SynModuleOrNamespaceKind.NamedModule
            | SynModuleOrNamespaceKind.AnonModule -> scopeOf p m
            | _ -> ()

            decls p ds
    | _ -> ()

    List.ofSeq acc

let private bindingName (b: SynBinding) =
    let (SynBinding(headPat = pat)) = b

    match pat with
    | SynPat.LongIdent(longDotId = SynLongIdent(ids, _, _)) when not ids.IsEmpty -> Some (List.last ids).idText
    | SynPat.Named(ident = SynIdent(id, _)) -> Some id.idText
    | _ -> None

// ---------- AST walk ----------
// Reflection-based generic traversal: enumerates every SynExpr without hand-writing
// the ~60-case walker (future FCS constructors can't be silently missed). Deliberate
// skips: quotation bodies (consumers observe the tree), inline binding bodies
// (inlined into consumer assemblies, where the internal injected runtime is
// unreachable), [<Literal>] bindings and attribute arguments (not runtime code), and
// bindings, auto-properties, types and modules marked [<ExcludeFromCodeCoverage>] (declared
// out of the suite's scope).

let private collectExprsAndBindings
    (ft: FileText)
    (root: ParsedInput)
    : ResizeArray<SynExpr> * ResizeArray<Scope> * HashSet<int * int> * HashSet<int * int> =
    let exprs = ResizeArray<SynExpr>()
    let bindings = ResizeArray<Scope>()
    // Spans of `when` guard expressions. A guard reaches `exprs` through the generic field
    // walk like any other expression, and nothing about the expression itself says it is a
    // guard — the clause is the only place that context exists, so it is recorded here and
    // read back by span in the collector.
    let guards = HashSet<int * int>()
    // Spans in RESULT position of a binding with no return-type annotation — the
    // pinned-result-type guard for rows 12 and 13 (#189), and the one context those rows
    // cannot get from the expression itself.
    //
    // A whole-span row replaces a slice with an alternative spelling of it, and the schema
    // makes the two ARMS unify: the site's type becomes the unification of both, which is
    // never wider than the original's and is sometimes strictly narrower. Everywhere but
    // here that narrowing is contained — the enclosing expression pins it, and a mismatch is
    // an FS0001 on the mutated line the backstop drops. In result position of an unannotated
    // binding the narrowing IS the binding's inferred signature, so it escapes the file: the
    // compiler then blames a CALL SITE somewhere else, which the backstop cannot attribute
    // and answers by reverting an innocent file — or, if that file holds no mutants at all,
    // by bailing the whole project to pass-through.
    //
    // `let compose f g = f >> g` is the shape: the swap type-checks perfectly well, and
    // silently regeneralises the binding from `('a->'b) -> ('b->'c) -> ('a->'c)` to
    // `('a->'a) -> ('a->'a) -> ('a->'a)`. `inline` bodies never get here (skipped below).
    let unpinned = HashSet<int * int>()
    let stack = Stack<obj>()
    stack.Push(box root)
    let compilerAsm = typeof<SynExpr>.Assembly

    // `FSharpType.IsUnion/IsRecord/IsTuple` and `FSharpValue.GetUnionFields` each redo the
    // whole reflection lookup — attribute probe, case table, field readers — on EVERY node
    // of the tree. The walk is the single most expensive phase in the front-end (Giraffe
    // 2.1s, Fantomas.Core 7.7s, against a bare parse of 319ms / 424ms), and the shapes
    // repeat: a file of 15,000 lines is tens of thousands of nodes drawn from a few dozen
    // distinct types. Classify once per Type and keep the precomputed readers.
    let readerCache = Dictionary<Type, (obj -> obj[]) voption>()

    let readerFor (t: Type) =
        match readerCache.TryGetValue t with
        | true, r -> r
        | _ ->
            let r =
                if FSharpType.IsUnion t then
                    // A union case arrives as its own nested subtype, so `t` is the CASE,
                    // not the union — and `GetUnionCases t` still returns every case of the
                    // declaring union. Precomputing all of them here would be O(cases²)
                    // across a union's case types: SynExpr alone has ~70, and building 70
                    // readers 70 times costs far more than the reflection it replaces
                    // (measured: Giraffe's collect went 2.1s -> 5.8s that way). Each case
                    // type only ever yields its OWN tag, so build readers on demand.
                    let tag = FSharpValue.PreComputeUnionTagReader t
                    let cases = FSharpType.GetUnionCases t
                    let readers: (obj -> obj[]) voption[] = Array.create cases.Length ValueNone

                    ValueSome(fun (o: obj) ->
                        let i = tag o

                        match readers.[i] with
                        | ValueSome r -> r o
                        | ValueNone ->
                            let r = FSharpValue.PreComputeUnionReader cases.[i]
                            readers.[i] <- ValueSome r
                            r o)
                elif FSharpType.IsRecord t then
                    ValueSome(FSharpValue.PreComputeRecordReader t)
                elif FSharpType.IsTuple t then
                    ValueSome(FSharpValue.PreComputeTupleReader t)
                else
                    ValueNone

            readerCache.[t] <- r
            r

    let pushFields (o: obj) =
        match readerFor (o.GetType()) with
        | ValueSome read ->
            for f in read o do
                stack.Push f
        | ValueNone -> ()

    // The source text a range covers — `sourceAt` proper is not in scope this early, and the
    // composition guard below needs the operator TOKEN (user-defined `>=>`/`<=<` carry no
    // stable mangled name), matched exactly as the emitter matches it.
    let tokenAt (m: Range) =
        let a = offsetAt ft m.StartLine m.StartColumn
        let b = offsetAt ft m.EndLine m.EndColumn
        if a >= 0 && b > a then ft.Text.Substring(a, b - a) else ""

    /// Every expression whose type IS this expression's type, transitively — the result of a
    /// `let`/`match`/`if` chain, a lambda's body, a sequential's tail, and every link of a
    /// composition chain. A `>>`/`<<` operand is the one operand NOT pinned by its consumer:
    /// the operator UNIFIES its operands' types rather than fixing either, so an inner link
    /// (`f >> g` in `(f >> g) >> h`) escapes into the binding's inferred signature exactly as
    /// the outer one does — descend both sides of a composition so the guard covers it too.
    /// Deliberately NOT a full walk otherwise: an ordinary argument or a list element IS
    /// pinned by its consumer and stays collectable. `SynExpr.Typed` stops the descent AND is
    /// not itself marked, since the annotation is exactly the pin the guard is looking for.
    let rec markResults (e: SynExpr) =
        match e with
        | SynExpr.Typed _ -> ()
        | _ ->
            let s = offsetAt ft e.Range.StartLine e.Range.StartColumn
            let en = offsetAt ft e.Range.EndLine e.Range.EndColumn

            if s >= 0 && en > s then
                unpinned.Add(s, en) |> ignore

            match e with
            | SynExpr.Paren(inner, _, _, _) -> markResults inner
            | SynExpr.LetOrUse lu -> markResults lu.Body
            | SynExpr.Sequential(expr2 = e2) -> markResults e2
            | SynExpr.IfThenElse(thenExpr = t; elseExpr = el) ->
                markResults t
                Option.iter markResults el
            | SynExpr.Match(clauses = cs)
            | SynExpr.MatchLambda(matchClauses = cs) ->
                for SynMatchClause(resultExpr = r) in cs do
                    markResults r
            | SynExpr.Lambda(body = body) -> markResults body
            | SynExpr.TryWith(tryExpr = t) -> markResults t
            | SynExpr.TryFinally(tryExpr = t) -> markResults t
            // A composition chain's inner links share the whole chain's type, so each is in
            // result position too: `(f >> g) >> h` escapes through every `>>`, not just the
            // outer one. Descend both operands so the guard covers the inner links a nested
            // chain produces — otherwise only the outermost swap is screened.
            | SynExpr.App(_, _, SynExpr.App(_, true, opExpr, lhs, _), rhs, _) when
                (match opIdent opExpr with
                 | Some(_, mOp) -> composeOps.Contains(tokenAt mOp)
                 | None -> false)
                ->
                markResults lhs
                markResults rhs
            // A computation expression sits in result position: `async { … }` / `task { … }`
            // is `App(builder, ComputationExpr(body))`, and the body's trailing `return`/`yield`
            // determines the builder's `'t`, so a swap there escapes into the binding's inferred
            // signature the same way a bare one does. Descend through the builder application
            // into the body, then through the body's tail to the value it yields.
            | SynExpr.App(_, _, _, SynExpr.ComputationExpr(expr = inner), _)
            | SynExpr.ComputationExpr(expr = inner) -> markResults inner
            | SynExpr.SequentialOrImplicitYield(expr2 = e2) -> markResults e2
            | SynExpr.YieldOrReturn(expr = ret) -> markResults ret
            | _ -> ()

    // An attribute named `name` (or `nameAttribute`), bare or qualified by `ns` (any qualifier
    // when `ns` is None). The walk is untyped, so a bare name is taken at its word; a
    // qualifier naming any other namespace is a look-alike.
    let hasAttr (ns: string option) (name: string) (attrs: SynAttributes) =
        attrs
        |> List.exists (fun al ->
            al.Attributes
            |> List.exists (fun (a: SynAttribute) ->
                match a.TypeName with
                | SynLongIdent(ids, _, _) ->
                    match List.rev ids with
                    | last :: qualifier when last.idText = name || last.idText = name + "Attribute" ->
                        qualifier.IsEmpty
                        || ns.IsNone
                        || Some(qualifier |> List.rev |> List.map (fun i -> i.idText) |> String.concat ".") = ns
                    | _ -> false))

    let hasLiteralAttr = hasAttr None "Literal"
    // C#'s SchemataRewriter.ExcludedFromCoverage: the author has declared the code out of
    // the suite's scope, so nothing inside the binding or type is mutated.
    let excludedFromCoverage =
        hasAttr (Some "System.Diagnostics.CodeAnalysis") "ExcludeFromCodeCoverage"

    while stack.Count > 0 do
        let o = stack.Pop()

        if isNull o then
            ()
        else
            match o with
            | :? SynExpr as e ->
                match e with
                | SynExpr.Quote _ -> ()
                // SynExpr.Lambda keeps `parsedData` — "the original parsed patterns and
                // expression" — alongside the desugared `body`, so a generic field walk visits
                // every expression inside a `fun … ->` TWICE. The duplicate carries an
                // identical range, so `nest` makes it a child of the original, and `render`
                // only swaps a node's operator in the gaps between its children: the outer
                // copy emits unmutated source and can never be killed (Giraffe: 8 phantom
                // survivors). Walk the desugared body — what fsc actually compiles; nothing
                // else in the case carries expressions.
                | SynExpr.Lambda(body = body) ->
                    exprs.Add e
                    stack.Push(box body)
                | _ ->
                    exprs.Add e
                    pushFields e
            | :? SynBinding as b ->
                let (SynBinding(isInline = isInl; attributes = attrs; returnInfo = ri; expr = rhs)) =
                    b

                if isInl || hasLiteralAttr attrs || excludedFromCoverage attrs then
                    ()
                else
                    // A return-type annotation pins the binding's signature, so nothing inside it can
                    // move it. Without one, walk the RHS through result positions only — the places
                    // whose type IS the binding's — and mark each.
                    if ri.IsNone then
                        markResults rhs

                    let m = b.RangeOfBindingWithRhs
                    let s = offsetAt ft m.StartLine m.StartColumn
                    let e = offsetAt ft m.EndLine m.EndColumn

                    // Every binding is recorded, a tuple pattern (`let (f, g) = …`) too: its range bounds the
                    // member hash. Only a named one attributes MethodName, so an unnamed one gets "".
                    if s >= 0 && e > s then
                        bindings.Add
                            {
                                Name = bindingName b |> Option.defaultValue ""
                                Start = s
                                End = e
                            }

                    pushFields b
            | :? SynTypeDefn as td ->
                let (SynTypeDefn(typeInfo = SynComponentInfo(attributes = attrs))) = td

                if excludedFromCoverage attrs then () else pushFields td
            // `member val P = e` is not a SynBinding, so its attributes are checked here.
            | :? SynMemberDefn as md ->
                match md with
                | SynMemberDefn.AutoProperty(attributes = attrs) when excludedFromCoverage attrs -> ()
                // `member val P = e` is no SynBinding either, but it is a member: its range bounds the member
                // hash of everything in its initializer, a local `let` in it too. Unnamed, so it attributes
                // no MethodName.
                | SynMemberDefn.AutoProperty _ ->
                    let m = md.Range
                    let s = offsetAt ft m.StartLine m.StartColumn
                    let e = offsetAt ft m.EndLine m.EndColumn

                    if s >= 0 && e > s then
                        bindings.Add { Name = ""; Start = s; End = e }

                    pushFields md
                | _ -> pushFields md
            // A module compiles to a static class, which the attribute excludes with
            // everything in it: nested modules and file-level `module X` declarations.
            | :? SynModuleDecl as d ->
                match d with
                | SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(attributes = attrs)) when
                    excludedFromCoverage attrs
                    ->
                    ()
                | _ -> pushFields d
            | :? SynModuleOrNamespace as mn ->
                let (SynModuleOrNamespace(attribs = attrs)) = mn

                if excludedFromCoverage attrs then () else pushFields mn
            | :? SynMatchClause as mc ->
                let (SynMatchClause(whenExpr = w)) = mc

                match w with
                | Some g ->
                    let s = offsetAt ft g.Range.StartLine g.Range.StartColumn
                    let e = offsetAt ft g.Range.EndLine g.Range.EndColumn

                    if s >= 0 && e > s then
                        guards.Add(s, e) |> ignore
                | None -> ()

                pushFields mc
            | :? SynAttribute -> ()
            | :? string -> ()
            | :? System.Collections.IEnumerable as xs ->
                for x in xs do
                    stack.Push(box x)
            | _ ->
                let t = o.GetType()

                if t.IsPrimitive || t.IsEnum || t = typeof<Range> || t = typeof<Position> then
                    ()
                elif t.Assembly = compilerAsm || FSharpType.IsUnion t || FSharpType.IsTuple t then
                    pushFields o

    exprs, bindings, guards, unpinned

/// Spans a re-indent must never touch, found by one lex of the source: a token whose
/// TEXT spans lines and carries content — in practice every flavour of multi-line string
/// literal (triple-quoted, verbatim, interpolated, byte). Padding those lines changes the
/// string's VALUE, and it changes it in the dormant `else` arm too, so it would be a
/// silent baseline behaviour change rather than a compile error the backstop could catch.
/// Two exclusions, both load-bearing: comment trivia (harmless to pad — the whole reason
/// M3 can keep commented slices at all), and all-whitespace tokens, because the lexer
/// emits the indent run at the head of a continuation line as a token that starts on the
/// PREVIOUS line — screening on those alone would reject every multi-line candidate there
/// is. A lexer that refuses the file degrades to "every multi-line candidate is unsafe" —
/// the pre-M3 posture, never a wrong emission.
let private unshiftableSpans (ft: FileText) (defines: string list) : (int * int) list =
    let acc = ResizeArray<int * int>()

    try
        FSharpLexer.Tokenize(
            SourceText.ofString ft.Text,
            (fun (tok: FSharpToken) ->
                let m = tok.Range

                if m.StartLine <> m.EndLine && not tok.IsCommentTrivia then
                    let s = offsetAt ft m.StartLine m.StartColumn
                    let e = offsetAt ft m.EndLine m.EndColumn

                    if
                        s >= 0
                        && e > s
                        && ft.Text.Substring(s, e - s) |> Seq.exists (Char.IsWhiteSpace >> not)
                    then
                        acc.Add(s, e)),
            conditionalDefines = defines,
            flags = FSharpLexerFlags.Default
        )

        List.ofSeq acc
    with _ ->
        [ (0, ft.Text.Length) ]

/// `#if`/`#nowarn` and friends are line-anchored and would be duplicated into every arm
/// besides; a line-leading `#` inside a slice takes the candidate out.
/// Anchored with `Multiline` rather than a literal `\n` so the slice's OWN first line counts:
/// a candidate whose range opens on a directive line is screened out too, not just one that
/// runs onto one.
let private hashLineRx =
    Regex(@"^[ \t]*#", RegexOptions.Compiled ||| RegexOptions.Multiline)

/// A LINE DIRECTIVE — `# 29 "generated/…/ilpars.fs"`, `#line 3 "ilpars.fsy"` — and the
/// reason a file carrying one is left unmutated (#244).
///
/// The directive remaps the coordinates the COMPILER reports for everything below it, while
/// the parse tree collection reads keeps the file's real ones (measured: a site on line 7
/// under a `# 4` directive is collected at line 7 and spliced there, so the catalog is
/// honest and the emitted code is sound). Blame is where the two spaces meet, and it has no
/// good branch:
///
///   * A directive naming ANOTHER file — the `.fsy`/`.fsl` every parser generator emits —
///     puts the error on a path that is not in the compilation, so the probe cannot
///     attribute it and bails the whole PROJECT to pass-through. That is #244's field
///     symptom: one guilty candidate in `Fantomas.FCS`' generated `ilpars.fs` cost all
///     8,514 of that project's mutants.
///   * A directive naming ITSELF — fsyacc emits those too, `# 29
///     "generated/netstandard2.0/ilpars.fs"`, to close each action block — is worse,
///     because the path DOES resolve to a mutated file. The coordinates then look
///     attributable and are not: the blame front-run reads them against the real text and
///     drops whichever arm happens to sit at the remapped offset. Measured on a snippet:
///     two innocent arms dropped and the guilty one kept.
///
/// So the screen is the file, not the arm. What it costs is the mutants in generated code —
/// a mutant in a parser table asks a question about fsyacc, not about the library under
/// test — which is the exclusion the C# front-end already runs on its own generated sources.
/// The `/obj/`, `/bin/` path test stays: `AssemblyInfo.fs` and friends carry no directive
/// and are just as uninteresting.
///
/// Mapping reported coordinates back through the directives would keep those mutants and is
/// strictly more capable; it is also the option that has to be got exactly right in both
/// blame loops, and it stays open on #244.
let private lineDirectiveRx =
    Regex(@"^[ \t]*#[ \t]*(?:line[ \t]+)?[0-9]+", RegexOptions.Compiled ||| RegexOptions.Multiline)

/// The line of the first line directive in `ft`, ignoring any that sits somewhere a
/// line-leading `#` is TEXT: `# 12` inside a triple-quoted blob or a `(* … *)` block is not a
/// directive, and a file carrying only those is hand-written.
///
/// Two exclusions, from two different lexes, and the second is why this is not a one-liner:
///
///   * The multi-line-string spans the re-indent screen already paid for (`unshiftable`).
///   * Comments — which that lex cannot supply. It runs with `FSharpLexerFlags.Default`, and
///     `SkipTrivia` rides along in that value: a block comment's interior does not come back
///     marked as trivia, it emits NO tokens at all, so there is no span to screen against.
///     FCS's line-based COLOURING tokenizer is the API that does report it (measured:
///     `(*\n# 1 "x.fsy"\n*)` comes back `COMMENT` on all three lines). It reports string
///     interiors too, so the first exclusion is redundant — deliberately, since it is the one
///     that holds from a lex the file has to have survived to have candidates at all.
///
/// Cost is bounded at both ends: the colouring pass runs only for a file that has a hit to
/// explain, and only as far as the first hit it cannot explain away. Generated code declares
/// itself in its first few lines, so a 40k-line fsyacc table stops there rather than being
/// tokenized whole. Degrades CLOSED — a file the tokenizer refuses keeps its raw hits and is
/// read as generated, which is the safe side of #244: a screened file costs its own mutants,
/// an unscreened generated one can cost the whole project's.
let private lineDirectiveAt (ft: FileText) (unshiftable: (int * int) list) (defines: string list) =
    let outside (spans: (int * int) seq) (i: int) =
        spans |> Seq.forall (fun (s, e) -> i < s || i >= e)

    let hits =
        lineDirectiveRx.Matches ft.Text
        |> Seq.map (fun m -> m.Index)
        |> Seq.filter (outside unshiftable)
        |> Seq.toArray

    if hits.Length = 0 then
        None
    else
        let firstReal =
            try
                let tokenizer = FSharpSourceTokenizer(defines, Some "screen.fs", None, None)
                let mutable state = FSharpTokenizerLexState.Initial
                let inert = ResizeArray<int * int>()
                let mutable next = 0 // the first hit not yet accounted for; hits ascend
                let mutable found = None
                let mutable line = 1

                while found.IsNone && next < hits.Length && line <= ft.LineStarts.Length do
                    let lineTok = tokenizer.CreateLineTokenizer(lineTextAt ft line)
                    inert.Clear()
                    let mutable go = true

                    while go do
                        match lineTok.ScanToken state with
                        | Some tok, st ->
                            state <- st

                            match tok.ColorClass with
                            | FSharpTokenColorKind.Comment
                            | FSharpTokenColorKind.String ->
                                let s = offsetAt ft line tok.LeftColumn
                                let e = offsetAt ft line (tok.RightColumn + 1)

                                if s >= 0 && e > s then
                                    inert.Add(s, e)
                            | _ -> ()
                        | None, st ->
                            state <- st
                            go <- false

                    let lineEnd =
                        if line < ft.LineStarts.Length then
                            ft.LineStarts.[line]
                        else
                            ft.Text.Length

                    while next < hits.Length && hits.[next] < lineEnd do
                        if found.IsNone && outside inert hits.[next] then
                            found <- Some hits.[next]

                        next <- next + 1

                    line <- line + 1

                found
            with _ ->
                Some hits.[0]

        firstReal |> Option.map (lineAt ft)

/// A multi-line slice survives when shifting its continuation lines right is a no-op on
/// meaning. Conservative — a screened-out candidate is a missed mutant, not a broken
/// build; the parse gate catches what slips through.
let private reindentSafe (unshiftable: (int * int) list) (slice: string) (s: int) (e: int) =
    not (hashLineRx.IsMatch slice)
    && unshiftable |> List.forall (fun (us, ue) -> ue <= s || us >= e)

let private innermost (scopes: Scope list) (off: int) =
    scopes
    |> List.filter (fun s -> off >= s.Start && off < s.End)
    |> List.sortBy (fun s -> s.End - s.Start)
    |> List.tryHead

/// The file's code tokens for `memberHash`, in order, as (start offset, end offset, line, column, text): every
/// token but comments and whitespace, lexed with the build's defines. None when the lexer refuses the file, and
/// the hash then falls back to the raw text, which only ever counts more edits.
let private codeTokens (ft: FileText) (defines: string list) : (int * int * int * int * string)[] option =
    let acc = ResizeArray()

    try
        FSharpLexer.Tokenize(
            SourceText.ofString ft.Text,
            (fun (tok: FSharpToken) ->
                let m = tok.Range
                let s = offsetAt ft m.StartLine m.StartColumn
                let e = offsetAt ft m.EndLine m.EndColumn

                if not tok.IsCommentTrivia && s >= 0 && e > s then
                    let text = ft.Text.Substring(s, e - s)

                    if text |> Seq.exists (Char.IsWhiteSpace >> not) then
                        acc.Add(s, e, m.StartLine, m.StartColumn, text)),
            conditionalDefines = defines,
            flags = FSharpLexerFlags.Default
        )

        Some(acc.ToArray())
    with _ ->
        None

/// A hash of the code of the member the offset sits in: the OUTERMOST binding containing it (a module `let`
/// or a type's `member`, with the local functions and lambdas inside it), else the innermost type, else the
/// whole file. The run history reuses a verdict only while it is unchanged, since an edit elsewhere in the
/// mutant's own function can decide whether a test notices it. What it hashes is the member's tokens, as the
/// C# front-end does, so a literal counts exactly and an edit to a comment or to the amount of spacing doesn't.
/// Layout is syntax in F#, so three things beside the tokens count: each line break, the column its line's
/// first token starts at, and whether a token touches the one before it on its line (`a -b` applies `a` to
/// `-b`; `a - b` subtracts). Cached per scope in `cache`, which lives for one file's collection.
let private memberHash
    (ft: FileText)
    (tokens: (int * int * int * int * string)[] option)
    (cache: Dictionary<int * int, string>)
    (bindings: Scope list)
    (types: Scope list)
    (off: int)
    =
    let scope =
        bindings
        |> List.filter (fun s -> off >= s.Start && off < s.End)
        |> List.sortByDescending (fun s -> s.End - s.Start)
        |> List.tryHead
        |> Option.orElse (innermost types off)

    let start, stop =
        match scope with
        | Some sc -> sc.Start, sc.End
        | None -> 0, ft.Text.Length

    match cache.TryGetValue((start, stop)) with
    | true, hash -> hash
    | _ ->
        let text =
            match tokens with
            | None -> ft.Text.Substring(start, stop - start)
            | Some toks ->
                let sb = StringBuilder()
                let mutable line = -1
                let mutable prevEnd = -1

                for s, e, l, c, t in toks do
                    if s >= start && s < stop then
                        if l <> line then
                            sb.Append('\n').Append(c).Append(':') |> ignore
                            line <- l
                        elif s = prevEnd then
                            sb.Append('\u0002') |> ignore
                        else
                            sb.Append('\u0001') |> ignore

                        sb.Append(t) |> ignore
                        prevEnd <- e

                sb.ToString()

        let hash =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text), 0, 8).ToLowerInvariant()

        cache[(start, stop)] <- hash
        hash

/// The catalog's Symbol column renders whole literals, not just 2-char operators — cap it
/// at the C# front-end's width so a paragraph-long string can't swamp the report.
let private trunc (s: string) =
    if s.Length <= 16 then s else s.Substring(0, 16) + "…"

let private sourceAt (ft: FileText) (m: Range) =
    let s = offsetAt ft m.StartLine m.StartColumn
    let e = offsetAt ft m.EndLine m.EndColumn
    if s >= 0 && e > s then ft.Text.Substring(s, e - s) else ""

/// Wrap a slice in a prefix, paying the prefix back on every continuation line (#263).
///
/// M3's re-indent shifts a copy right by ONE constant delta, and that delta is
/// `baseCol - <the SITE's start column>` — it is a statement about where the site moved to,
/// and it knows nothing about what a replacement puts in front of the site's own text. So a
/// replacement that PREPENDS characters pushes its first line `pre.Length` further right than
/// the pad its continuation lines get, and the copy's interior stops being a rigid
/// translation of the original: every offside context the prefixed first line opens sits
/// `pre.Length` to the right of the continuations it owns.
///
/// That is a parse error, not a warning, and it is exactly what cost `CodePrinter.fs`'s
/// multi-line `when` guard its negation arm — `not (` is five characters, and the diagnostic
/// read *"(1103,106) … offside of context started at (1102:111)"*, five columns apart.
///
/// Prepending is the only unsafe direction. A replacement that is a SUB-slice (`not e` → `e`,
/// `Option.defaultValue d x` → `x`) starts its first line to the LEFT of the site, so its
/// continuations come out further right than a rigid translation would put them, and the
/// offside rule never objects to a token that is too far right — the same asymmetry that
/// lets M3 re-indent at all.
let private wrapSlice (pre: string) (src: string) (post: string) =
    pre + src.Replace("\n", "\n" + String(' ', pre.Length)) + post

/// Sub-phase accumulators for the collect loop. `phase parse+collect` is the front-end's
/// most expensive step by a margin, and it is four different things in a trenchcoat —
/// without the split, any optimisation of it is aimed by guesswork.
let mutable internal MsWalk = 0L
let mutable internal MsScopes = 0L
let mutable internal MsCarve = 0L

let private candidatesInFile
    (ft: FileText)
    (parsed: ParsedInput)
    (unshiftable: (int * int) list)
    (typeMatches: string -> bool)
    (typeIndex: TypeIndex)
    (gated: string -> bool)
    (say: string -> unit)
    (nextId: unit -> int)
    (defines: string list)
    : Cand list =
    let sw = Diagnostics.Stopwatch.StartNew()

    let exprs, bindingScopes, guardSpans, unpinnedSpans =
        collectExprsAndBindings ft parsed

    MsWalk <- MsWalk + sw.ElapsedMilliseconds
    sw.Restart()
    let types = typeScopes ft parsed
    // Every binding bounds the member hash; only a named one attributes MethodName.
    let allBindings = List.ofSeq bindingScopes
    let tokens = codeTokens ft defines
    let memberHashes = Dictionary<int * int, string>()
    let bindings = allBindings |> List.filter (fun b -> b.Name <> "")
    MsScopes <- MsScopes + sw.ElapsedMilliseconds
    sw.Restart()
    let carved, printers = carvedSpans ft exprs
    // The type and module names this file declares, for `isInvariantHead`'s look-alike screen.
    let declared =
        HashSet<string>(
            types |> Seq.map (fun sc -> sc.Name.Substring(sc.Name.LastIndexOf '.' + 1)),
            StringComparer.Ordinal
        )

    let isInvariant = isInvariantCall declared
    let invariants = invariantSpans ft declared exprs
    let namedArgEqs = namedArgEqSpans ft exprs
    let comprehensions = comprehensionSpans ft exprs
    let ceConstructs = ceConstructSpans ft exprs
    MsCarve <- MsCarve + sw.ElapsedMilliseconds

    /// One candidate spanning `mFull` whose replacements each target their OWN sub-range of
    /// it. Every family funnels through here — the binary-operator branch points its range at
    /// the operator token inside the site, the literal branch at the whole site (the schema
    /// then dispatches between `""` and the original literal rather than between two
    /// spellings of one expression), and `--pattern-constants` points each of N ranges at a
    /// different constant inside one `match`. `display` is what the Symbol column shows on the
    /// left of the arrow.
    let mkAt (mFull: Range) (repls: (Range * string) list) (category: string) : Cand list =
        let s = offsetAt ft mFull.StartLine mFull.StartColumn
        let e2 = offsetAt ft mFull.EndLine mFull.EndColumn

        let declType =
            if s >= 0 then
                innermost types s |> Option.map (fun sc -> sc.Name) |> Option.defaultValue ""
            else
                ""

        if
            s < 0
            || e2 <= s
            || not (typeMatches declType)
            || invariants |> List.exists (fun (a, b) -> s >= a && e2 <= b)
        then
            []
        else
            let muts =
                [
                    for (mRepl, newOp) in repls do
                        let os = offsetAt ft mRepl.StartLine mRepl.StartColumn
                        let oe = offsetAt ft mRepl.EndLine mRepl.EndColumn
                        // A replacement textually equal to what it replaces is a phantom —
                        // catalogued, dispatched, and unkillable. One check here covers every row
                        // rather than each row re-deriving its own (`""` → `""`, `when true` →
                        // `true`, `'\000'`).
                        if os >= s && oe <= e2 && oe > os && newOp <> ft.Text.Substring(os, oe - os) then
                            yield
                                {
                                    Id = 0
                                    NewOp = newOp
                                    OpStart = os
                                    OpEnd = oe
                                    Display = trunc (ft.Text.Substring(os, oe - os))
                                }
                ]

            if List.isEmpty muts then
                []
            else
                let slice = ft.Text.Substring(s, e2 - s)
                let multi = slice.Contains '\n'

                if multi && not (reindentSafe unshiftable slice s e2) then
                    []
                else
                    [
                        {
                            Muts = muts
                            Start = s
                            End = e2
                            Category = category
                            DeclaringType = (if declType = "" then "<file>" else declType)
                            MethodName =
                                innermost bindings s
                                |> Option.map (fun sc -> sc.Name)
                                |> Option.defaultValue "<module>"
                            Member = memberHash ft tokens memberHashes allBindings types s
                            Line = mFull.StartLine
                            Col = mFull.StartColumn
                            EndLine = mFull.EndLine
                            EndCol = mFull.EndColumn
                            MultiLine = multi
                            Prefix = ""
                            ElseWrap = ("", "")
                        }
                    ]

    /// The common shape: every replacement targets the SAME sub-range.
    let mk (mFull: Range) (mRepl: Range) (newOps: string list) (category: string) =
        mkAt mFull [ for o in newOps -> mRepl, o ] category

    /// A whole-span row: the site's entire slice becomes `newOps`. `mRepl = mFull`, which is
    /// what `render` keys its whole-span arm on.
    let whole (m: Range) (newOps: string list) (category: string) = mk m m newOps category

    /// The neutral element of a boolean connective — the value that makes the operand stop
    /// contributing (row 5). Forcing the COLLAPSING element instead (`&&` → `false`) turns
    /// the whole condition constant and belongs to `--force-conditionals` (#191), not here.
    let neutralOf =
        function
        | "op_BooleanAnd" -> Some "true"
        | "op_BooleanOr" -> Some "false"
        | _ -> None

    /// The pinned-result-type guard (rows 12 and 13, #189). A site whose type escapes into an
    /// unannotated binding's inferred signature is not collectable: see `unpinned` in
    /// `collectExprsAndBindings` for why the backstop cannot clean up after it.
    let isPinned (m: Range) =
        let s = offsetAt ft m.StartLine m.StartColumn
        let e = offsetAt ft m.EndLine m.EndColumn
        s < 0 || e <= s || not (unpinnedSpans.Contains(s, e))

    /// The whole of `site`, with the two sub-slices `a` and `b` exchanged in place and every
    /// other character — the operator token, the comma, the enclosing parens, the spacing —
    /// kept verbatim. This is the entire emission of both operand-swap rows: `a >> b` becomes
    /// `b >> a`, `Thing(x, y, z)` becomes `Thing(y, x, z)`.
    ///
    /// Returned as a replacement for the WHOLE site rather than for the `a`…`b` stretch,
    /// because rows 12 and 13 are whole-span rows and `render` splices an arm over the site's
    /// entire slice — anything outside `a`…`b` would otherwise be silently dropped from the
    /// mutated arm. `None` unless the three ranges nest and order properly, which a
    /// synthesised range need not.
    let swapWithin (site: Range) (a: Range) (b: Range) =
        let ss = offsetAt ft site.StartLine site.StartColumn
        let se = offsetAt ft site.EndLine site.EndColumn
        let ls = offsetAt ft a.StartLine a.StartColumn
        let le = offsetAt ft a.EndLine a.EndColumn
        let rs = offsetAt ft b.StartLine b.StartColumn
        let re = offsetAt ft b.EndLine b.EndColumn

        if ss < 0 || ls < ss || le <= ls || rs < le || re <= rs || se < re then
            None
        else
            Some(
                ft.Text.Substring(ss, ls - ss)
                + ft.Text.Substring(rs, re - rs)
                + ft.Text.Substring(le, rs - le)
                + ft.Text.Substring(ls, le - ls)
                + ft.Text.Substring(re, se - re)
            )

    /// The dotted name a call or a `new` names, for the M5 registry's third consumer: a call
    /// whose arguments are human-facing diagnostic text has no assertion that could detect
    /// them being swapped, so row 13 would manufacture a survivor per site.
    let calleeNames (e: SynExpr) =
        match e with
        | SynExpr.New(targetType = SynType.LongIdent(SynLongIdent(ids, _, _))) -> ids |> List.map (fun i -> i.idText)
        | _ ->
            match appCall e with
            | Some(names, _) -> names
            | None -> []

    let isDiagnosticCall (e: SynExpr) =
        match calleeNames e with
        | [] -> false
        | names ->
            let n = List.last names

            printfFormatArg.ContainsKey n
            || diagnosticMessageFns.Contains n
            || n.EndsWith("Exception", StringComparison.Ordinal)
            || (n = "Assert" && (names |> List.rev |> List.tryItem 1) = Some "Debug")

    /// Two arguments that provably share a type without asking the compiler: literals of the
    /// same `SynConst` CASE. `"a"`/`"b"` are both `string`, `1`/`22` both `int`, `'/'`/`'_'`
    /// both `char` — and the case distinction keeps `1` away from `1L` and `1.0`, which the
    /// text alone would not. A unit-of-measure literal is excluded: `1<m>` and `1<s>` are one
    /// case and two types.
    ///
    /// Row 13's admission test WITHOUT the typed tier, and far narrower than the row was
    /// scoped — see the block comment on `argSwaps` for the measurement that narrowed it,
    /// and `sameTypeByIndex` for the tier's answer to the same question.
    let sameLiteralClass (a: SynExpr) (b: SynExpr) =
        match a, b with
        | SynExpr.Const(SynConst.Measure _, _), _
        | _, SynExpr.Const(SynConst.Measure _, _) -> false
        | SynExpr.Const(ca, _), SynExpr.Const(cb, _) -> ca.GetType() = cb.GetType()
        | _ -> false

    /// Row 13's admission test WITH the typed tier (M6c, #211) — the exact same-type question
    /// `sameLiteralClass` can only approximate, asked of the checker instead of guessed from
    /// the token.
    ///
    /// It answers for the argument shapes that ARE a symbol use — a bare identifier, a
    /// qualified value, a property access — and declines everything else, which is deliberate
    /// rather than a gap to close later. `GetAllUsesOfAllSymbols` types *uses*, not
    /// expressions: an argument like `h next` has no use at its own range, only a use of `h`
    /// at the head, and peeling a result type off the head's arity would be reconstructing the
    /// checker's job from outside it. Both of the whole-file reverts that forced this row
    /// closed were exactly that shape (`h next`, `StringValues …`), so declining applications
    /// is not a coincidental limitation — it is the boundary the measurement drew.
    let sameTypeByIndex (a: SynExpr) (b: SynExpr) =
        // `M((x), y)` is the same call as `M(x, y)`; the parens are not part of the use's
        // range, so unwrap them before asking — the same unwrap `isStringish` does.
        let rec bare (e: SynExpr) =
            match e with
            | SynExpr.Paren(inner, _, _, _) -> bare inner
            | _ -> e

        let usable (e: SynExpr) =
            match bare e with
            | SynExpr.Ident _
            | SynExpr.LongIdent _
            | SynExpr.DotGet _ -> Some (bare e).Range
            | _ -> None

        match usable a, usable b with
        | Some ra, Some rb ->
            match typeIndex.TryType ra, typeIndex.TryType rb with
            | Some ta, Some tb -> ta = tb
            | _ -> false
        | _ -> false

    /// Row 13 — same-type argument swap. The site is the WHOLE call, never the argument list
    /// inside it, and that is the row's one structural constraint: F# takes a .NET method's
    /// arguments SYNTACTICALLY, so `M((if … then (b, a) else (a, b)))` is a one-argument call
    /// to a four-argument method, not a swap. Wrapping the call instead — `(if … then M(b, a)
    /// else M(a, b))` — is correct for every callee shape at once: method, constructor, union
    /// case, curried function.
    ///
    /// **Emitted only on same-class LITERAL pairs**, which is not where the row was scoped.
    /// It was scoped to emit blind and let the backstop reject the mismatches, on the M4
    /// finding that a type-invalid swap is blamed on the mutated line. Measured on Giraffe,
    /// blind: **709 collected, 236 dropped (33%), four probe passes, and two WHOLE-FILE
    /// REVERTS** — a net loss against the 515 the tranche started from. The M4 finding does
    /// not carry, and the reason is specific: a composition swap mis-types the site itself,
    /// while an argument swap mis-types what the site PRODUCES, and F# blames the consumer.
    /// Both reverts are that shape —
    ///   * `portMap.Add(p, h next)` (`Routing.fs:55`) fixes the type arguments of a
    ///     `Dictionary<_, _>` declared on the line above; swapped, the error lands on the
    ///     `TryGetValue` six lines DOWN;
    ///   * `KeyValuePair(kvp.Key, StringValues …)` (`EndpointRouting.fs:292`) fixes the
    ///     element type of a `Seq.map`; swapped, the error lands on the `|> Dictionary<…>`
    ///     that consumes it.
    /// Neither position is inside any mutant's span, so the backstop can only revert the file
    /// — and both files are among Giraffe's richest.
    ///
    /// **M6c then measured what the exact test is actually worth, and it is not what the row
    /// was reopened for.** `sameTypeByIndex` is that test, and on Giraffe it admits **one**
    /// further pair. The 149 candidate pairs break down as 14 same-class literals, 1 typed
    /// same-type match, and 134 pairs whose arguments are simply *different types* — which is
    /// the whole point, since an argument swap between different types is not a mutant, it is
    /// a compile error. Emitting blind and letting the compiler score every pair puts the
    /// ceiling at **17** on the files that survive, against this rule's 15. The "~150 mutants
    /// an exact same-type test would give" that reopened the row counted the superset and
    /// assumed the fraction — the same estimation error §9 of the roadmap has now made six
    /// times, and the first time it was priced into a milestone.
    let argSwaps (mFull: Range) (elems: SynExpr list) (whole: SynExpr) =
        // `Type(Prop = v, Other = w)` and `f (?x = a, ?y = b)` are ORDER-INSENSITIVE by
        // language rule — a swap involving one is an equivalent mutant by construction, not a
        // question about the code. Same screen as #209's, read one level up. Per PAIR rather
        // than per argument list, so `M(1, 2, opt = true)` keeps the swap it does have.
        let isNamed (x: SynExpr) =
            match x with
            | EqApp _ -> true
            | _ -> false
        // Row 16's operand-swap half: `s.Replace(a, b)` → `s.Replace(b, a)`. The callee's
        // SIGNATURE proves the two arguments same-typed, so this admits the pairs the literal
        // rule cannot — a `Replace` of two variables, which is the shape row 16 was ranked on
        // (`decodeSlashes`) once the arguments stop being constants.
        let calleeProvesSameType =
            match calleeNames whole with
            | [] -> false
            | names ->
                match sameTypeArgMethods.TryGetValue(List.last names) with
                | true, n -> n = List.length elems
                | _ -> false

        if not (isPinned mFull) || isDiagnosticCall whole then
            []
        else
            let arr = List.toArray elems

            let swaps =
                [
                    for i in 0 .. arr.Length - 2 do
                        if
                            not (isNamed arr.[i] || isNamed arr.[i + 1])
                            && (calleeProvesSameType
                                || sameLiteralClass arr.[i] arr.[i + 1]
                                || sameTypeByIndex arr.[i] arr.[i + 1])
                        then
                            match swapWithin mFull arr.[i].Range arr.[i + 1].Range with
                            | Some s -> yield s
                            | None -> ()
                ]

            if List.isEmpty swaps then
                []
            else
                mk mFull mFull swaps "Argument"

    /// Row 11's `Seq` half (#239, folded in from #188). `Seq.filter p` is `seq<'a> -> seq<'a>`
    /// like its `List` and `Array` siblings, but the SOURCE need not be a `seq`: F# coerces an
    /// `int[]` into the call, so the original arm is `seq<int>` while the stage-less arm is
    /// still `int[]`, and a whole-span row's two arms must be type-IDENTICAL. The typed tier
    /// answers exactly the question that leaves open — *is the source already a `seq`?*
    ///
    /// Only the source shapes that ARE a symbol use resolve, and everything else declines:
    /// the common `xs |> Seq.map f |> Seq.skip 1` has an application on its left and no
    /// per-expression type exists for it, which is the same boundary `sameTypeByIndex` draws
    /// and for the same reason.
    let isSeqSource (lhs: SynExpr) =
        let rec bare (e: SynExpr) =
            match e with
            | SynExpr.Paren(inner, _, _, _) -> bare inner
            | _ -> e

        match bare lhs with
        | SynExpr.Ident _
        | SynExpr.LongIdent _
        | SynExpr.DotGet _ -> typeIndex.IsSeq (bare lhs).Range
        | _ -> false

    /// Row 11 — is this `|>` stage both exactly endomorphic and fully configured
    /// (`List.rev`, `Array.filter p`)? See `pipelineStageModules` for why `Seq` needs `lhs`.
    let isPipelineStage (lhs: SynExpr) (rhs: SynExpr) =
        let rec headAndArity (h: SynExpr) (n: int) =
            match h with
            | SynExpr.App(_, false, f, _, _) -> headAndArity f (n + 1)
            | SynExpr.LongIdent(_, SynLongIdent(ids, _, _), _, _) when List.length ids >= 2 -> Some(ids, n)
            | _ -> None

        match headAndArity rhs 0 with
        | Some(ids, applied) ->
            let moduleName = (ids |> List.rev |> List.item 1).idText

            match pipelineStageArity.TryGetValue (List.last ids).idText with
            | true, arity ->
                arity = applied
                && (pipelineStageModules.Contains moduleName
                    || (moduleName = "Seq" && isSeqSource lhs))
            | _ -> false
        | None -> false

    /// `--collection-literals` — the site's slice with element `i` and ONE separator excised,
    /// per element. Everything outside the cut — the brackets, the spacing, any trailing
    /// layout — survives verbatim, so this row rebuilds nothing and carries no layout risk of
    /// its own. The separator taken is the one AFTER the element, except for the last, which
    /// takes the one before: any other choice leaves a dangling `;` on one end or the other.
    /// A single-element literal drops to `[]`/`[||]`, which unifies with the `else` arm's
    /// concrete type — the whole-span rows' type-identity law is met by construction here,
    /// since every arm is the same literal minus a value.
    let dropEach (mFull: Range) (elems: SynExpr list) =
        let ss = offsetAt ft mFull.StartLine mFull.StartColumn
        let se = offsetAt ft mFull.EndLine mFull.EndColumn

        let bounds =
            elems
            |> List.map (fun x ->
                offsetAt ft x.Range.StartLine x.Range.StartColumn, offsetAt ft x.Range.EndLine x.Range.EndColumn)

        if
            ss < 0
            || se <= ss
            || bounds |> List.exists (fun (a, b) -> a < ss || b > se || b <= a)
        then
            []
        else
            let arr = List.toArray bounds

            [
                for i in 0 .. arr.Length - 1 do
                    let (s, e2) = arr.[i]

                    let cutS, cutE =
                        if arr.Length = 1 then s, e2
                        elif i < arr.Length - 1 then s, fst arr.[i + 1]
                        else snd arr.[i - 1], e2

                    if cutE > cutS then
                        yield ft.Text.Substring(ss, cutS - ss) + ft.Text.Substring(cutE, se - cutE)
            ]

    /// `--pattern-constants` — the mutable constants of one `match`, paired with the
    /// replacement each takes. Char and String only, and the two exclusions are the row's
    /// whole law:
    ///
    ///  * **Bool is out.** A bool pattern has exactly two constants, so negating one always
    ///    produces a duplicate or unreachable arm — FS0026, a warning most of the time and a
    ///    build break under `--warnaserror`. The same mutation is already row 2's wherever
    ///    the bool is an expression, so nothing is lost.
    ///  * **Numeric is out.** A numeric pattern constant is a numeric literal, and those are
    ///    already dispositioned behind `--numeric-literals` on the C# side; collecting them
    ///    here would gate one row behind two flags.
    let mutablePatternConsts (clauses: SynMatchClause list) =
        [
            for SynMatchClause(pat = clausePat) in clauses do
                for (m, k) in patternConsts clausePat do
                    let src = sourceAt ft m

                    match k with
                    | SynConst.Char ch when ch <> '\000' && src.StartsWith("'", StringComparison.Ordinal) ->
                        yield m, "'\\000'"
                    | SynConst.String(text, _, _) when
                        text <> ""
                        && (src.StartsWith("\"", StringComparison.Ordinal)
                            || src.StartsWith("@\"", StringComparison.Ordinal))
                        ->
                        yield m, "\"\""
                    | _ -> ()
        ]

    [
        for e in exprs do
            // ---- the gated rows (#191). Additive and independent of the default walk below: a
            // gated row must be invisible when its flag is off, so each one tests its own flag
            // here rather than being filtered out downstream.
            if gated "force-conditionals" then
                // Conditional forcing — `if c then` → `if true` / `if false`, the F# spelling of
                // the C# walk's row, and the one gated row whose floor is **V** rather than N:
                // it asks a coverage question ("is this branch reached?") where the rest of the
                // set asks assertion questions, and it doubles the mutants at every predicate.
                // Both arms are `bool`, so it is total. A literal condition is skipped — forcing
                // it is either a no-op or row 2's mutant wearing this row's category.
                // Not yet mirrored here: csc-mutato forces a ternary over a bare bool by default
                // (#453, docs/wayfinder/FORCE-CONDITIONALS.md). F# has no ternary apart from
                // `if … then … else`, so the whole row stays gated on this side.
                match e with
                | SynExpr.IfThenElse(ifExpr = cond) ->
                    match cond with
                    | SynExpr.Const(SynConst.Bool _, _) -> ()
                    | _ -> yield! whole cond.Range [ "true"; "false" ] "ForcedConditional"
                | _ -> ()

            if gated "option-defaults" then
                match appCall e with
                | Some(names, args) when List.length args = 2 ->
                    match optionDefaultArg.TryGetValue(String.Join(".", names)) with
                    | true, i ->
                        let src = sourceAt ft (List.item i args).Range

                        if src <> "" then
                            yield! mk e.Range e.Range [ src ] "OptionDefault"
                    | _ -> ()
                | _ -> ()

            if gated "collection-literals" then
                match listElements e with
                | Some(elems, mFull) when not (List.isEmpty elems) ->
                    if List.length elems > SmallCollectionMax then
                        say
                            $"[fsc-mutato] collection-literals: declined a {List.length elems}-element literal at line {mFull.StartLine} (data table, needs the collapse HOM)"
                    else
                        yield! mk mFull mFull (dropEach mFull elems) "CollectionLiteral"
                | _ -> ()

            if gated "pattern-constants" then
                // The site is the WHOLE `match`, never the pattern, and that is forced rather than
                // chosen: a schema is `(if Mutato.MutantContext.Sel … then A else B)`, an
                // EXPRESSION, and no F# pattern position admits one. The only place a schema can
                // stand is around the match itself, so each arm carries a complete copy of it and
                // the constant differs between them — `mk`'s `mRepl` sub-range does the rest,
                // exactly as it does for a binary operator's token inside its application.
                //
                // That duplication is the second half of this row's floor and the reason the cap
                // below is the data-table boundary: a 20-arm dispatch table with 20 mutable
                // constants would emit 21 copies of itself.
                match e with
                | SynExpr.Match(clauses = cs; range = mFull)
                | SynExpr.MatchLambda(matchClauses = cs; range = mFull) ->
                    let consts = mutablePatternConsts cs

                    if List.length consts > SmallCollectionMax then
                        say
                            $"[fsc-mutato] pattern-constants: declined a {List.length consts}-constant match at line {mFull.StartLine} (data table, needs the collapse HOM)"
                    else
                        // ONE candidate, N replacements — never N candidates over one span. See
                        // the note on `Mut`: two candidates sharing a span nest, and the parent's
                        // replacement then lands in no gap and renders as the original.
                        yield! mkAt mFull consts "PatternConstant"
                | _ -> ()
            // Row 9 — the match-guard family, keyed by SPAN rather than by shape (a guard is an
            // arbitrary expression, so this is ADDITIVE to whichever row the expression itself
            // matches below). `g` → `true` is guard REMOVAL spelled as an expression: identical
            // behaviour, and it keeps the guard's text in the dormant arm, so it cannot make a
            // later arm look unreachable the way deleting the `when` clause would. The negation
            // is the other half of the roadmap's row.
            //
            // The negation is the corpus's only replacement that prepends text ahead of the site's
            // own slice, so it is the only one that has to pay the re-indent back — see
            // `wrapSlice` (#263).
            if guardSpans.Count > 0 then
                let gs = offsetAt ft e.Range.StartLine e.Range.StartColumn
                let ge = offsetAt ft e.Range.EndLine e.Range.EndColumn

                if guardSpans.Contains(gs, ge) then
                    yield! whole e.Range [ "true"; wrapSlice "not (" (sourceAt ft e.Range) ")" ] "Guard"
            // Tranche 3, rows 15-17 — the applied `.Method(…)` call, which no other row reaches:
            // rows 12-13 see the ARGUMENTS of one, row 10 only the F#-module spelling. Matched
            // ADDITIVELY, ahead of the row-13 branch that would otherwise swallow the whole shape,
            // so a `.Replace(a, b)` keeps its operand swap as well as this row's no-op.
            match bclCall e with
            | Some(qualifier, fnId, receiver, arg, mFull) ->
                // Row 17's static half first: `Min`/`Max` sit in both tables, and one site
                // collected twice is two catalogued mutants with one meaning.
                let lookupStatic (tables: IDictionary<string, IDictionary<string, string> * string>) =
                    match tables.TryGetValue qualifier with
                    | true, (table, category) ->
                        match table.TryGetValue fnId.idText with
                        | true, sibling -> Some(sibling, category)
                        | _ -> None
                    | _ -> None

                let staticSwap =
                    match lookupStatic staticFnSwap with
                    | Some hit -> Some hit
                    // `--blank-predicates` (row 18) reads as one more static pair, so it shares
                    // the whole of tranche 3's emission path — a single-token replacement inside
                    // the call, everything else verbatim.
                    | None ->
                        if gated "blank-predicates" then
                            lookupStatic gatedStaticFnSwap
                        else
                            None

                match staticSwap with
                | Some(sibling, _) when
                    siblingNeedsOneArgument.Contains sibling
                    && (not (isOneArgument arg) || isNamedArgument arg)
                    ->
                    ()
                | Some(sibling, category) -> yield! mk mFull fnId.idRange [ sibling ] category
                | None ->
                    // Rows 15 and 17 (instance half) plus the reused C# Linq table — one token
                    // inside the call, everything else verbatim.
                    match instanceMethodSwap.TryGetValue fnId.idText with
                    | true, (sibling, category) ->
                        let unitArg =
                            match arg with
                            | SynExpr.Const(SynConst.Unit, _) -> true
                            | _ -> false

                        if not (unitArg && siblingNeedsArgument.Contains sibling) then
                            yield! mk mFull fnId.idRange [ sibling ] category
                    | _ -> ()
                // Row 16's no-op half: `s.Replace(a, b)` → `s`, the question "is this substitution
                // asserted at all?" that the operand swap cannot put. A whole-span row, so the two
                // arms must be type-IDENTICAL (the tranche-2 law): `String.Replace` and
                // `StringBuilder.Replace` both return their own receiver's type, which is what makes
                // the receiver a legal arm. A `Regex.Replace(input, repl)` — string out, `Regex`
                // receiver — does not, and is exactly what the pinned guard is here for: mis-typed,
                // it is an FS0001 on the mutated line and drops, but in unpinned result position it
                // would escape into a binding's inferred signature and cost the whole file.
                if fnId.idText = "Replace" && isPinned mFull then
                    let argCount =
                        match arg with
                        | SynExpr.Paren(SynExpr.Tuple(false, xs, _, _), _, _, _) -> List.length xs
                        | _ -> 1

                    let src = sourceAt ft receiver

                    if argCount = 2 && src <> "" then
                        yield! mk mFull mFull [ src ] "Unwrap"
            | None -> ()

            match e with
            | SynExpr.App(_, _, SynExpr.App(_, true, opExpr, lhs, _), rhs, mFull) ->
                match opIdent opExpr with
                | Some(name, mOp) ->
                    // `+` on strings has no `-`; the operand SWAP is the row that serves it
                    // instead (row 7). It replaces a drop the backstop used to pay for with a
                    // real mutant: for template building the order IS the semantics.
                    let stringConcat =
                        name = "op_Addition" && (isStringish typeIndex lhs || isStringish typeIndex rhs)

                    if stringConcat then
                        let ls = offsetAt ft lhs.Range.StartLine lhs.Range.StartColumn
                        let le = offsetAt ft lhs.Range.EndLine lhs.Range.EndColumn
                        let rs = offsetAt ft rhs.Range.StartLine rhs.Range.StartColumn
                        let re = offsetAt ft rhs.Range.EndLine rhs.Range.EndColumn

                        if ls >= 0 && le > ls && rs >= le && re > rs then
                            let l = ft.Text.Substring(ls, le - ls)
                            let r = ft.Text.Substring(rs, re - rs)
                            // Textually equal operands swap to themselves — a catalogued mutant
                            // no test can kill. The separator carries the operator token and its
                            // spacing, so `a+b` swaps to `b+a` and `a + b` to `b + a`.
                            if l <> r then
                                yield! mk mFull mFull [ r + ft.Text.Substring(le, rs - le) + l ] "StringConcat"
                    else
                        match opSwap.TryGetValue name with
                        | true, (newOps, category) ->
                            let tok = sourceAt ft mOp
                            let os = offsetAt ft mOp.StartLine mOp.StartColumn
                            let oe = offsetAt ft mOp.EndLine mOp.EndColumn

                            if
                                tok <> ""
                                && tok.Length <= 3
                                && tok |> Seq.forall (fun c -> not (Char.IsLetterOrDigit c || Char.IsWhiteSpace c))
                                && not (namedArgEqs.Contains(os, oe))
                            then
                                yield! mk mFull mOp newOps category
                        | _ -> ()
                    // Row 5 — the connective's OPERANDS, which the operator table cannot reach:
                    // `a && b` → `true && b` asks "does anything pin `a` on its own?", the
                    // question `&& → ||` never puts. A literal operand is skipped: forcing it is
                    // either a no-op or row 2's mutant under another name.
                    match neutralOf name with
                    | Some neutral ->
                        for operand in [ lhs; rhs ] do
                            match operand with
                            | SynExpr.Const(SynConst.Bool _, _) -> ()
                            | _ -> yield! whole operand.Range [ neutral ] "LogicalOperand"
                    | None -> ()
                    // Row 11 — pipeline-stage removal: `xs |> List.rev |> f` -> `xs |> f`. The
                    // site is the INNER pipe (`xs |> List.rev`) and the replacement is its own
                    // left side, so this is a whole-span row that deletes a same-line segment —
                    // the one tranche-2 shape with no layout risk at all.
                    if name = "op_PipeRight" && isPipelineStage lhs rhs then
                        let src = sourceAt ft lhs.Range

                        if src <> "" then
                            yield! mk mFull mFull [ src ] "Pipeline"
                    // Row 12 — composition-operand swap: `f >> g` -> `g >> f`, `f >=> g` ->
                    // `g >=> f`. The question it puts is "does the order of your handler,
                    // middleware or parser composition matter, and do your tests know?" —
                    // Giraffe's `applyBefore` and `applyAfter` differ by nothing else.
                    //
                    // Emitted wherever the result type is PINNED by something other than the swap
                    // itself (see `isPinned`): every other position contains a mis-typed swap as
                    // one attributable FS0001 on the mutated line, which the backstop drops. A
                    // left-nested chain (`f >> g >> h` is `(f >> g) >> h`) yields a candidate per
                    // level, and re-associating the textual swap is a no-op — composition is
                    // associative, so `h >> f >> g` means what `h >> (f >> g)` means.
                    //
                    // The syntactic guard over-screens, and #239 measured it: on Giraffe it
                    // declines 23 candidates of which **22 compile** and one costs a whole file. The
                    // exact test is `IsSwapSafeOp` — the operator's own two operand positions are
                    // the same concrete type, so the site's type is fixed whichever operand goes
                    // where and no inferred signature can move. Giraffe's `>=>` is
                    // `HttpHandler -> HttpHandler -> HttpHandler`, so `let ok x = setStatusCode
                    // 200 >=> x` is admitted; `Middleware.fs`'s `let func = Some >>
                    // Task.FromResult` is not, because `>>` is generic and stays declined. The
                    // syntactic guard remains the answer whenever the typed pass has nothing to
                    // say, which is always with the tier off.
                    if
                        composeOps.Contains(sourceAt ft mOp)
                        && (isPinned mFull || typeIndex.IsSwapSafeOp mOp)
                    then
                        match swapWithin mFull lhs.Range rhs.Range with
                        | Some swapped -> yield! mk mFull mFull [ swapped ] "Composition"
                        | None -> ()
                | None -> ()
            // Row 6 — `not e` → `e`, the F# spelling of the C# front-end's `!x -> x`. Both sides
            // are `bool`, so it is total.
            | SynExpr.App(_, false, SynExpr.Ident id, arg, mFull) when id.idText = "not" ->
                let src = sourceAt ft arg.Range

                if src <> "" then
                    yield! mk mFull mFull [ src ] "Unary"
            // Row 8 — `Some e` → `None`, and its struct spelling `ValueSome e` → `ValueNone`.
            // Syntactic proxy for `Option.Some`: a user DU case that happens to be spelled `Some`
            // fails at the backstop rather than here, which is the trade the F# front-end's
            // compile-error gate exists to make affordable.
            //
            // Both spellings are one law — `ValueSome : 'a -> 'a voption` against
            // `ValueNone : 'a voption` is `Some`/`None` with a struct representation — so the
            // replacement is type-IDENTICAL to the slice it replaces (T2a's whole-span invariant)
            // and the row stays type-total in both. `optionNone` keys the site's identifier to
            // the empty case of ITS OWN option type: the two must never cross, since `voption`
            // and `option` do not unify and a mixed arm is an FS0001 the backstop pays for.
            | SynExpr.App(_, false, SynExpr.Ident id, _, mFull) when optionNone.ContainsKey id.idText ->
                yield! mk mFull mFull [ optionNone.[id.idText] ] "Option"
            // Row 13 — same-type argument swap, tupled form: a .NET method call, an object
            // construction, or a union case built from more than one field. `new T(…)` is its own
            // node rather than an App (the shape #209's first attempt missed), so it is spelled
            // out beside the application.
            | SynExpr.App(_, false, _, SynExpr.Paren(SynExpr.Tuple(false, elems, _, _), _, _, _), mFull)
            | SynExpr.New(expr = SynExpr.Paren(SynExpr.Tuple(false, elems, _, _), _, _, _); range = mFull) when
                List.length elems >= 2
                ->
                yield! argSwaps mFull elems e
            // Row 10 — module-function sibling swap. A single-token replacement inside a
            // qualified name, so no layout risk and no expression duplication: `List.exists`
            // becomes `List.forall` and the rest of the call is untouched.
            | SynExpr.LongIdent(_, SynLongIdent(ids, _, _), _, mFull) when List.length ids >= 2 ->
                let fnId = List.last ids
                let moduleName = (ids |> List.rev |> List.item 1).idText

                match moduleFnSibling moduleName fnId.idText with
                | Some sibling -> yield! mk mFull fnId.idRange [ sibling ] "ModuleFn"
                | None -> ()
            // Row 14 — unit-expression removal, the F# BlockRemoval: the HEAD of a sequential
            // becomes `()`. A non-unit head is legal here — it is only an FS0020 *warning*, not an
            // error — so the mutated arm (`unit`) and the original arm (the head's own type) do not
            // unify (FS0001); the `ElseWrap` `ignore (…)` collapses the original arm to `unit`
            // without changing its side effects, so the schema type-checks whatever the head's type.
            //
            // The row is spelled `do (if …)` rather than `(if …)`, and that is not cosmetic:
            // a bare parenthesised expression as a STATEMENT of a computation expression is
            // FS0792, "this construct is ambiguous as part of a computation expression". Every
            // other row nests its schema inside a larger expression and never meets the rule;
            // this row's site IS the statement. `do (…)` is legal in all four positions a
            // sequential head can occupy — plain body, match arm, `seq`/`task` CE, loop body —
            // so the prefix is unconditional rather than CE-detected (measured on all four).
            | SynExpr.Sequential(isTrueSeq = true; expr1 = head) ->
                let hs = offsetAt ft head.Range.StartLine head.Range.StartColumn
                let he = offsetAt ft head.Range.EndLine head.Range.EndColumn

                match head with
                // `do expr` is a statement keyword, not an expression — the schema would put it
                // inside parens. Its operand is reachable as its own site anyway.
                | SynExpr.Do _ -> ()
                // The M5 registry's N floor: a statement that only writes human-facing text is
                // one no assertion inspects, so removing it manufactures a survivor.
                | _ when isDiagnosticStatement printers isInvariant head -> ()
                | _ when hs < 0 || he <= hs -> ()
                // `[ a; b ]` is a Sequential whose parts are ELEMENTS, not statements.
                | _ when comprehensions |> List.exists (fun (s, e2) -> hs >= s && he <= e2) -> ()
                // …and the head must CONTAIN no CE keyword construct, not merely fail to be one.
                | _ when ceConstructs |> List.exists (fun (s, e2) -> s >= hs && e2 <= he) -> ()
                | _ ->
                    yield!
                        (whole head.Range [ "()" ] "BlockRemoval"
                         |> List.map (fun c ->
                             { c with
                                 Prefix = "do "
                                 ElseWrap = ("ignore (", ")")
                             }))
            // Row 2 — boolean literal. Row 3 — char literal to the null char. Both are
            // single-token, so neither carries any layout risk.
            | SynExpr.Const(SynConst.Bool b, mLit) when sourceAt ft mLit = (if b then "true" else "false") ->
                yield! whole mLit [ (if b then "false" else "true") ] "Boolean"
            | SynExpr.Const(SynConst.Char c, mLit) when
                c <> '\000' && (sourceAt ft mLit).StartsWith("'", StringComparison.Ordinal)
                ->
                yield! whole mLit [ "'\\000'" ] "Char"
            // String literal: `"x"` → `""` (tranche 1, row 1). An already-empty literal has no
            // emptier form, so it is skipped rather than given a marker value. `String.Empty` is
            // skipped with it: C#'s String gives both spellings of the empty string a marker
            // (`""`, and `string.Empty` since #528), F# gives neither. Two guards
            // before the site is taken: the M5 carve-outs, and a check that the range really
            // does open on a quote — a desugaring can synthesise a `SynConst.String` whose
            // range points at something else entirely, and splicing over that would corrupt
            // unrelated source rather than fail a probe.
            | SynExpr.Const(SynConst.String(text, _, _), mLit) when text <> "" ->
                let src = sourceAt ft mLit
                let s = offsetAt ft mLit.StartLine mLit.StartColumn
                let e2 = offsetAt ft mLit.EndLine mLit.EndColumn

                if
                    (src.StartsWith("\"", StringComparison.Ordinal)
                     || src.StartsWith("@\"", StringComparison.Ordinal))
                    && not (carved.Contains(s, e2))
                then
                    yield! mk mLit mLit [ "\"\"" ] "String"
            | _ -> ()
    ]
    // Ids are assigned AFTER deduplication: two candidates over the same span with the
    // same operator are the same mutation, and emitting both makes the outer one an
    // unkillable phantom (see the Lambda note in collectExprsAndBindings). Belt-and-braces
    // for any future AST case that re-reaches an expression through a second field.
    //
    // The Category is part of the key because tranche 1 made position stop identifying a
    // mutation: FOUR rows replace a site's whole slice, so `OpStart = Start` for all of
    // them, and `not x` inside a `&&` (row 6 and row 5) or a `when not x` guard (row 6 and
    // row 9) collides on position alone. Position-only silently kept whichever the walk
    // reached first and dropped a real mutant on every such site. A genuine M1 duplicate is
    // the SAME row twice, so it still collapses.
    //
    // The replacement SET is the key, not its head: a site owns N replacements now, and
    // `--pattern-constants` is the row where they differ from each other. Keying on
    // `(List.head c.Muts)` would let two candidates over one span agree on their first
    // replacement and disagree on the rest, and one of them — whichever the walk reached
    // second — would be dropped as a duplicate it is not.
    |> List.distinctBy (fun c -> c.Start, c.End, c.Category, [ for m in c.Muts -> m.OpStart, m.OpEnd, m.NewOp ])
    |> List.map (fun c ->
        { c with
            Muts = c.Muts |> List.map (fun m -> { m with Id = nextId () })
        })

/// The gated-operator set (#191): comma-separated flag names, empty = every gated row off.
/// The inverse of `TypeFilter`'s default on purpose — an unset filter means "everything",
/// an unset gate list means "nothing", because a gated row that turned itself on when the
/// plumbing failed would be the one failure mode this whole mechanism exists to prevent.
let GatedSet (csv: string) : string -> bool =
    let set =
        HashSet<string>(
            (if isNull csv then "" else csv)
                .Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase
        )

    fun name -> set.Contains name

/// The C# engine's TypeFilter semantics: comma-separated prefixes, empty = everything.
let TypeFilter (csv: string) : string -> bool =
    let filters =
        (if isNull csv then "" else csv)
            .Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)

    if filters.Length = 0 then
        (fun _ -> true)
    else
        fun t ->
            filters
            |> Array.exists (fun f -> t = f || t.StartsWith(f + ".", StringComparison.Ordinal))

/// The C# engine's --files semantics (csc-mutato's FileGlobMatches, kept glob-for-glob):
/// comma-separated globs, each matched case-insensitively against the file NAME
/// ("CodePrinter.fs") or a whole PATH SUFFIX ("**/Printing/*.fs"); `*` stops at a
/// directory separator, `**` does not. Empty = every user source.
let FileGlobs (csv: string) : string -> bool =
    let bodies =
        (if isNull csv then "" else csv)
            .Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Array.map (fun g ->
            Regex.Escape(g.Replace('\\', '/')).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "."))

    if bodies.Length = 0 then
        (fun _ -> true)
    else
        fun path ->
            let norm = path.Replace('\\', '/')
            let name = norm.Substring(norm.LastIndexOf '/' + 1)

            bodies
            |> Array.exists (fun b ->
                Regex.IsMatch(name, "^" + b + "$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(norm, "(^|/)" + b + "$", RegexOptions.IgnoreCase))

// ---------- splicing ----------
// Schemata — one Sel-chain per site, one arm per replacement, the F# spelling of the
// C# engine's `(Sel(a)==a ? m1 : Sel(b)==b ? m2 : orig)` ternary chain:
//
//   (if Mutato.MutantContext.Sel <id1> = <id1> then <mut1>
//    elif Mutato.MutantContext.Sel <id2> = <id2> then <mut2>
//    else <orig>)
//
// A DISTINCT id per arm, not one group id per site: the coverage map is keyed by mutant
// id, so a shared id would leave every sibling looking uncovered and the orchestrator
// would never schedule it. Sel records coverage on every evaluation (dormant included),
// which is what feeds the baseline coverage pass — and at baseline (ActiveId = 0) no arm
// matches, so every id in the chain is evaluated and recorded, exactly as before.
// Nested candidates duplicate inner schemata into EVERY arm (same shape a bottom-up
// Roslyn rewrite produces). Rendering records the FINAL span of every mutated-arm copy,
// which is what makes backstop blame exact.

type private Node = { C: Cand; Children: Node list }

let rec private nest (items: Cand list) : Node list =
    match items with
    | [] -> []
    | c :: rest ->
        let inside, siblings =
            rest |> List.partition (fun x -> x.Start >= c.Start && x.End <= c.End)

        { C = c; Children = nest inside } :: nest siblings

type private Span =
    {
        Id: int
        Start: int
        End: int
        Mutated: bool
    }

let private nlRun = Regex(@"[ \t]*\r?\n[ \t]*", RegexOptions.Compiled)

/// `baseCol` is the OUTPUT column this copy's first character lands on. Everything a copy
/// emits from source is padded by one constant delta — `baseCol` minus the source column
/// the copy starts at — so the copy's interior keeps its exact relative shape and only
/// moves right. That constant is the whole of M3: a per-line or post-child recomputed
/// delta would slide sibling lines apart (a `match` whose second arm outdents relative to
/// the first is a parse error), while one delta per copy cannot. A nested schema inside
/// the copy gets its own, larger delta, which only ever pushes ITS interior further right
/// inside its own parentheses.
let rec private render
    (ft: FileText)
    (s0: int)
    (s1: int)
    (nodes: Node list)
    (op: (int * int * string) option)
    (baseCol: int)
    : string * ResizeArray<Span> =
    let sb = StringBuilder()
    let spans = ResizeArray<Span>()
    let mutable cur = s0
    let delta = max 0 (baseCol - columnAt ft s0)
    let pad = String(' ', delta)
    // Tracked rather than derived: schema openers add columns without consuming source,
    // so the only honest reading of "where the next child starts" is the text so far.
    let mutable outCol = baseCol

    let appendText (s: string) =
        sb.Append s |> ignore
        let i = s.LastIndexOf '\n'
        outCol <- if i < 0 then outCol + s.Length else s.Length - i - 1

    let appendGap (upTo: int) =
        let raw =
            match op with
            | Some(os, oe, newOp) when os >= cur && oe <= upTo ->
                ft.Text.Substring(cur, os - cur) + newOp + ft.Text.Substring(oe, upTo - oe)
            | _ -> ft.Text.Substring(cur, upTo - cur)

        appendText (if delta = 0 then raw else raw.Replace("\n", "\n" + pad))
        cur <- upTo

    // A WHOLE-SPAN replacement (`not e` → `e`, `Some e` → `None`, a guard forced to `true`,
    // an operand swap) leaves nothing of the original slice behind, so the arm is the
    // replacement text and nothing else. Taking the general path instead would be a silent
    // phantom: `appendGap` only splices the replacement into a gap that CONTAINS it, and a
    // nested child candidate breaks the slice into gaps that each contain only part of it —
    // so every gap would emit original source and the arm would render identical to the
    // original, catalogued and unkillable (the M1 shape, arrived at from the other side).
    // The children keep their own schemata in the `else` arm, which is where the original
    // text — the only place they mean anything — still lives.
    if
        (match op with
         | Some(os, oe, _) -> os <= s0 && oe >= s1
         | None -> false)
    then
        let (_, _, newOp) = Option.get op
        appendText (if delta = 0 then newOp else newOp.Replace("\n", "\n" + pad))
        sb.ToString(), spans
    else

        for n in nodes do
            if n.C.Start >= cur then
                appendGap n.C.Start
                let schemStart = sb.Length
                let mutable opener = n.C.Prefix + "(if Mutato.MutantContext.Sel "

                for m in n.C.Muts do
                    // Each arm is PARENTHESISED (#229). An arm's text is the site's own slice,
                    // which may end in a construct that runs to the end of the expression and
                    // swallows whatever token follows — a bare `if … then … else …`, a `match`,
                    // a `fun`. Unparenthesised, the schema's own ` elif `/` else ` then binds to
                    // the ARM instead of to the schema and the file fails the PARSE gate, which
                    // has no narrowing below whole-file: `n + if addNewline then 1 else 0` on
                    // line 113 of Fantomas.Core's `CodePrinter.fs` cost all ~615 of that file's
                    // candidates. This is the F# spelling of the C# front-end's dangling-else
                    // defect. Wrapping unconditionally is the safe direction — a redundant pair
                    // of parens around an expression is inert, and it costs one output column,
                    // which `outCol` already carries into the copy's re-indent delta. The final
                    // `else` arm needs no wrap: the schema's own `)` closes right behind it, so
                    // there is no following token for a trailing construct to swallow.
                    appendText (opener + string m.Id + " = " + string m.Id + " then (")
                    opener <- " elif Mutato.MutantContext.Sel "
                    let mutStart = sb.Length

                    let mutText, mutSpans =
                        render ft n.C.Start n.C.End n.Children (Some(m.OpStart, m.OpEnd, m.NewOp)) outCol

                    appendText mutText

                    for s in mutSpans do
                        spans.Add
                            { s with
                                Start = s.Start + mutStart
                                End = s.End + mutStart
                            }

                    appendText ")"

                    spans.Add
                        {
                            Id = m.Id
                            Start = mutStart
                            End = sb.Length
                            Mutated = true
                        }

                appendText " else "
                let (elsePre, elsePost) = n.C.ElseWrap
                appendText elsePre
                let origStart = sb.Length
                let origText, origSpans = render ft n.C.Start n.C.End n.Children None outCol
                appendText origText

                for s in origSpans do
                    spans.Add
                        { s with
                            Start = s.Start + origStart
                            End = s.End + origStart
                        }

                appendText elsePost
                appendText ")"
                // Whole-schema fallback span, once per arm: an error landing on the chain
                // itself (an opener, or a gap between arms) is attributable to the site but
                // not to a particular replacement, so blame takes them one at a time and the
                // next probe pass re-judges the rest.
                for m in n.C.Muts do
                    spans.Add
                        {
                            Id = m.Id
                            Start = schemStart
                            End = sb.Length
                            Mutated = false
                        }

                cur <- n.C.End

        appendGap s1
        sb.ToString(), spans

/// The mutated slice on its own (for the catalog's Replacement column): the original
/// slice with the operator token swapped. Per ARM — the siblings at a site differ only in
/// this column and the Symbol. A multi-line slice is folded onto one line HERE and only
/// here: the emitted code keeps its layout (M3), but the report renders this in a single
/// cell beside LineText, where a folded one-liner is the readable form.
let private replacementText (ft: FileText) (c: Cand) (m: Mut) =
    let raw =
        ft.Text.Substring(c.Start, m.OpStart - c.Start)
        + m.NewOp
        + ft.Text.Substring(m.OpEnd, c.End - m.OpEnd)

    if c.MultiLine then nlRun.Replace(raw, " ") else raw

// ---------- mutant source location (parity with csc-mutato, PR #180) ----------

let private sha8 (s: string) =
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes s)).Substring(0, 8)

/// Where the rewritten sources (plus the injected runtime and the rewritten rsp) land: a
/// `mutants/` folder beside the compiler's intermediate output — `obj/mutato/<config>/
/// <tfm>/mutants/` under the CLI's isolation, the project's normal obj otherwise. Same
/// contract as csc-mutato's MutantSourceDir: self-contained, discoverable with `ls`,
/// in-tree for SourceLink, per-TFM by construction; derived from the argv so every entry
/// point gets it. Emptied on rewrite (`emptyFirst`) so an out-of-scope file can't leave
/// an orphan behind; every way the path can be refused — unwritable, locked/too long,
/// malformed, stray colon — falls back to the caller's scratch path rather than failing
/// the compile. (No .editorconfig chain-cutting here: fsc has no analyzer pipeline for
/// the repo's path-scoped configs to re-enter through.)
let MutantDirFor (argv: string[], fallback: string, emptyFirst: bool) : string =
    let useFallback () =
        Directory.CreateDirectory fallback |> ignore
        fallback

    let outDir =
        argv
        |> Array.tryPick (fun a ->
            if a.StartsWith "-o:" then
                Some(Path.GetDirectoryName(Path.GetFullPath(a.Substring 3)))
            else
                None)

    match outDir with
    | Some d when not (String.IsNullOrEmpty d) ->
        try
            let dir = Path.Combine(d, "mutants")

            if emptyFirst && Directory.Exists dir then
                Directory.Delete(dir, recursive = true)

            Directory.CreateDirectory dir |> ignore
            dir
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> useFallback ()
    | _ -> useFallback ()

/// Where one rewritten source lands: mirror its path relative to the project directory
/// (fsc's cwd), so `mutants/Retry/Helper.fs` reads naturally and same-named files in
/// different folders cannot collide. Out-of-tree (linked/shared) sources go under
/// `_external/<hash of their directory>` keeping the file name; a path that tips over
/// MAX_PATH flattens to a deterministic hash-suffixed name at the root.
let private mutantPath (mutantDir: string) (baseDir: string) (abs: string) =
    let rel =
        let r = Path.GetRelativePath(baseDir, abs)

        if Path.IsPathRooted r || r.StartsWith ".." then
            let dir = (string (Path.GetDirectoryName abs)).Replace('\\', '/')
            Path.Combine("_external", sha8 dir, Path.GetFileName abs)
        else
            r

    let path = Path.Combine(mutantDir, rel)

    try
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        path
    with :? PathTooLongException ->
        Path.Combine(
            mutantDir,
            Path.GetFileNameWithoutExtension abs
            + "_"
            + sha8 (rel.Replace('\\', '/'))
            + Path.GetExtension abs
        )

// ---------- injected runtime ----------

let private runtimeSource =
    use s =
        Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream "InjectedMutantContext.fs"

    use r = new StreamReader(s)
    r.ReadToEnd()

// ---------- the recovery bisect (#204) — shared by the parse gate (#236) and the backstop (#237) ----------
//
// Both of this file's gates used to jump from "this error names no arm of ours" straight to
// a maximal move: drop the whole file, or bail the whole project to pass-through. #204
// declined every scope-guessing alternative — declaration scope has no answer for an error
// blamed in a file with NO mutants (the culprit is elsewhere and there is no enclosing
// declaration), "the enclosing declaration" is not one thing so the level is guesswork, and
// the recorded scopes are in ORIGINAL coordinates while errors arrive in SPLICED ones — and
// chose the one candidate that needs no theory of blame at all: remove halves and re-ask.
// The answer is definitionally correct because the judge is the same judge.
//
// `isClean live` builds the artefact from exactly the arms in `live` and says whether it
// comes back clean; the caller owns what that costs (an in-process parse at the parse gate,
// an in-process whole-project check at the backstop). `groups` are the suspects in PIVOT
// order — the caller's prior about where guilt is likely. A group is judged against the arms
// of the earlier groups that SURVIVED, so an interaction between two groups lands on the
// later one; a good prior converges faster and a bad one costs only depth, never accuracy.
// That is the whole difference between a prior and a verdict, which is what the parse gate's
// old multi-line cut got wrong (#229: 34 innocent arms dropped to catch one guilty one).
//
// Returns the guilty arms, the passes spent, and whether the budget ran out. On exhaustion
// the arms still merely under SUSPICION come back as guilty — so the caller drops the block
// under suspicion, by construction no wider than the scope being bisected, instead of
// falling back to the maximal move it was called to avoid.
let internal Bisect (budget: int) (isClean: int list -> bool) (groups: int list list) : int list * int * bool =
    let mutable passes = 0
    let mutable exhausted = false

    let check live =
        passes <- passes + 1
        isClean live

    /// `keep` is known clean. Returns the guilty subset of `suspects` — the arms that must
    /// go for `keep @ suspects` to come back clean. `knownBad` says the caller has already
    /// measured `keep @ suspects` failing, so the confirming pass is skipped.
    let rec resolve (keep: int list) (suspects: int list) (knownBad: bool) : int list =
        if List.isEmpty suspects then
            []
        elif passes >= budget then
            exhausted <- true
            suspects
        elif not knownBad && check (keep @ suspects) then
            []
        else
            match suspects with
            // The caller proved `keep` clean and `keep @ [one]` broken, so this needs no
            // pass of its own: `one` IS the culprit.
            | [ one ] -> [ one ]
            | _ ->
                let half = List.length suspects / 2
                let a, b = List.truncate half suspects, List.skip half suspects
                let ga = resolve keep a false
                let keptA = a |> List.filter (fun x -> not (List.contains x ga))
                // `b` is judged against the arms of `a` that SURVIVED, so an interaction
                // between the halves lands on `b`. And when none of `a` was guilty,
                // `keep @ a @ b` is the set we already know fails.
                ga @ resolve (keep @ keptA) b (List.isEmpty ga)

    let mutable keep = []
    let mutable guilty = []
    // The whole set is known bad — that is why anyone is here — so a group with nothing
    // after it, and nothing guilty before it, needs no confirming pass of its own.
    let mutable allEarlierClean = true

    let rec go (gs: int list list) =
        match gs with
        | [] -> ()
        | g :: rest ->
            let g' = resolve keep g (allEarlierClean && List.isEmpty (List.concat rest))
            guilty <- guilty @ g'
            keep <- keep @ (g |> List.filter (fun x -> not (List.contains x g')))
            allEarlierClean <- allEarlierClean && List.isEmpty g'
            go rest

    go groups
    guilty, passes, exhausted

/// A bisect over `n` arms costs ~2·log2(n) passes per independent culprit, so every budget
/// in this file is a multiple of this.
let internal Log2Ceil (n: int) =
    let rec go n =
        if n <= 1 then 0 else 1 + go ((n + 1) / 2)

    go n

// ---------- backstop against the real fsc ----------

let private errorRx =
    Regex(@"^\s*(?<file>.+?)\s*\((?<l>\d+),(?<c>\d+)[^)]*\)\s*:\s*error\s", RegexOptions.Compiled)

/// 15 minutes: ~40x the slowest probe compile in the corpus (Fantomas.FCS, ~12s) — a bound
/// on hanging, not on compiling. Named because two callers need THIS number and not each
/// other's: the probe switch below defaults to it, and the reference compile (#287) takes it
/// literally, switch or no switch.
[<Literal>]
let private ProbeBoundDefaultMs = 900_000

/// The probe's own watchdog (#285), and the reason it can be one: an out-of-process
/// compile is KILLABLE, so unlike the in-process check's cancellation this really does
/// reclaim the work. `0` disables it.
let private probeBoundMs () =
    match Int32.TryParse(Environment.GetEnvironmentVariable "MUTATO_FSHARP_PROBE_BOUND_MS") with
    | true, n when n >= 0 -> n
    | _ -> ProbeBoundDefaultMs

/// `None` is the compile exceeding `bound` and being killed. The bound is a PARAMETER
/// rather than a read of the switch because #287's narrowing asks the same question at a
/// tighter, machine-derived bound — and because a pass that is deliberately allowed to be
/// killed must say so at the call site, not have it inferred from the environment.
let private runFscBounded
    (bound: int)
    (hostExe: string)
    (realFscDll: string)
    (rspPath: string)
    (args: string seq)
    : string list option =
    // One arg per line, VERBATIM (see forwardViaRsp): fsc never splits an rsp line on
    // whitespace, so spaced paths need no quoting — and quoting a switch would break it.
    File.WriteAllLines(rspPath, args)
    let psi = Diagnostics.ProcessStartInfo(hostExe)
    psi.ArgumentList.Add realFscDll
    psi.ArgumentList.Add("@" + rspPath)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    use p = Diagnostics.Process.Start psi
    let stdout = p.StandardOutput.ReadToEndAsync()
    let stderr = p.StandardError.ReadToEndAsync()
    // Kill the tree, not the process: `fsc` is `dotnet fsc.dll`, and on a bound this loose
    // the thing that expired is by construction a compile nobody is waiting for.
    if bound > 0 && not (p.WaitForExit bound) then
        (try
            p.Kill true
         with _ ->
             ())
        // `Kill` only REQUESTS termination. Returning on the request rather than on the exit
        // would start the pass-through compile while the pathological `fsc` still holds its
        // cores and its heap — and reclaiming exactly that is the one thing this bound can do
        // that the in-process check's cannot. The wait is itself bounded, because a process
        // that cannot be reaped must not re-hang the run in the code that is standing it down.
        (try
            p.WaitForExit 10_000 |> ignore
         with _ ->
             ())

        None
    else
        p.WaitForExit()
        Some [ yield! stdout.Result.Split('\n'); yield! stderr.Result.Split('\n') ]

// ---------- entry point (tupled for the harness + Program.fs) ----------

type private MutFile =
    {
        OrigArg: string
        FullPath: string
        Ft: FileText
        TempPath: string
        mutable Cands: Cand list
        mutable FinalFt: FileText
        mutable Spans: ResizeArray<Span>
    }

let Run
    (
        argv: string[],
        tempRoot: string,
        catalogPath: string,
        hostExe: string,
        realFscDll: string,
        onlyFileName: string,
        typeFilter: string,
        fileGlobs: string,
        gatedOps: string,
        noBackstop: bool,
        typedTier: bool,
        log: Action<string>
    ) : string[] =
    let say (s: string) = log.Invoke s

    let outFileName =
        argv
        |> Array.tryPick (fun a ->
            if a.StartsWith "-o:" then
                Some(Path.GetFileName(a.Substring 3))
            else
                None)
        |> Option.defaultValue ""
    // Scope to the intended output only: MSBuild flows DotnetFscCompilerPath to project
    // REFERENCES too, and their mutants would be phantoms (baked into assemblies the
    // runner never swaps in) — same contract as MUTATO_ONLY.
    if
        onlyFileName <> ""
        && not (String.Equals(outFileName, onlyFileName, StringComparison.OrdinalIgnoreCase))
    then
        say $"[fsc-mutato] skip {outFileName} (only={onlyFileName})"
        argv
    else

        let isSourceArg (a: string) =
            not (a.StartsWith "-")
            && (a.EndsWith ".fs" || a.EndsWith ".fsi" || a.EndsWith ".fsx")

        let isGenerated (full: string) =
            let p = full.Replace('\\', '/')
            p.Contains "/obj/" || p.Contains "/bin/"
        // The A/B for the line-directive screen (`lineDirectiveRx`, #244), and the escape hatch
        // for a target the screen reads wrong. ON puts the pre-#244 behaviour back — directive-
        // bearing files are mutated, and their diagnostics come back at coordinates blame cannot
        // trust. The blame loops' own fail-open branches are only reachable from there, which is
        // what the fixtures use it for.
        let mutateGenerated =
            Environment.GetEnvironmentVariable "MUTATO_FSHARP_MUTATE_GENERATED" = "1"

        let defines =
            argv
            |> Array.choose (fun a ->
                if a.StartsWith "--define:" then
                    Some(a.Substring 9)
                else
                    None)
            |> Array.toList

        let typeMatches = TypeFilter typeFilter
        let fileInScope = FileGlobs fileGlobs

        if fileGlobs <> "" then
            say $"[fsc-mutato] file scope: {fileGlobs}"

        let gated = GatedSet gatedOps

        if gatedOps <> "" then
            say $"[fsc-mutato] gated operators on: {gatedOps}"

        let checker = FSharpChecker.Create()
        let mutable nextId = 0

        let newId () =
            nextId <- nextId + 1
            nextId

        // The rewritten sources land beside fsc's intermediate output (see MutantDirFor);
        // paths mirror the project-relative layout, so fsc's cwd — the project dir — is the
        // mirroring base.
        let mutantDir = MutantDirFor(argv, tempRoot, true)
        let baseDir = Directory.GetCurrentDirectory()
        // Probe compiles are throwaway scratch, not compile inputs — dot-prefixed inside the
        // mutant dir so the run stays self-contained (nothing lands in /tmp) without a probe
        // dll being mistaken for output someone should care about.
        let probeDir = Directory.CreateDirectory(Path.Combine(mutantDir, ".probe")).FullName
        let runtimePath = Path.Combine(mutantDir, "MutatoMutantContext.fs")
        File.WriteAllText(runtimePath, runtimeSource)

        // ---------- shared whole-project checker (typed tier + blame front-run) ----------
        // ONE TransparentCompiler checker serves every whole-project question this process
        // asks: the typed tier's check of the PRISTINE sources and the blame front-run's
        // checks of the mutated ones. They are deliberately the same project identity — same
        // file list (runtime header included), same options, same load time — differing only
        // in the mutated files' text, so when the tier has run, the front-run's first check
        // is an INCREMENTAL re-check of the files whose text changed instead of a cold
        // whole-project check. The cold check's cost is dominated by one-time process
        // warm-up (JIT of the type-checker plus first reference import — measured: the same
        // check is 2,672ms cold and 846ms warm even on a FRESH checker), so whichever of the
        // two runs first pays it and the other rides.
        //
        // The module-level `checker` above stays legacy and serves `ParseFile` only:
        // `ParseAndCheckProject` on legacy `FSharpProjectOptions` THROWS under
        // `useTransparentCompiler = true`, and the two obvious ways to serve in-memory text
        // to a legacy checker are SILENT no-ops that return the PRISTINE project's
        // diagnostics quickly (#211): `DocumentSource.Custom` is consulted once when the
        // incremental builder first loads a file and never again, and `FSharpFileSnapshot`
        // versions are ignored by the legacy checker, which converts the snapshot back to
        // options and reads from disk. Whatever asserts on snapshot paths must assert real
        // counts, never that the outcome looks reasonable.
        //
        // NEVER construct a "lean" checker here. Turning off the tooling-only caches saves
        // ≤5% and makes GetAllUsesOfAllSymbols() return zero uses SILENTLY, which reads
        // exactly like a project with no string-typed values (measured, #185).
        let tcChecker = lazy FSharpChecker.Create(useTransparentCompiler = true)
        // argv -> the three buckets a snapshot keeps apart, because reference staleness is
        // tracked by timestamp and source staleness by version.
        // `GetProjectOptionsFromCommandLineArgs` folds them all into one list.
        let snapshotRefs =
            lazy
                [
                    for a in argv do
                        if a.StartsWith "-r:" then
                            let p = a.Substring 3

                            if File.Exists p then
                                {
                                    Path = p
                                    LastModified = File.GetLastWriteTimeUtc p
                                }
                ]

        let snapshotOptions =
            lazy
                [
                    for a in argv do
                        if a.StartsWith "-" && not (a.StartsWith "-r:") then
                            if a.StartsWith "-o:" then
                                yield "-o:" + Path.Combine(probeDir, Path.GetFileName(a.Substring 3))
                            else
                                yield a
                    // The same demotion `buildArgv` gives the real probe: schemata everywhere
                    // trip style warnings, and a project building with `--warnaserror` would
                    // otherwise hand the blame loop errors that are not type errors at all.
                    yield "--warn:0"
                    yield "--warnaserror-"
                ]
        // Constant, so the project identity is stable across passes and only the file
        // versions invalidate.
        let snapshotLoadTime = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)

        /// `mutatedTextFor` serves a file's CURRENT mutated text by full path, or None for
        /// the on-disk original — snapshots read the ORIGINAL paths either way, so signature
        /// files sit beside their implementations and the relocation that caused #210 is not
        /// in this loop at all.
        let mkSnapshot (mutatedTextFor: string -> string option) =
            let files =
                [
                    let mutable injected = false

                    for a in argv do
                        if isSourceArg a then
                            if not injected then
                                injected <- true
                                yield FSharpFileSnapshot.CreateFromFileSystem runtimePath

                            let full = Path.GetFullPath a

                            match mutatedTextFor full with
                            | Some text -> yield FSharpFileSnapshot.CreateFromString(full, text)
                            | None -> yield FSharpFileSnapshot.CreateFromFileSystem full
                ]

            FSharpProjectSnapshot.Create(
                projectFileName = outFileName + ".fsproj",
                outputFileName = Some(Path.Combine(probeDir, outFileName)),
                projectId = None,
                sourceFiles = files,
                referencesOnDisk = snapshotRefs.Value,
                otherOptions = snapshotOptions.Value,
                referencedProjects = [],
                isIncompleteTypeCheckEnvironment = false,
                useScriptResolutionRules = false,
                loadTime = snapshotLoadTime,
                unresolvedReferences = None,
                originalLoadReferences = [],
                stamp = None
            )

        // ---------- typed tier (M6, #211) — OPT-IN, off by default ----------
        // ONE whole-project check of the ORIGINAL sources, before anything is spliced.
        //
        // It is off by default because it was measured and did not pay. That reading has since
        // been RE-measured twice, and the second reading is not the first:
        //
        //   * At M6a the tier changed no output at all — Giraffe kept the same 218 mutants
        //     either way and Fantomas.Core was byte-identical (1,061 / 265 / 796) for 3.6s.
        //   * It now DOES change output, because tranche 1 gave `isStringish` a consumer that
        //     EMITS rather than screens. On Giraffe today, 576 candidates either way:
        //     **549 kept untyped, 558 typed** — nine `+`-on-string-*variables* sites that used to
        //     be an Arithmetic candidate the backstop dropped are a StringConcat mutant instead.
        //     Nine mutants and nine fewer drops, for +2.9s (typecheck 3.2s, less the 0.25s the
        //     collect phase gives back). Since re-priced by the shared transparent checker:
        //     typecheck ~2.55s, and it leaves the blame front-run's first check incremental
        //     (docs/FSHARP-TYPED-TIER-COST.md §5.7).
        //
        // On Fantomas.FCS, the one target whose backstop loop ever failed to converge, a typed
        // operator screen would have prevented 13 of 5,205 candidates (0.25%) for a 9.4s check;
        // the actual cause there was the named-argument defect (#208), fixed syntactically by
        // #209.
        //
        // What kept it out is not the price but the principle at the top of this file: the
        // judge IS the emitter, no FCS version-skew verdicts. A mis-parse costs one unmutated
        // file; a wrong TYPED verdict from a pinned FCS about code a different fsc will compile
        // is silent and unbounded. Backstop mistakes are detectable, typed-tier mistakes are
        // not — see the five silent no-ops documented in docs/FSHARP-TYPED-TIER-COST.md §5.2.
        //
        // Kept, rather than deleted, for the rows with no syntactic proxy: the string-concat
        // operand swap (roadmap row 7), which must know an operand is string-typed in order to
        // EMIT, and row 13's exact same-type test (`sameTypeByIndex`). Delete this tier if both
        // are dispositioned away.
        //
        // What it is NOT worth, measured rather than projected (#211, M6c): row 13's exact
        // same-type test buys ONE mutant on Giraffe against the syntactic literal rule, with a
        // blind-emission ceiling of 17 against that rule's 15. The ~150 that reopened M6 was a
        // superset count times a guessed fraction. The one M6c consumer that is worth its build
        // is the exact PINNED-RESULT-TYPE test: dropping the syntactic guard outright takes
        // Giraffe 559 -> 578 (Composition 17 -> 39, the guard's whole screened population) and
        // costs one whole-file revert, so an exact guard is worth ~+24 and is the only piece of
        // M6c with a measured case.
        //
        // Fails OPEN in every direction. A pin skew that cannot check this project, a
        // resolution failure, a symbol the API throws on: the index comes back empty and
        // collection degrades to exactly the pre-M6 syntactic screens. It can never break a
        // build, and it can never cause a wrong emission — only a missed refinement.
        //
        let typedIndexFor =
            let byFile = Dictionary<string, TypeIndex>(StringComparer.OrdinalIgnoreCase)

            if not typedTier then // MUTATO_FSHARP_TYPES=1, read at the entry point (Program.fs)
                () // the default: untyped collection, screens as they were before M6
            else
                let sw = Diagnostics.Stopwatch.StartNew()

                try
                    // The shared checker, checking the pristine snapshot — the SAME project
                    // identity the blame front-run will re-check with mutated text, which is
                    // what turns the front-run's first check incremental (see above).
                    let res =
                        tcChecker.Value.ParseAndCheckProject(mkSnapshot (fun _ -> None))
                        |> Async.RunSynchronously

                    let uses = res.GetAllUsesOfAllSymbols()

                    for su in uses do
                        // Per-use, not per-project: FullType and TryFullName both throw on
                        // shapes the compiler is happy with, and one of them must not cost the
                        // whole index.
                        try
                            match su.Symbol with
                            | :? FSharpMemberOrFunctionOrValue as mfv when not su.IsFromDefinition ->
                                let t = stripAbbreviations mfv.FullType
                                // FCS reports FileName as it appeared in argv, which MSBuild
                                // writes RELATIVE to the project directory — while collection
                                // looks up by full path. Normalise here or every lookup silently
                                // misses and the tier reads as a no-op.
                                let idx =
                                    let key = Path.GetFullPath su.FileName

                                    match byFile.TryGetValue key with
                                    | true, i -> i
                                    | _ ->
                                        let i = TypeIndex.Empty
                                        byFile.[key] <- i
                                        i

                                if t.HasTypeDefinition then
                                    match t.TypeDefinition.TryFullName with
                                    | Some("System.String" | "System.Char") ->
                                        idx.Stringish.Add(struct (su.Range.StartLine, su.Range.StartColumn)) |> ignore
                                    | _ -> ()
                                // M6c's exact same-type test. Whole-range keyed, and deliberately
                                // NOT restricted to non-function types. The first cut excluded
                                // them on the theory that a function-typed use is the head of an
                                // application, whose type is not the application's — which is
                                // true of heads and irrelevant here, because the only ranges ever
                                // looked up are whole ARGUMENT expressions. On a middleware
                                // library that exclusion is most of the corpus: Giraffe's
                                // `HttpHandler` is an abbreviation for a function type, and the
                                // adjacent-handler pairs row 13 exists to swap are exactly the
                                // ones it silently dropped (measured: 62 of 90 use/use pairs
                                // unresolved with it in, 8 without).
                                (let rk =
                                    struct (su.Range.StartLine,
                                            su.Range.StartColumn,
                                            su.Range.EndLine,
                                            su.Range.EndColumn)

                                 match canonicalType 0 t with
                                 | Some k ->
                                     // Two uses over one exact range would make the answer
                                     // order-dependent. Neither wins: ambiguity is declined.
                                     match idx.Types.TryGetValue rk with
                                     | true, existing when existing <> k -> idx.Types.[rk] <- TypeIndex.Ambiguous
                                     | true, _ -> ()
                                     | _ -> idx.Types.[rk] <- k
                                 | None -> ()
                                 // #239's two facts. Both are properties of the SAME use the
                                 // canonical key is taken from, so they cost one more look at a
                                 // type already in hand rather than a second pass.
                                 match operandTypes t with
                                 | Some(a, b) when a = b -> idx.SwapSafeOps.Add rk |> ignore
                                 | _ -> ()

                                 if isSeqType t then
                                     idx.Sequences.Add rk |> ignore)
                            | _ -> ()
                        with _ ->
                            ()

                    say
                        $"[fsc-mutato] phase typecheck {sw.ElapsedMilliseconds}ms ({uses.Length} symbol uses, {byFile.Count} files indexed)"
                with ex ->
                    say
                        $"[fsc-mutato] typed tier unavailable after {sw.ElapsedMilliseconds}ms, degrading to untyped collection: {ex.Message}"

            fun (full: string) ->
                match byFile.TryGetValue full with
                | true, i -> i
                | _ -> TypeIndex.Empty

        // Parse + collect per user source, in argv order (ids are order-stable).
        // Reset the module-level sub-phase accumulators: in-process callers (the test harness)
        // invoke Run repeatedly, and left cumulative they would outrun this Run's `phase` clock
        // and drive the parse+lex+emit remainder negative.
        MsWalk <- 0L
        MsScopes <- 0L
        MsCarve <- 0L
        let phase = Diagnostics.Stopwatch.StartNew()
        let mutFiles = ResizeArray<MutFile>()

        let collect (a: string) (full: string) (text: string) (ft: FileText) (unshiftable: (int * int) list) =
            let popts =
                { FSharpParsingOptions.Default with
                    SourceFiles = [| full |]
                    ConditionalDefines = defines
                }

            let parsed =
                checker.ParseFile(full, SourceText.ofString text, popts)
                |> Async.RunSynchronously

            if parsed.ParseHadErrors then
                say $"[fsc-mutato] WARN parse errors, left unmutated: {a}"
            else
                let cands =
                    candidatesInFile
                        ft
                        parsed.ParseTree
                        unshiftable
                        typeMatches
                        (typedIndexFor full)
                        gated
                        say
                        newId
                        defines

                if not (List.isEmpty cands) then
                    mutFiles.Add
                        {
                            OrigArg = a
                            FullPath = full
                            Ft = ft
                            TempPath = mutantPath mutantDir baseDir full
                            Cands = cands
                            FinalFt = ft
                            Spans = ResizeArray()
                        }

        for a in argv do
            if isSourceArg a && a.EndsWith ".fs" then
                let full = Path.GetFullPath a
                // An out-of-scope file still compiles as-is — scope narrows what is MUTATED,
                // never what is built (same contract as the C# side's userSources narrowing).
                if not (isGenerated full) && fileInScope full then
                    let text = File.ReadAllText full
                    let ft = mkFileText text
                    let unshiftable = unshiftableSpans ft defines

                    match lineDirectiveAt ft unshiftable defines with
                    | Some line when not mutateGenerated ->
                        // Named as generated rather than as skipped, because that is the claim:
                        // a line directive is a code generator's signature (see lineDirectiveRx),
                        // and the directive's own line travels with the verdict so a target that
                        // disagrees can be looked at rather than argued about.
                        say
                            $"[fsc-mutato] generated, left unmutated: {a} — line directive at line {line}: {(lineTextAt ft line).Trim()}"
                    | Some line ->
                        say
                            $"[fsc-mutato] WARN mutating a generated file, blame cannot trust its coordinates (MUTATO_FSHARP_MUTATE_GENERATED=1): {a} — line directive at line {line}"

                        collect a full text ft unshiftable
                    | None -> collect a full text ft unshiftable

        say $"[fsc-mutato] phase parse+collect {phase.ElapsedMilliseconds}ms ({mutFiles.Count} files with candidates)"
        let msOther = phase.ElapsedMilliseconds - MsWalk - MsScopes - MsCarve

        say
            $"[fsc-mutato]   collect split: walk {MsWalk}ms · scopes {MsScopes}ms · carve {MsCarve}ms · parse+lex+emit {msOther}ms"

        // ---------- recovery record (#238) ----------
        // Collected is snapshotted HERE, before the first gate: `mf.Cands` is mutable and
        // every recovery path narrows it, so after the fact there is nothing left to count.
        let armCountOf (cands: Cand list) =
            cands |> List.sumBy (fun c -> List.length c.Muts)

        let collectedByFile = Dictionary<string, int>()

        for mf in mutFiles do
            collectedByFile.[mf.OrigArg] <- armCountOf mf.Cands

        let lossesByFile = Dictionary<string, ResizeArray<RecoveryLoss>>()

        /// Records `dropped` arms lost in `file` at one gate. Repeated arm-at-a-time losses of
        /// the same reason MERGE — the backstop drops one arm per diagnostic and a 600-drop
        /// file would otherwise carry 600 rows — keeping the first diagnostic, which is the
        /// one that started the cascade. A revert is never merged: it is a distinct verdict
        /// about the whole file, and its diagnostic is the one nothing could attribute.
        let addLoss (file: string) (reason: string) (dropped: int) (reverted: bool) (diagnostic: string) =
            if dropped > 0 then
                let losses =
                    match lossesByFile.TryGetValue file with
                    | true, l -> l
                    | _ ->
                        let l = ResizeArray<RecoveryLoss>()
                        lossesByFile.[file] <- l
                        l

                match
                    (if reverted then
                         None
                     else
                         losses |> Seq.tryFindIndex (fun l -> l.Reason = reason && not l.Reverted))
                with
                | Some i ->
                    losses.[i] <-
                        { losses.[i] with
                            Dropped = losses.[i].Dropped + dropped
                        }
                | None ->
                    losses.Add
                        {
                            Reason = reason
                            Dropped = dropped
                            Reverted = reverted
                            Diagnostic = diagnostic
                        }

        /// `bailReason` empty means the instrumentation stands; otherwise nothing was
        /// instrumented at all, so every file's Kept is zero whatever its candidates survived.
        let writeRecovery (bailReason: string) =
            if catalogPath <> "" then
                let files =
                    [|
                        for mf in mutFiles ->
                            let collected =
                                match collectedByFile.TryGetValue mf.OrigArg with
                                | true, n -> n
                                | _ -> 0

                            {
                                File = mf.FullPath
                                Collected = collected
                                Kept = if bailReason <> "" then 0 else armCountOf mf.Cands
                                Losses =
                                    match lossesByFile.TryGetValue mf.OrigArg with
                                    | true, l -> l.ToArray()
                                    | _ -> [||]
                            }
                    |]

                let record =
                    {
                        Outcome = if bailReason = "" then "ok" else "bail"
                        Reason = bailReason
                        Collected = files |> Array.sumBy (fun f -> f.Collected)
                        Kept = files |> Array.sumBy (fun f -> f.Kept)
                        Files = files
                    }

                File.WriteAllText(
                    catalogPath + ".recovery",
                    JsonSerializer.Serialize(record, JsonSerializerOptions(WriteIndented = true))
                )

        let writeCatalog () =
            if catalogPath <> "" then
                let rows =
                    [|
                        for mf in mutFiles do
                            for c in mf.Cands do
                                for m in c.Muts ->
                                    {
                                        Id = m.Id
                                        DeclaringType = c.DeclaringType
                                        MethodName = c.MethodName
                                        Category = c.Category
                                        Symbol = $"{m.Display}  ->  {m.NewOp}"
                                        Replacement = replacementText mf.Ft c m
                                        File = mf.FullPath
                                        StartLine = c.Line
                                        StartColumn = c.Col + 1
                                        EndLine = c.EndLine
                                        EndColumn = c.EndCol + 1
                                        LineText = lineTextAt mf.Ft c.Line
                                        Data = false
                                        Member = c.Member
                                    }
                    |]

                File.WriteAllText(
                    catalogPath,
                    JsonSerializer.Serialize(rows, JsonSerializerOptions(WriteIndented = true))
                )

        if mutFiles.Count = 0 then
            say $"[fsc-mutato] {outFileName}: no candidates, pass-through"
            writeCatalog () // an empty catalog is a legitimate outcome, not a missing one
            writeRecovery ""
            argv
        else

            let renderCands (mf: MutFile) (cands: Cand list) =
                render mf.Ft 0 mf.Ft.Text.Length (nest (cands |> List.sortBy (fun c -> c.Start, -c.End))) None 0

            let splice (mf: MutFile) =
                let text, spans = renderCands mf mf.Cands
                mf.FinalFt <- mkFileText text
                mf.Spans <- spans
                File.WriteAllText(mf.TempPath, text)

            for mf in mutFiles do
                splice mf

            // Parse gate: an offside-breaking splice is a parse error — catch it with a cheap
            // FCS re-parse of the mutated text instead of burning a full fsc probe on it.
            //
            // The gate NARROWS rather than discards (#236). A parse is an in-process `ParseFile`
            // against the backstop's whole out-of-process `fsc`, and only a file that already
            // failed pays anything — so the gate can afford to ASK the parser which arms are
            // guilty instead of guessing. Both of the fixed steps it replaces were guesses, and
            // both were measured wrong on Fantomas.Core: "drop every multi-line candidate" cost
            // `Context.fs` 34 mutants of which none was ever implicated (#229 later proved the
            // culprit was a single dangling `else`), and "drop the file" cost `CodePrinter.fs`
            // ~615 (#192).
            //
            // The multi-line cut survives as the bisect's FIRST PIVOT rather than as a verdict:
            // a re-indented copy is the layout-risky tier, so it is a good prior and a bad
            // answer. The corpus's one live instance says exactly that — the guilty arm on
            // `CodePrinter.fs` IS multi-line, and the old cut still paid 24 innocent arms to
            // catch it. And the prior is only a prior: the offside rule has a second way in that
            // has nothing to do with the re-indent, since ANY splice widens the line it sits on,
            // and a construct continuing below a line that just grew is offside of it.
            //
            // When neither side is clean alone the bisect recurses into BOTH. Independent
            // culprits are the normal case rather than a pathology — a widened line commonly
            // carries a multi-line site AND a single-line one, which is `TwoCulprits` in
            // `tests/FscRewriter.Tests/ParseGateTests.cs`.
            //
            // The unit is the ARM, not the site, matching the backstop's. Layout guilt is usually
            // site-wide — a site's `if` wrapper is nearly as wide with one arm as with three — so
            // this rarely splits a site; it costs one extra level of depth to never be coarser
            // than the gate it replaces.
            let droppedByGate = HashSet<int>()

            for mf in mutFiles do
                // The first parse diagnostic travels with every verdict the gate reaches: "dropped
                // N" on its own says nothing about which splice shape caused it, and that is
                // exactly how #229's residual on `CodePrinter.fs` stayed invisible for two tickets
                // behind the dangling-`else` revert sitting in front of it.
                let parseErrOf (text: string) =
                    let popts =
                        { FSharpParsingOptions.Default with
                            SourceFiles = [| mf.TempPath |]
                            ConditionalDefines = defines
                        }

                    let r =
                        checker.ParseFile(mf.TempPath, SourceText.ofString text, popts)
                        |> Async.RunSynchronously

                    if r.ParseHadErrors then
                        r.Diagnostics
                        |> Array.tryHead
                        |> Option.map (fun d -> $"({d.StartLine},{d.StartColumn}) {d.Message}")
                        |> Option.orElse (Some "unspecified parse error")
                    else
                        None

                match parseErrOf mf.FinalFt.Text with
                | None -> ()
                | Some first ->
                    let sw = Diagnostics.Stopwatch.StartNew()
                    let allCands = mf.Cands

                    let candsFor (live: HashSet<int>) =
                        allCands
                        |> List.map (fun c ->
                            { c with
                                Muts = c.Muts |> List.filter (fun m -> live.Contains m.Id)
                            })
                        |> List.filter (fun c -> not (List.isEmpty c.Muts))

                    // Arms in source order with a site's arms adjacent, so a bisect that halves the
                    // list splits between sites far more often than through one.
                    let armsWhere pred =
                        [
                            for c in allCands do
                                if pred c then
                                    yield! (c.Muts |> List.map (fun m -> m.Id))
                        ]

                    let multiArms = armsWhere (fun c -> c.MultiLine)
                    let singleArms = armsWhere (fun c -> not c.MultiLine)
                    let armCount = List.length multiArms + List.length singleArms

                    // A single-culprit narrowing costs ~2·log2(n) passes, so this affords roughly
                    // sixteen independent culprits before it gives up — an order of magnitude
                    // looser than the backstop's, which is the whole point of doing this at the
                    // cheap gate. Exhaustion drops the block still under suspicion rather than the
                    // file (#204).
                    let budget = 32 * (1 + Log2Ceil armCount)

                    let guilty, passes, exhausted =
                        Bisect
                            budget
                            (fun live -> (parseErrOf (fst (renderCands mf (candsFor (HashSet<int> live))))).IsNone)
                            [ multiArms; singleArms ]

                    let guiltySet = HashSet<int> guilty

                    mf.Cands <-
                        candsFor (
                            HashSet<int>(Seq.filter (guiltySet.Contains >> not) (Seq.append multiArms singleArms))
                        )

                    splice mf

                    // Every arm the narrowing kept was kept because a parse said so, so this can
                    // only fire on non-determinism — but a gate that forwards an unparseable file
                    // hands the backstop an error it cannot attribute, which is the expensive
                    // failure this whole ticket exists to stop. One parse to make the invariant an
                    // assertion rather than an argument.
                    match
                        (if List.isEmpty mf.Cands then
                             None
                         else
                             parseErrOf mf.FinalFt.Text)
                    with
                    | Some err ->
                        for c in allCands do
                            for m in c.Muts do
                                droppedByGate.Add m.Id |> ignore

                        mf.Cands <- []
                        File.Delete mf.TempPath
                        addLoss mf.OrigArg "parse-gate" armCount true err

                        say
                            $"[fsc-mutato] parse gate reverted whole file {mf.OrigArg} — narrowing left a parse error ({err})"
                    | None ->
                        for id in guilty do
                            droppedByGate.Add id |> ignore
                        // Exhaustion is its own reason because it weakens the whole batch's claim:
                        // a narrowing that ran out of passes gave up with arms still merely under
                        // SUSPICION, and nothing downstream can tell those from the ones a parse
                        // actually implicated. Reported under the weaker reason, not the stronger.
                        addLoss
                            mf.OrigArg
                            (if exhausted then "budget-exhausted" else "parse-gate")
                            (List.length guilty)
                            (List.isEmpty mf.Cands)
                            first

                        if exhausted then
                            say
                                $"[fsc-mutato] parse gate: pass budget {budget} exhausted in {mf.OrigArg} — arms still under suspicion dropped unresolved"

                        if List.isEmpty mf.Cands then
                            File.Delete mf.TempPath

                            say
                                $"[fsc-mutato] parse gate reverted whole file {mf.OrigArg} — all {armCount} arm(s) implicated in {passes} pass(es), {sw.ElapsedMilliseconds}ms ({first})"
                        else
                            say
                                $"[fsc-mutato] parse gate dropped {List.length guilty} of {armCount} mutant(s) in {mf.OrigArg} — {passes} pass(es), {sw.ElapsedMilliseconds}ms ({first})"
                            // Parity with `backstop dropped mutant N (…)`: a narrowed gate has an
                            // answer to WHICH arm, so it says so. Only when the file survives —
                            // the arms of a wholesale revert are not individually implicated, and
                            // naming 492 of them would bury the verdict that matters.
                            for c in allCands do
                                let tier = if c.MultiLine then "multi-line" else "single-line"

                                for m in c.Muts do
                                    if guiltySet.Contains m.Id then
                                        say
                                            $"[fsc-mutato] parse gate dropped mutant {m.Id} at {mf.OrigArg}({c.Line},{c.Col + 1}) `{m.Display}  ->  {m.NewOp}` ({tier})"

            // fsc pairs a signature file with its implementation by DIRECTORY + BASENAME, not by
            // argv adjacency. So a relocated `X.fs` whose `X.fsi` stayed behind is an orphan pair:
            // FS0240 on the signature file, which holds no mutants, which the backstop cannot
            // attribute and answers by bailing the WHOLE project to pass-through — zero mutants,
            // silently, on any project with signature files (#210). Signature files are never
            // mutated; they are mirrored verbatim so the pair travels together.
            let mirroredSigFor (a: string) =
                if not (a.EndsWith(".fsi", StringComparison.OrdinalIgnoreCase)) then
                    None
                else
                    let fullSig = Path.GetFullPath a
                    let fullImpl = Path.ChangeExtension(fullSig, ".fs")

                    mutFiles
                    |> Seq.tryFind (fun m ->
                        not (List.isEmpty m.Cands)
                        && String.Equals(m.FullPath, fullImpl, StringComparison.OrdinalIgnoreCase))
                    |> Option.map (fun _ ->
                        let dst = mutantPath mutantDir baseDir fullSig
                        File.Copy(fullSig, dst, true)
                        dst)

            // The runtime module precedes the first source; schemata everywhere may trip
            // style warnings (FS0058 …) that strict projects elevate — demote, like the
            // /warn:0 + /warnaserror- pair on the C# side.
            let buildArgv () =
                let items = ResizeArray<string>()
                let mutable injected = false

                for a in argv do
                    if isSourceArg a && not injected then
                        items.Add runtimePath
                        injected <- true

                    match mutFiles |> Seq.tryFind (fun m -> m.OrigArg = a && not (List.isEmpty m.Cands)) with
                    | Some m -> items.Add m.TempPath
                    | None ->
                        match (if isSourceArg a then mirroredSigFor a else None) with
                        | Some mirrored -> items.Add mirrored
                        | None -> items.Add a

                items.Add "--warn:0"
                items.Add "--warnaserror-"
                items.ToArray()

            // Backstop: compile with the real fsc to a probe output; blame each error on the
            // innermost recorded span containing it; drop and re-splice until clean. Fails
            // OPEN (pass-through, no catalog) on anything unattributable — an unexplained
            // compile problem must never brick the user's build.
            //
            // Its two maximal moves — revert the file, bail the project — are what #237 replaced,
            // and they stay HERE, unchanged, as the floor beneath the recovery. The recovery lives
            // in the front-run below, one layer earlier and out of process, for a reason that is
            // not convenience: a narrowing pass there is a re-check on a warm checker against a
            // whole `fsc` compile here, ~45x cheaper on the one target that needed it, and FCS
            // blames where fsc blames on 41 of 41 errors (#185). Putting a bisect here as well
            // would re-buy the same answer at 45x the price, and it could only ever run in the
            // case where FCS has ALREADY been shown not to be able to answer — a project it cannot
            // check, or a front-run switched off. Those are exactly the cases that want a floor
            // rather than a mechanism.
            let total = nextId
            let dropped = HashSet<int>(droppedByGate)

            // ---------- the in-process blame front-run (M6d, #240) + the recovery (#237) ----------
            // Ask FCS which arms do not type-check BEFORE spending an out-of-process `fsc` probe
            // on the question — every attributable arm dropped in-process — then hand the survivors
            // to the real probe as the final gate. The probe is never removed: FCS is not a
            // substitute for the compiler that will actually build this project (#210 — `fsc`
            // reports FS0240s FCS does not), and the principle at the top of this file is
            // unchanged. What moves is only WHO answers first.
            //
            // **It CONVERGES rather than checking once, and that turned out to be the whole
            // recovery.** #240 shipped a single check that stood down all-or-nothing the moment it
            // met a diagnostic it could not pin on a live arm — and because it stood down at the
            // FIRST such diagnostic, it also abandoned every attributable drop still unread behind
            // it. On Fantomas.Core that one line cost 1,190 mutants: the error it gave up on
            // (`ASTTransformer.fs(679,174)`, an `FS0193` no span covers) is a CONSEQUENCE of arms
            // twelve diagnostics further down the same list, and once those are dropped and the
            // project re-checked it is not there. Attribution now runs to exhaustion first and the
            // loop re-asks; an unattributable residual is only worth a verdict once a whole round
            // has failed to attribute anything. `--baseline-only`, same tree, same target:
            //
            //   | Fantomas.Core | collected | dropped | kept  | whole-file reverts | instrumented |
            //   | one check     |     2,076 |   1,203 |   873 |                  3 |       32.7s  |
            //   | converged     |     2,076 |      13 | 2,063 |             **0**  |       29.8s  |
            //
            // The bisect below fires on neither of that target's diagnostics, because there is no
            // unattributable residual left to bisect. It fires on Giraffe with row 13 emitting
            // blind, where it is worth +76 mutants and three probe passes (see #237).
            //
            // **With the typed tier on, this is a wall WIN on a target whose errors attribute**:
            // the tier has already paid the process warm-up on the pristine snapshot (see the
            // shared checker above), so the front-run's check pays only the re-check of the
            // files whose text changed, and it costs less than the probe pass it removes.
            // `--baseline-only`, one tree, catalogs byte-identical in every arrangement:
            //
            //   | tier ON       | probe passes | in process                    | Δ wall (fron)  |
            //   | Giraffe       |   2  ->  ONE | 1,018-1,170ms (1 check)       | -0.3s - -0.6s  |
            //   | Fantomas.Core |   2  ->    2 | ~2,550ms (1 check, handover)  |         +2.2s  |
            //
            // Untyped (the default) the check is COLD — ~2.7s on Giraffe against the ~1.7s probe
            // it removes, so the front-run is still a bounded wall loss (+1.5s) there. The cold
            // cost is process warm-up, not checking: the same check is 846ms on a FRESH checker
            // in a warm process, and R2R-publishing the wrapper recovers only ~0.3s of it
            // because the type-checker's struct-generic instantiations JIT regardless. What
            // sharing cannot shrink is the re-check itself: a mutated snapshot touches MOST
            // files (20 of 24 on Giraffe, 16 of 27 on Fantomas.Core, the earliest early in
            // compile order), and F# checks in dependency order, so "incremental" still
            // re-checks nearly the whole project — Fantomas.Core's residual loss is that plus
            // all-or-nothing: its handover discards the check it paid for.
            //
            // #237 has since landed on top of this and settled the "if #237 is abandoned this
            // comes out with it" condition the other way: the convergence and the bisect both
            // live in this loop, so the front-run is now load-bearing for the recovery rather
            // than machinery waiting for a consumer. The untyped wall loss it was carrying
            // (+1.5s on Giraffe) is paid back on any target that used to revert a file — 32.7s
            // to 29.8s on Fantomas.Core, because a run that no longer reverts also no longer
            // needs the probe passes that followed each revert.
            //
            // Its cold-check bound still stands and still bounds the bisect: on a target
            // converging in <= 2 probe passes the front-run can save at most one probe (~1.3-1.7s)
            // against a >= 2.4s irreducible cold check. What changed is that a bisect pass is a
            // RE-check on a warm checker (measured 35ms on a snippet, ~105ms per pass on
            // Giraffe's `EndpointRouting.fs`), so break-even needs >= 2 saved passes and a
            // narrowing that saves three clears it.
            //
            // Serving mutated text by version (see mkSnapshot above) also means the front-run
            // reads the ORIGINAL paths, so signature files sit beside their implementations and
            // the relocation that caused #210 is not in this loop at all. Whatever asserts on
            // this path must assert the error count, never that the outcome looks reasonable.
            //
            // **All-or-nothing, and that is the version-skew answer.** The front-run only ever
            // REMOVES arms, so it can never ship a wrong mutant — the emitted set still faces the
            // real `fsc`. Its bounded hazard is the other direction: a skewed FCS that wrongly
            // rejects an arm costs a mutant, silently. So when it runs out of answers it DISCARDS
            // every drop it made and hands the untouched candidate set to today's probe loop, and
            // under skew the behaviour is therefore exactly today's, not a quieter corpus.
            //
            // #237 moved WHERE that guarantee is tested without weakening it. The skew signature is
            // a pin that cannot check this project at all, which comes back as diagnostics
            // everywhere at once (docs/FSHARP-TYPED-TIER-COST.md §2: an unsupported langversion is
            // diagnostics, not a throw) — INCLUDING with nothing spliced. So the bisect's
            // project-scope precondition is that the PRISTINE project checks clean, and skew fails
            // it before a single arm is convicted. That is a better test than "the first diagnostic
            // I cannot pin", which is a property of one check's diagnostic ORDER rather than of the
            // compiler's health.
            //
            // The expensive verdicts stay with the real compiler for the same reason: a whole-file
            // revert and a project bail are FCS's to suggest and `fsc`'s to make.
            let frontRunEnabled =
                not noBackstop
                && Environment.GetEnvironmentVariable "MUTATO_FSHARP_NO_FRONTRUN" <> "1"
            // The recovery bisect's escape hatch (#237) — the same shape and the same reason as
            // `MUTATO_FSHARP_NO_FRONTRUN` and #244's `MUTATO_FSHARP_MUTATE_GENERATED`. Set it and
            // the front-run reverts to #240's all-or-nothing handover: the A/B that prices the
            // bisect on a real target, and the way the fail-open branches underneath it — a project
            // that will not check clean at all, an error nothing can attribute — stay reachable from
            // a fixture whether or not today's engine can still get to them.
            let bisectEnabled =
                Environment.GetEnvironmentVariable "MUTATO_FSHARP_NO_BISECT" <> "1"
            // Set when a whole-project check refuses to answer inside its bound (#285). It is not a
            // verdict about any arm — nothing an expired check saw is kept — but it IS evidence
            // about the PROJECT, and #287's narrowing is the one consumer that may act on it: this
            // is the target where a spliced compile is pathological, so the out-of-process passes
            // that follow are priced against a measured reference rather than against the switch's
            // 15-minute ceiling.
            let mutable frontRunBoundExpired = false
            // #285's bound, and its A/B: `MUTATO_FSHARP_CHECK_BOUND_MS=0` restores the unbounded
            // check this file shipped until 2026-08-10 (the way the old cliff stays reachable from
            // a fixture), and any other value forces the first bound — which is what makes the
            // timeout branch testable in milliseconds instead of in minutes.
            let checkBoundOverride =
                match Int32.TryParse(Environment.GetEnvironmentVariable "MUTATO_FSHARP_CHECK_BOUND_MS") with
                | true, n when n >= 0 -> Some n
                | _ -> None

            /// A whole front-run pass, callable more than once. #287 is why it is a function: when
            /// the splice narrowing reverts a pathological file, the check that could not answer
            /// with that file in it can answer without it — and a front-run that stood down
            /// discarded every drop it had made, so the alternative is leaving the backstop to
            /// blame the whole project alone. That costs REVERTS: measured on FSharp.Stats, running
            /// this once (stand-down) against running it again after the narrowing is 5,972 mutants
            /// with six whole-file reverts against 6,494 with none. Same lesson as
            /// [#237](https://github.com/StuDevLabs/mutato/issues/237) — the collateral of a
            /// maximal move is worth more than the move saves.
            let runFrontRun () =
                let sw = Diagnostics.Stopwatch.StartNew()
                // Restored verbatim if the front-run cannot finish the job. `Cand` is immutable, so
                // holding the list is holding the state — and holding it is also what makes every
                // pass below a QUESTION rather than a decision: `mf.Cands`, `mf.FinalFt` and the
                // files on disk are untouched until the answer is in. The old loop mutated as it
                // went, which is affordable for one check and not for a bisect.
                let before = [| for mf in mutFiles -> mf.Cands |]
                let idxByPath = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

                for i in 0 .. mutFiles.Count - 1 do
                    idxByPath.[mutFiles.[i].FullPath] <- i
                // Arms in source order with a site's arms adjacent, so halving the list splits
                // between sites far more often than through one.
                let armsInFile =
                    [|
                        for cands in before ->
                            [
                                for c in cands do
                                    for m in c.Muts -> m.Id
                            ]
                    |]

                let allArms = List.concat (List.ofArray armsInFile)
                let fileOfArm = Dictionary<int, int>()

                for i in 0 .. armsInFile.Length - 1 do
                    for id in armsInFile.[i] do
                        fileOfArm.[id] <- i

                let live = HashSet<int> allArms
                // (arm, file, diagnostic, recovery reason) — committed only if the run finishes.
                let pending = ResizeArray<int * string * string * string>()
                let mutable checks = 0
                let mutable lastErrors = 0
                let mutable handover = ""
                let mutable bisects = 0
                // ONE budget for the whole phase, attribution rounds and bisect passes alike (#204),
                // replacing #240's single check. #204 sized it at `4 · ceil(log2 n)` against the
                // out-of-process probe; this loop's pass is an in-process re-check, measured 16-52×
                // cheaper on the one target that needs it, so the multiplier doubles. Exhaustion is
                // not a cliff: the bisect returns the block still under suspicion as guilty, the loop
                // re-checks, and a set that comes back clean still ships.
                let budget = 8 * (1 + Log2Ceil(List.length allArms))
                // #285: the wall bound on ONE whole-project check — a WATCHDOG, not a screen, and
                // the difference is the whole argument for it. Expiry never convicts an arm: it
                // stands the phase down to the probe with every drop discarded, which is the
                // handover this loop already takes when it runs out of answers. So the bound
                // cannot change which mutants exist, on any machine, at any value — which is how
                // it clears #241's standing objection to budgets (a budget makes the mutant set a
                // function of machine speed; a stand-down cannot).
                //
                // 120s because the largest whole-project check in the corpus is Fantomas.FCS at
                // ~10s and FSharp.Stats' healthy SPLICED check is ~5s, so it is >= 12x the worst
                // target we hold — while the pathological file below exceeded 8,340s before it was
                // killed, >= 1,600x. Three orders of magnitude separate the two bands, so no value
                // between 30s and an hour would decide anything differently.
                let mutable timedOut = false
                let checkBoundMs = defaultArg checkBoundOverride 120_000

                try
                    let candsFor (liveSet: HashSet<int>) (i: int) =
                        before.[i]
                        |> List.map (fun c ->
                            { c with
                                Muts = c.Muts |> List.filter (fun m -> liveSet.Contains m.Id)
                            })
                        |> List.filter (fun c -> not (List.isEmpty c.Muts))

                    /// One whole-project check of the mutated sources with exactly `liveSet` spliced:
                    /// the errors, plus the per-file text and spans the blame loop measures offsets
                    /// against. The snapshot serves mutated text BY VERSION at the ORIGINAL paths, so
                    /// signature files sit beside their implementations and the relocation that
                    /// caused #210 is not in this loop at all.
                    ///
                    /// `None` is the check refusing to answer inside its bound (#285), and the
                    /// phase is over the moment it happens: the cancellation returns control to US
                    /// without stopping the WORK. Measured — two minutes after the token fired, one
                    /// thread was still 98.9% busy inside `ConstraintSolver.AddMemberConstraint`,
                    /// and a log2-deep narrowing (which needs one timed-out check per level) left
                    /// five such threads and 3.2 GB behind it, degrading the very checks the bound
                    /// is judged against until nothing converged. An in-process check is bounded
                    /// but NOT abandonable, so it may be bounded once and then must be left alone.
                    let checkLive (liveSet: HashSet<int>) =
                        checks <- checks + 1
                        let state = Dictionary<int, FileText * ResizeArray<Span>>()
                        let texts = Dictionary<int, string>()

                        for i in 0 .. mutFiles.Count - 1 do
                            let cands = candsFor liveSet i

                            if not (List.isEmpty cands) then
                                let text, spans = renderCands mutFiles.[i] cands
                                texts.[i] <- text
                                state.[i] <- (mkFileText text, spans)

                        let snap =
                            mkSnapshot (fun full ->
                                match idxByPath.TryGetValue full with
                                | true, i ->
                                    (match texts.TryGetValue i with
                                     | true, t -> Some t
                                     | _ -> None)
                                | _ -> None)

                        let csw = Diagnostics.Stopwatch.StartNew()
                        use cts = new Threading.CancellationTokenSource()

                        if checkBoundMs > 0 then
                            cts.CancelAfter checkBoundMs

                        match
                            (try
                                Some(
                                    Async.RunSynchronously(
                                        tcChecker.Value.ParseAndCheckProject snap,
                                        cancellationToken = cts.Token
                                    )
                                )
                             with :? OperationCanceledException ->
                                 None)
                        with
                        | None ->
                            timedOut <- true
                            frontRunBoundExpired <- true

                            say
                                $"[fsc-mutato] blame front-run: the whole-project check of {liveSet.Count} live arm(s) did not answer in {csw.ElapsedMilliseconds}ms (bound {checkBoundMs}ms) — standing down to the fsc probe (MUTATO_FSHARP_CHECK_BOUND_MS=0 restores the unbounded check)"

                            None
                        | Some res ->
                            let errors =
                                res.Diagnostics
                                |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)

                            Some(errors, state)
                    // A check that did not answer is not evidence of anything, so it must never
                    // read as one: `false` here would convict whichever half the bisect had in
                    // hand. `timedOut` is what the caller acts on, and it ends the phase.
                    //
                    // Once one check has timed out the phase is already standing down, so short of
                    // that the bisect must not run another: `checkLive`'s cancellation stops the
                    // caller, not the solver, so every further timed-out check leaves an abandoned
                    // FCS solver behind (the log2-deep, multi-solver leak that comment describes).
                    // Returning `false` immediately is sound because the downstream `timedOut`
                    // guards discard whatever verdict the bisect then reaches.
                    let isCleanSet (l: int list) =
                        if timedOut then
                            false
                        else
                            match checkLive (HashSet<int> l) with
                            | Some(errs, _) -> Array.isEmpty errs
                            | None -> false

                    // Converge-until-clean, not one check (#240). The final probe is still the
                    // confirmation, but a bisect needs the loop for two reasons the single check did
                    // not have: a narrowing is only sound if its own answer is re-measured, and a
                    // layer of errors UNMASKED by this round's drops is exactly what the next round
                    // re-attributes for free. Attribution runs to exhaustion FIRST — an error nothing
                    // can pin is often a consequence of one that can — and only a residual that
                    // survives a round with no attributable drop left in it is worth a bisect.
                    let mutable settled = false
                    let mutable spent = false
                    let mutable rounds = 0

                    while not settled && handover = "" do
                        rounds <- rounds + 1
                        // The budget bounds NARROWING; it deliberately does not bound the check that
                        // confirms an answer, or an exhausted bisect could never ship the block it
                        // just decided and the exhaustion exit would be the cliff it exists to
                        // replace. What this guards is the other runaway — an attribution round that
                        // keeps finding one more masked layer — and a round drops at least one arm,
                        // so the same number bounds both loops at the same order.
                        if rounds > budget then
                            handover <- $"{rounds} attribution rounds without the project coming back clean"
                        else

                            let answered = checkLive live
                            // Stand down, do not narrow. See `checkLive`: the cancellation stops the
                            // caller, not the solver, so every further timed-out check is a core and a
                            // heap this process never gets back.
                            if answered.IsNone then
                                handover <-
                                    $"the whole-project check did not answer within its {checkBoundMs}ms bound, with {live.Count} live arm(s)"
                            else

                                let errors, state = answered.Value
                                lastErrors <- errors.Length

                                if errors.Length = 0 then
                                    settled <- true
                                else
                                    let mutable changed = false
                                    let mutable stuck: (int option * string) option = None

                                    for d in errors do
                                        // Rendered the way the probe's own blame line reads, so a loss
                                        // recorded here and one recorded by the probe are comparable in the
                                        // sidecar. The path is the ORIGINAL file rather than the relocated
                                        // copy, which is what this loop actually checked.
                                        let raw =
                                            $"{d.FileName}({d.StartLine},{d.StartColumn + 1}): error FS{d.ErrorNumber:D4}: {d.Message}"

                                        let full =
                                            try
                                                Path.GetFullPath d.FileName
                                            with _ ->
                                                d.FileName

                                        let fi =
                                            match idxByPath.TryGetValue full with
                                            | true, i -> Some i
                                            | _ -> None
                                        // No "already reverted" skip for a file whose arms have all gone. A
                                        // file emptied by an earlier diagnostic simply has no spans in
                                        // `state`, so a later diagnostic landing in it reads as unattributable
                                        // — which is what it is, and what the version-skew guarantee needs it
                                        // to be. (PR #271: the skip made blame ORDER-DEPENDENT, and the probe
                                        // loop's identical-looking one is safe only because it re-compiles.)
                                        let containing =
                                            match
                                                fi
                                                |> Option.bind (fun i ->
                                                    match state.TryGetValue i with
                                                    | true, v -> Some v
                                                    | _ -> None)
                                            with
                                            | Some(ft, spans) ->
                                                // FCS columns are 0-based, so unlike the probe's parse of
                                                // fsc's TEXT output there is nothing to subtract.
                                                let off = offsetAt ft d.StartLine d.StartColumn

                                                spans
                                                |> Seq.filter (fun s -> off >= s.Start && off < s.End)
                                                |> Seq.sortBy (fun s -> (not s.Mutated), s.End - s.Start)
                                                |> Seq.toList
                                            | None -> []

                                        match containing |> List.tryFind (fun s -> live.Contains s.Id) with
                                        | Some s ->
                                            changed <- true
                                            live.Remove s.Id |> ignore
                                            pending.Add(s.Id, mutFiles.[fi.Value].OrigArg, raw, "backstop")
                                        | None when not (List.isEmpty containing) ->
                                            // Every span here belongs to an arm already dropped this round
                                            // (one bad arm, several diagnostics) — the re-check settles it.
                                            ()
                                        | None ->
                                            if stuck.IsNone then
                                                stuck <- Some(fi, raw)

                                    match (if changed then None else stuck) with
                                    | None when not changed -> handover <- "no arm to blame and no progress"
                                    | None -> () // attribution made progress; re-check
                                    | Some(fi, raw) ->
                                        let unattributable =
                                            match fi with
                                            | Some i -> $"unattributable in {mutFiles.[i].OrigArg} — {raw}"
                                            | None -> $"outside the mutated files — {raw}"

                                        if not bisectEnabled || spent then
                                            handover <- unattributable
                                        else

                                            // Scope, in the order #204 decided, and each scope's precondition is
                                            // a question rather than an assumption:
                                            //
                                            //   * FILE — the blamed file's live arms, judged against every other
                                            //     file's. Entered only when removing them makes the project clean,
                                            //     which is what proves the culprit is in there.
                                            //   * PROJECT — every live arm, with the blamed file's as the first
                                            //     pivot group. This is the scope that replaces the pass-through
                                            //     bail, and it is also where an error blamed in a file with NO
                                            //     mutants lands (T2a's row-14 FS0193 in `Core.fs`).
                                            //
                                            // The project scope's precondition is the PRISTINE project checking
                                            // clean, and that doubles as the version-skew guard: a pinned FCS that
                                            // cannot check this project at all reports diagnostics everywhere at
                                            // once, including with nothing spliced, so it fails this test and the
                                            // answer is #240's all-or-nothing handover — today's behaviour exactly,
                                            // rather than a bisect that would implicate every arm in the project.
                                            let bsw = Diagnostics.Stopwatch.StartNew()
                                            let liveList = allArms |> List.filter live.Contains

                                            let mine =
                                                match fi with
                                                | Some i -> armsInFile.[i] |> List.filter live.Contains
                                                | None -> []

                                            let mineSet = HashSet<int> mine
                                            let rest = liveList |> List.filter (mineSet.Contains >> not)

                                            let plan =
                                                if not (List.isEmpty mine) && isCleanSet rest then
                                                    Some($"file {mutFiles.[fi.Value].OrigArg}", rest, [ mine ])
                                                elif isCleanSet [] then
                                                    Some("project", [], [ mine; rest ])
                                                else
                                                    None

                                            match (if timedOut then None else plan) with
                                            | None when timedOut ->
                                                // A bound that expired while the bisect was measuring a
                                                // precondition: the same stand-down, for the same reason, and
                                                // before any arm has been convicted on a non-answer.
                                                handover <-
                                                    $"a whole-project check did not answer within its {checkBoundMs}ms bound while narrowing — {raw}"
                                            | None -> handover <- $"the pristine project does not check clean — {raw}"
                                            | Some(scope, keepOutside, groups) ->
                                                bisects <- bisects + 1

                                                let guilty, passes, exhausted =
                                                    Bisect
                                                        (max 0 (budget - checks))
                                                        (fun l -> isCleanSet (keepOutside @ l))
                                                        groups

                                                if exhausted then
                                                    spent <- true

                                                if timedOut then
                                                    // Any verdict this bisect reached rests on at least one
                                                    // non-answer read as "not clean", so none of it stands.
                                                    handover <-
                                                        $"a whole-project check did not answer within its {checkBoundMs}ms bound during the {scope} bisect — {raw}"
                                                elif List.isEmpty guilty then
                                                    handover <- $"the {scope} bisect implicated no arm — {raw}"
                                                else
                                                    let reason = if exhausted then "budget-exhausted" else "backstop"

                                                    for id in guilty do
                                                        live.Remove id |> ignore
                                                        pending.Add(id, mutFiles.[fileOfArm.[id]].OrigArg, raw, reason)

                                                    let suspects = groups |> List.sumBy List.length

                                                    say
                                                        $"[fsc-mutato] blame front-run bisect ({scope}): {List.length guilty} of {suspects} live arm(s) implicated in {passes} pass(es), {bsw.ElapsedMilliseconds}ms ({raw})"

                                                    if exhausted then
                                                        say
                                                            $"[fsc-mutato] blame front-run: pass budget {budget} exhausted — the block still under suspicion is dropped unresolved, and nothing further is bisected"
                with ex ->
                    handover <- $"FCS failed: {ex.Message}"

                if handover = "" then
                    for i in 0 .. mutFiles.Count - 1 do
                        mutFiles.[i].Cands <-
                            before.[i]
                            |> List.map (fun c ->
                                { c with
                                    Muts = c.Muts |> List.filter (fun m -> live.Contains m.Id)
                                })
                            |> List.filter (fun c -> not (List.isEmpty c.Muts))

                    for mf in mutFiles do
                        if List.isEmpty mf.Cands then
                            File.Delete mf.TempPath |> ignore
                        else
                            splice mf

                    for (id, origArg, raw, reason) in pending do
                        dropped.Add id |> ignore
                        addLoss origArg reason 1 false raw
                        say $"[fsc-mutato] blame front-run dropped mutant {id} ({raw})"

                    let bisected = if bisects = 0 then "" else $", {bisects} bisect(s)"

                    say
                        $"[fsc-mutato] phase blame front-run {sw.ElapsedMilliseconds}ms ({checks} check(s){bisected}, {pending.Count} arm(s) dropped, probe confirms)"
                else
                    // Every drop goes back: a front-run that could not finish has no standing to
                    // keep the half of the answer it liked.
                    for i in 0 .. mutFiles.Count - 1 do
                        mutFiles.[i].Cands <- before.[i]

                    for mf in mutFiles do
                        splice mf

                    say
                        $"[fsc-mutato] blame front-run handed over to the fsc probe after {sw.ElapsedMilliseconds}ms ({checks} check(s), {lastErrors} error(s), {pending.Count} in-process drop(s) discarded): {handover}"

            if frontRunEnabled then
                runFrontRun ()

            // ---------- the splice narrowing (#287) ----------
            //
            // #285 bounded the probe and bailed the run when the bound fired, on the reading that
            // "a compile that will not finish is not a diagnostic, so there is nothing to blame and
            // nothing to narrow". The first half stands and the second does not. There is nothing
            // to BLAME — no arm is named, and none can be — but a non-answer is still a
            // measurement, and it is the ONE kind of measurement this engine can repeat safely: an
            // out-of-process compile is killable, so its bound really does reclaim the work, where
            // the in-process check's cancellation stops the caller and leaves the solver running
            // (#285's finding, and the reason none of this happens in-process).
            //
            // WHY FILES, NOT ARMS. On the target that produced this — FSharp.Stats — no arm is
            // wrong. The parse gate drops 2 of 1,476 in the guilty file and the other 6,523
            // candidates in the library compile in 87s. What is wrong is how much TEXT one file
            // renders: `Fitting/NonLinearRegression.fs` carries 1,442 sites in 1,270 lines, nested
            // up to 12 deep, and the Sel-chain copies a site's whole slice per arm — so nested
            // sites MULTIPLY, and 74 KB of source renders as 6.5 MB. That is 88x, against the
            // library's median of 2.0x and a next-worst file of 293 KB. The compiler's
            // trait-constraint solver then rescans an unsolved set that grew with the copies.
            // Reverting the file is the smallest move available, and it is what the file-granular
            // bisect converges on.
            //
            // THE SPLICED SIZE IS THE PRIOR, AND ONLY THE PRIOR. `Bisect` judges by measurement and
            // a prior costs depth, never accuracy (#204), so ordering the files by rendered size
            // buys the two-pass case — the one fat file, then everything else — without the size
            // ever being allowed to convict anything. That distinction is the whole reason this is
            // a narrowing and not the collection-time byte cap the same measurement would support:
            // a cap would be a number deciding which mutants exist, which is exactly what #241
            // objected to, and this cannot be.
            let narrowEnabled =
                Environment.GetEnvironmentVariable "MUTATO_FSHARP_NO_NARROW" <> "1"

            /// Replaces the DERIVED per-pass bound below. It can only tighten: the clamp against
            /// the probe bound is what keeps the bisect's premise true (see there).
            let narrowBoundOverride =
                match Int32.TryParse(Environment.GetEnvironmentVariable "MUTATO_FSHARP_NARROW_BOUND_MS") with
                | true, n when n > 0 -> Some n
                | _ -> None

            let probeOnce (bound: int) =
                let probeArgs =
                    buildArgv ()
                    |> Array.map (fun a ->
                        if a.StartsWith "-o:" then
                            "-o:" + Path.Combine(probeDir, Path.GetFileName(a.Substring 3))
                        else
                            a)

                runFscBounded bound hostExe realFscDll (Path.Combine(probeDir, "probe.rsp")) probeArgs

            /// Splice exactly the files in `idxs` and revert every other one — the artefact a
            /// narrowing pass asks about. Reverting is the backstop's own revert: empty the
            /// candidate list and delete the mutated copy, so `buildArgv` hands `fsc` the original.
            let setLive (saved: Cand list[]) (idxs: int list) =
                let s = HashSet<int> idxs

                for i in 0 .. mutFiles.Count - 1 do
                    mutFiles.[i].Cands <- (if s.Contains i then saved.[i] else [])

                    if List.isEmpty mutFiles.[i].Cands then
                        (try
                            File.Delete mutFiles.[i].TempPath
                         with _ ->
                             ())
                    else
                        splice mutFiles.[i]

            /// This project's own price on THIS machine: the same compile with nothing spliced.
            /// Measured at most once, `0` if it could not be measured at all.
            ///
            /// A derived bound is the whole answer to [#241](https://github.com/StuDevLabs/mutato/issues/241)'s
            /// standing objection that a budget makes the mutant set a function of machine speed —
            /// it does not pick a number, it measures the machine and scales. And the reference is
            /// the project as the user's OWN build compiles it, not a mutated one, so the probe
            /// switch (which exists to bound a pathological MUTATED compile) is the wrong ceiling
            /// for it: it gets the switch's own DEFAULT — literally, in both directions — because an
            /// unmutated compile that cannot finish in 15 minutes is the user's build, not our
            /// splice. Reading it as `max switch default` would have been the same sentence for a
            /// tightened switch and a lie for a loosened one: a 30-minute probe override would
            /// silently become a 30-minute reference watchdog, and the fixed reference the narrowing
            /// is documented to measure against would move with a switch it has nothing to do with.
            let mutable refCompileMs = -1

            let referenceCompileMs (saved: Cand list[]) =
                if refCompileMs < 0 then
                    setLive saved []
                    let rsw = Diagnostics.Stopwatch.StartNew()

                    refCompileMs <-
                        match probeOnce ProbeBoundDefaultMs with
                        | Some _ -> int rsw.ElapsedMilliseconds
                        | None -> 0

                    for i in 0 .. mutFiles.Count - 1 do
                        mutFiles.[i].Cands <- saved.[i]

                    for mf in mutFiles do
                        splice mf

                refCompileMs

            // #285's probe bound is a ceiling on HANGING — 15 minutes, ~40x the corpus's slowest
            // compile — and waiting it out produces no information at all. That is affordable when
            // it never fires, and it never does except on the one shape where it then fires in
            // full. So when the front-run has ALREADY stood down because a whole-project check of
            // this project would not answer, price the probe against a measured reference instead:
            // one unmutated compile, spent only on a target that has already refused a gate, and
            // the difference between waiting out the ceiling and measuring the machine.
            let mutable derivedProbeBoundMs = 0

            if frontRunBoundExpired && narrowEnabled && probeBoundMs () > 0 then
                let saved = [| for mf in mutFiles -> mf.Cands |]

                match referenceCompileMs saved with
                | 0 -> ()
                | r ->
                    derivedProbeBoundMs <- max 60_000 (8 * r)

                    say
                        $"[fsc-mutato] probe bound derived from a {r}ms reference compile: {derivedProbeBoundMs}ms (a whole-project check had already stood down; MUTATO_FSHARP_NO_NARROW=1 restores the {probeBoundMs ()}ms switch)"

            /// Never looser than the switch: a derivation may only tighten what the user allowed.
            let probeBound () =
                if derivedProbeBoundMs > 0 then
                    min (probeBoundMs ()) derivedProbeBoundMs
                else
                    probeBoundMs ()

            /// The guilty files, reverted, or `[]` if nothing could be pinned. Called at most once,
            /// on a probe that did not answer.
            let narrowPathologicalFiles () : int list =
                let saved = [| for mf in mutFiles -> mf.Cands |]
                // Sizes BEFORE anything is re-spliced: every file still carries the rendered text
                // the pass that just expired was compiling.
                let sizeOf i =
                    try
                        int64 mutFiles.[i].FinalFt.Text.Length
                    with _ ->
                        0L

                let sizes = [| for i in 0 .. mutFiles.Count - 1 -> sizeOf i |]

                let liveIdx =
                    [
                        for i in 0 .. mutFiles.Count - 1 do
                            if not (List.isEmpty saved.[i]) then
                                yield i
                    ]

                if List.length liveIdx < 1 then
                    []
                else

                    // The reference: THIS project, on THIS machine, with nothing spliced. A derived
                    // bound is what keeps the narrowing honest on a slow machine — the alternative is a
                    // constant, and a constant is the thing #241 objected to. If the unspliced project
                    // cannot itself compile inside the switch's bound there is no reference to derive
                    // from and nothing here can help.
                    let nsw = Diagnostics.Stopwatch.StartNew()
                    let refMs = referenceCompileMs saved

                    if refMs = 0 then
                        say
                            $"[fsc-mutato] splice narrowing: the UNSPLICED project did not compile inside the probe bound either — nothing to narrow against"

                        []
                    else
                        // 8x a clean compile of the same project. The two bands this separates are three
                        // orders of magnitude apart (#285: healthy 4.7-15.5s against >= 8,340s and
                        // unbounded), so the multiplier is a watchdog and not a threshold anyone should
                        // tune; the 60s floor keeps it sane on a project that compiles in milliseconds.
                        // ...and never LOOSER than the bound whose expiry brought us here. `Bisect` is
                        // sound only on the premise that the whole set is bad, and the only evidence for
                        // that premise is the pass that just expired — measured at the probe bound. A
                        // narrowing pass allowed to run longer could find the whole set clean, at which
                        // point the bisect's "the caller proved keep@[one] broken" shortcut convicts a file
                        // nothing ever measured. The clamp is what keeps the premise true by construction.
                        let bound =
                            min (probeBound ()) (defaultArg narrowBoundOverride (max 60_000 (8 * refMs)))
                        // A prior, not a verdict (see the header): the fat file first, then everything else
                        // in descending size. Right, this costs two passes; wrong, it costs depth.
                        let ordered = liveIdx |> List.sortByDescending (fun i -> sizes.[i])

                        let groups =
                            match ordered with
                            | top :: rest when not (List.isEmpty rest) -> [ [ top ]; rest ]
                            | _ -> [ ordered ]
                        // ~2*log2(n) per independent culprit, the same shape as every other budget here.
                        // On exhaustion `Bisect` hands back the block still under suspicion and those files
                        // revert — no worse than the bail this replaces, and usually much better.
                        let budget = 2 * (1 + Log2Ceil(List.length ordered))

                        say
                            $"[fsc-mutato] splice narrowing: {List.length ordered} spliced file(s), reference compile {refMs}ms, pass bound {bound}ms, budget {budget} pass(es) (MUTATO_FSHARP_NO_NARROW=1 restores the bail)"

                        let guilty, passes, exhausted =
                            Bisect
                                budget
                                (fun idxs ->
                                    setLive saved idxs
                                    (probeOnce bound).IsSome)
                                groups
                        // Whatever the answer, the survivors go back on disk before anyone else looks.
                        let survivors = ordered |> List.filter (fun i -> not (List.contains i guilty))
                        setLive saved survivors

                        for i in guilty do
                            let mf = mutFiles.[i]
                            let n = armCountOf saved.[i]

                            for c in saved.[i] do
                                for m in c.Muts do
                                    dropped.Add m.Id |> ignore
                            // "Implicated by", not "failed alone": `Bisect` judges a file against the files
                            // RETAINED before it and assigns an interaction to the later group, so a file can
                            // be convicted by the `keep @ [one]` shortcut without ever having been the only
                            // thing spliced. What the sidecar can always stand behind is what was actually
                            // measured — the spliced set did not compile inside the bound, and the narrowing
                            // search landed here — so that is what it says.
                            addLoss
                                mf.OrigArg
                                "splice narrowing"
                                n
                                true
                                $"implicated by the file-granular splice narrowing: the spliced set did not compile within {bound}ms and this file was what the search pinned ({sizes.[i] / 1024L} KB of rendered source from {mf.Ft.Text.Length / 1024} KB)"

                            say
                                $"[fsc-mutato] splice narrowing reverted whole file {mf.OrigArg} ({n} arm(s), {sizes.[i] / 1024L} KB rendered)"

                        if exhausted then
                            say
                                $"[fsc-mutato] splice narrowing: pass budget {budget} exhausted — every file still under suspicion was reverted"

                        say
                            $"[fsc-mutato] phase splice narrowing {nsw.ElapsedMilliseconds}ms ({passes} pass(es), {List.length guilty} file(s) reverted)"

                        guilty

            let mutable verdict = "ok"
            let mutable iter = 0
            let mutable clean = noBackstop
            let mutable narrowingSpent = false
            // The narrowed set has never been probed, so it gets the pass count back: the passes
            // spent before it judged a different artefact. `iter` itself stays monotone, because
            // the run's own summary line counts probe passes with it.
            let mutable passCap = 10
            phase.Restart()

            while not clean && verdict = "ok" && iter < passCap do
                iter <- iter + 1
                let psw = Diagnostics.Stopwatch.StartNew()

                match probeOnce (probeBound ()) with
                | None ->
                    // A compile that will not finish names no arm, so there is nothing to blame —
                    // but there IS something to narrow, and unlike the in-process check this gate's
                    // bound really did reclaim the work. Narrow once; if that pins nothing, the
                    // #285 bail is still the floor underneath it.
                    let bailAt =
                        $"the fsc probe did not finish in {psw.ElapsedMilliseconds}ms (bound {probeBound ()}ms, pass {iter}) — set MUTATO_FSHARP_PROBE_BOUND_MS to change it, 0 to remove it"

                    if narrowingSpent || not narrowEnabled || probeBoundMs () = 0 then
                        verdict <- bailAt
                    else
                        narrowingSpent <- true

                        match narrowPathologicalFiles () with
                        | [] -> verdict <- bailAt
                        | _ ->
                            passCap <- iter + 10
                            // The check that could not answer with the pathological file spliced
                            // can answer without it, and everything it dropped on the way was
                            // discarded when it stood down. Ask it again before the probe has to
                            // blame the whole project on its own — on FSharp.Stats that is the
                            // difference between six whole-file reverts and none.
                            if frontRunEnabled && frontRunBoundExpired then
                                frontRunBoundExpired <- false
                                runFrontRun ()
                | Some output ->

                    let errors =
                        output
                        |> List.choose (fun line ->
                            let m = errorRx.Match line

                            if m.Success then
                                Some(
                                    Path.GetFullPath(m.Groups.["file"].Value),
                                    int m.Groups.["l"].Value,
                                    int m.Groups.["c"].Value,
                                    line
                                )
                            else
                                None)

                    if List.isEmpty errors then
                        clean <- true
                    else
                        let mutable changed = false

                        for (file, line, col, raw) in errors do
                            if verdict = "ok" then
                                match
                                    mutFiles
                                    |> Seq.tryFind (fun m ->
                                        String.Equals(
                                            Path.GetFullPath m.TempPath,
                                            file,
                                            StringComparison.OrdinalIgnoreCase
                                        ))
                                with
                                | Some mf when List.isEmpty mf.Cands -> () // already reverted this pass
                                | Some mf ->
                                    let off = offsetAt mf.FinalFt line (col - 1)

                                    let containing =
                                        mf.Spans
                                        |> Seq.filter (fun s -> off >= s.Start && off < s.End)
                                        |> Seq.sortBy (fun s -> (not s.Mutated), s.End - s.Start)
                                        |> Seq.toList

                                    match containing |> List.tryFind (fun s -> not (dropped.Contains s.Id)) with
                                    | Some s ->
                                        dropped.Add s.Id |> ignore
                                        changed <- true
                                        // Drop the ARM, not the site: its siblings are separate
                                        // replacements and may well compile (`<` -> `<=` is fine on a
                                        // type whose `>` is undefined). A site left with no arms goes.
                                        mf.Cands <-
                                            mf.Cands
                                            |> List.map (fun c ->
                                                { c with
                                                    Muts = c.Muts |> List.filter (fun m -> m.Id <> s.Id)
                                                })
                                            |> List.filter (fun c -> not (List.isEmpty c.Muts))

                                        addLoss mf.OrigArg "backstop" 1 false (raw.Trim())
                                        say $"[fsc-mutato] backstop dropped mutant {s.Id} ({raw.Trim()})"
                                    | None when not (List.isEmpty containing) ->
                                        // Every span here belongs to a mutant already dropped THIS
                                        // pass (one bad mutant, several diagnostics) — the pending
                                        // re-splice fixes it; nothing further to blame.
                                        ()
                                    | None ->
                                        changed <- true
                                        addLoss mf.OrigArg "backstop" (armCountOf mf.Cands) true (raw.Trim())

                                        for c in mf.Cands do
                                            for m in c.Muts do
                                                dropped.Add m.Id |> ignore

                                        mf.Cands <- []
                                        say $"[fsc-mutato] backstop reverted whole file {mf.OrigArg} ({raw.Trim()})"
                                | None -> verdict <- $"error outside mutated files: {raw.Trim()}"

                        if verdict = "ok" then
                            if not changed then
                                verdict <- "backstop made no progress"
                            else
                                for mf in mutFiles do
                                    if List.isEmpty mf.Cands then
                                        File.Delete mf.TempPath |> ignore
                                    else
                                        splice mf

            if not noBackstop then
                say $"[fsc-mutato] phase backstop {phase.ElapsedMilliseconds}ms"

            // A bail forwards the original argv, so any catalog on disk describes a DIFFERENT
            // assembly than the one about to be built — from a previous run, since MSBuild may
            // recompile a target whose cache stamp still matched. Deleting it is what keeps the
            // recovery record's word good: the sidecar says "bail", and there is no stale
            // survivor list beside it to contradict that.
            let bail (reason: string) =
                say $"[fsc-mutato] BAIL to pass-through — {reason}"

                if catalogPath <> "" then
                    try
                        File.Delete catalogPath
                    with _ ->
                        ()

                writeRecovery reason
                argv

            if verdict <> "ok" then
                bail verdict
            elif not clean then
                // The backstop ran out of passes while still making progress: the mutated
                // sources were never confirmed clean, so forwarding them could break the
                // build. Fail open, exactly like every other non-clean exit.
                bail $"backstop did not converge in {iter} passes"
            elif mutFiles |> Seq.forall (fun m -> List.isEmpty m.Cands) then
                say $"[fsc-mutato] {outFileName}: all {total} candidates dropped, pass-through"
                writeCatalog ()
                writeRecovery ""
                argv
            else
                writeCatalog ()
                writeRecovery ""
                let survivors = total - dropped.Count

                let fileCount =
                    mutFiles |> Seq.filter (fun m -> not (List.isEmpty m.Cands)) |> Seq.length

                say
                    $"[fsc-mutato] {outFileName}: {survivors}/{total} mutants across {fileCount} files (dropped {dropped.Count}, {iter} probe pass(es)) -> {catalogPath}"

                buildArgv ()
