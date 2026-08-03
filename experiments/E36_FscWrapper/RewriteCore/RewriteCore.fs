module Mutato.FscRewrite.RewriteCore

// E36 phase 3: the FCS-based rewrite core. Given the expanded fsc argv, parse each user
// source with FSharp.Compiler.Service (untyped AST only), collect tranche-1 operator
// candidates, splice per-mutant schemata textually by AST range, write the mutated
// sources to a temp dir, and run a compile-error backstop against the REAL fsc (judging
// with the exact compiler that will do the final emit — no FCS version-skew verdicts).
// Returns the rewritten argv for the wrapper to forward.

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open Microsoft.FSharp.Reflection
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

// ---------- text/offset helpers ----------

type private FileText =
    { Text: string
      LineStarts: int[] }

let private mkFileText (text: string) =
    let starts = ResizeArray<int>()
    starts.Add 0
    for i in 0 .. text.Length - 1 do
        if text.[i] = '\n' then starts.Add(i + 1)
    { Text = text; LineStarts = starts.ToArray() }

/// FCS ranges are 1-based lines / 0-based columns.
let private offsetAt (ft: FileText) (line: int) (col: int) =
    if line < 1 || line > ft.LineStarts.Length then -1
    else
        let off = ft.LineStarts.[line - 1] + col
        if off > ft.Text.Length then -1 else off

// ---------- candidates ----------

type private Cand =
    { Id: int
      Start: int
      End: int
      OpStart: int
      OpEnd: int
      OrigOp: string
      NewOp: string
      Line: int
      Col: int
      // Multi-line slices are collapsed onto one line inside the schemata branches:
      // interior lines keep original columns otherwise, and a column left of the
      // spliced `if` pops the offside context early (seen on FsToolkit's
      // `while ok\n && i < n do` — FS3122/FS0010).
      MultiLine: bool }

/// Tranche 1, one representative replacement per site (Sel-style multi-mutant
/// dispatch is a later step). Keys are the compiled operator names the parser
/// produces for infix applications.
let private opSwap =
    dict [
        "op_Addition", "-"
        "op_Subtraction", "+"
        "op_Multiply", "/"
        "op_Division", "*"
        "op_Modulus", "*"
        "op_LessThan", ">="
        "op_LessThanOrEqual", ">"
        "op_GreaterThan", "<="
        "op_GreaterThanOrEqual", "<"
        "op_Equality", "<>"
        "op_Inequality", "="
        "op_BooleanAnd", "||"
        "op_BooleanOr", "&&"
    ]

let private opIdent (e: SynExpr) =
    match e with
    | SynExpr.Ident id -> Some(id.idText, id.idRange)
    | SynExpr.LongIdent(_, SynLongIdent([ id ], _, _), _, m) -> Some(id.idText, m)
    | _ -> None

/// Cheap syntactic screen: string/char concat has no '-' — skip rather than lean on
/// the backstop for the single most common uncompilable shape.
let rec private isStringish (e: SynExpr) =
    match e with
    | SynExpr.Const(SynConst.String _, _)
    | SynExpr.Const(SynConst.Char _, _)
    | SynExpr.InterpolatedString _ -> true
    | SynExpr.Paren(inner, _, _, _) -> isStringish inner
    | _ -> false

// ---------- AST walk ----------
// Reflection-based generic traversal: enumerates EVERY SynExpr without hand-writing the
// ~60-case walker (and without missing constructors added by future FCS versions).
// Deliberate skips: quotation bodies (consumers observe the tree), inline binding bodies
// (inlined into consumer assemblies — the internal runtime would be inaccessible there),
// [<Literal>] bindings and attribute arguments (not runtime code).

let private collectExprs (root: ParsedInput) : ResizeArray<SynExpr> =
    let acc = ResizeArray<SynExpr>()
    let stack = Stack<obj>()
    stack.Push(box root)
    let compilerAsm = typeof<SynExpr>.Assembly

    let pushFields (o: obj) =
        let t = o.GetType()
        if FSharpType.IsUnion t then
            let _, fields = FSharpValue.GetUnionFields(o, t)
            for f in fields do stack.Push f
        elif FSharpType.IsRecord t then
            for f in FSharpValue.GetRecordFields o do stack.Push f
        elif FSharpType.IsTuple t then
            for f in FSharpValue.GetTupleFields o do stack.Push f

    let hasLiteralAttr (attrs: SynAttributes) =
        attrs |> List.exists (fun al ->
            al.Attributes |> List.exists (fun (a: SynAttribute) ->
                match a.TypeName with
                | SynLongIdent(ids, _, _) ->
                    match List.tryLast ids with
                    | Some id -> id.idText = "Literal" || id.idText = "LiteralAttribute"
                    | None -> false))

    while stack.Count > 0 do
        let o = stack.Pop()
        if isNull o then () else
        match o with
        | :? SynExpr as e ->
            match e with
            | SynExpr.Quote _ -> ()
            | _ ->
                acc.Add e
                pushFields e
        | :? SynBinding as b ->
            let (SynBinding(isInline = isInl; attributes = attrs)) = b
            if isInl || hasLiteralAttr attrs then () else pushFields b
        | :? SynAttribute -> ()
        | :? string -> ()
        | :? System.Collections.IEnumerable as xs ->
            for x in xs do stack.Push(box x)
        | _ ->
            let t = o.GetType()
            if t.IsPrimitive || t.IsEnum || t = typeof<Range> || t = typeof<Position> then ()
            elif t.Assembly = compilerAsm || FSharpType.IsUnion t || FSharpType.IsTuple t then
                pushFields o
    acc

/// A multi-line slice survives only when collapsing it to one line is token-safe:
/// no comments (rest-of-line swallow), no multi-line-capable strings, and no
/// newline-significant block constructs (implicit separators in {} [] records/lists,
/// offside blocks like let/match/fun). Conservative — a screened-out candidate is a
/// missed mutant, not a broken build; the parse gate below catches what slips through.
let private collapseSafe (slice: string) =
    let banned = [| "//"; "(*"; "\"\"\""; "@\""; "{"; "}"; "["; "]"; "let "; "use "; "match "; "fun "; "if "; "else"; "do "; "->"; "#" |]
    banned |> Array.forall (fun b -> not (slice.Contains b))

let private candidatesInFile (ft: FileText) (parsed: ParsedInput) (nextId: unit -> int) : Cand list =
    [ for e in collectExprs parsed do
        match e with
        | SynExpr.App(_, _, SynExpr.App(_, true, opExpr, lhs, _), rhs, mFull) ->
            match opIdent opExpr with
            | Some(name, mOp) ->
                match opSwap.TryGetValue name with
                | true, newOp when not (name = "op_Addition" && (isStringish lhs || isStringish rhs)) ->
                    let s = offsetAt ft mFull.StartLine mFull.StartColumn
                    let e2 = offsetAt ft mFull.EndLine mFull.EndColumn
                    let os = offsetAt ft mOp.StartLine mOp.StartColumn
                    let oe = offsetAt ft mOp.EndLine mOp.EndColumn
                    if s >= 0 && e2 > s && os >= s && oe <= e2 && oe > os then
                        let tok = ft.Text.Substring(os, oe - os)
                        // Range sanity: the op slice must be a plausible operator token,
                        // or the splice would corrupt the file.
                        if tok.Length <= 3 && tok |> Seq.forall (fun c -> not (Char.IsLetterOrDigit c || Char.IsWhiteSpace c)) then
                            let slice = ft.Text.Substring(s, e2 - s)
                            let multi = slice.Contains '\n'
                            if not multi || collapseSafe slice then
                                { Id = nextId (); Start = s; End = e2
                                  OpStart = os; OpEnd = oe
                                  OrigOp = tok; NewOp = newOp
                                  Line = mFull.StartLine; Col = mFull.StartColumn
                                  MultiLine = multi }
                | _ -> ()
            | None -> ()
        | _ -> () ]

// ---------- splicing ----------
// Schemata: (if Mutato.FSharp.MutantControl.IsActive <id> then <mutated> else <orig>).
// Nested candidates compose like the C# engine's Roslyn rewrite: inner schemata are
// duplicated into both branches of the outer one. Rendering is recursive over the
// containment forest and records the FINAL span of every mutated branch (all copies),
// which is what makes backstop blame exact.

type private Node =
    { C: Cand
      Children: Node list }

let rec private nest (items: Cand list) : Node list =
    match items with
    | [] -> []
    | c :: rest ->
        let inside, siblings = rest |> List.partition (fun x -> x.Start >= c.Start && x.End <= c.End)
        { C = c; Children = nest inside } :: nest siblings

type private Span =
    { Id: int; Start: int; End: int; Mutated: bool }

let private nlRun = Regex(@"[ \t]*\r?\n[ \t]*", RegexOptions.Compiled)

let rec private render (ft: FileText) (s0: int) (s1: int) (nodes: Node list) (op: (int * int * string) option) (collapse: bool) : string * ResizeArray<Span> =
    let sb = StringBuilder()
    let spans = ResizeArray<Span>()
    let mutable cur = s0

    let appendGap (upTo: int) =
        let raw =
            match op with
            | Some(os, oe, newOp) when os >= cur && oe <= upTo ->
                ft.Text.Substring(cur, os - cur) + newOp + ft.Text.Substring(oe, upTo - oe)
            | _ -> ft.Text.Substring(cur, upTo - cur)
        sb.Append(if collapse then nlRun.Replace(raw, " ") else raw) |> ignore
        cur <- upTo

    for n in nodes do
        if n.C.Start >= cur then
            appendGap n.C.Start
            let inner = collapse || n.C.MultiLine
            let schemStart = sb.Length
            sb.Append("(if Mutato.FSharp.MutantControl.IsActive ").Append(n.C.Id).Append(" then ") |> ignore
            let mutStart = sb.Length
            let mutText, mutSpans = render ft n.C.Start n.C.End n.Children (Some(n.C.OpStart, n.C.OpEnd, n.C.NewOp)) inner
            sb.Append mutText |> ignore
            for s in mutSpans do spans.Add { s with Start = s.Start + mutStart; End = s.End + mutStart }
            spans.Add { Id = n.C.Id; Start = mutStart; End = sb.Length; Mutated = true }
            sb.Append " else " |> ignore
            let origStart = sb.Length
            let origText, origSpans = render ft n.C.Start n.C.End n.Children None inner
            sb.Append origText |> ignore
            for s in origSpans do spans.Add { s with Start = s.Start + origStart; End = s.End + origStart }
            sb.Append ")" |> ignore
            spans.Add { Id = n.C.Id; Start = schemStart; End = sb.Length; Mutated = false }
            cur <- n.C.End
    appendGap s1
    sb.ToString(), spans

// ---------- injected runtime ----------
// Internal, env-var activated: the cold-path activation model. The production port
// brings the full MutantContext (cells, coverage, guards) — this is its minimal seed.

let private runtimeSource = """namespace Mutato.FSharp

module internal MutantControl =
    let private active : int =
        match System.Environment.GetEnvironmentVariable "MUTATO_ACTIVE" with
        | null | "" -> -1
        | s ->
            match System.Int32.TryParse s with
            | true, v -> v
            | _ -> -1

    let IsActive (id: int) : bool = active = id
"""

// ---------- backstop against the real fsc ----------

let private errorRx =
    Regex(@"^\s*(?<file>.+?)\s*\((?<l>\d+),(?<c>\d+)[^)]*\)\s*:\s*error\s", RegexOptions.Compiled)

let private runFsc (dotnetExe: string) (realFscDll: string) (rspPath: string) (args: string seq) : string list =
    File.WriteAllLines(rspPath, args)
    let psi = Diagnostics.ProcessStartInfo(dotnetExe)
    psi.ArgumentList.Add realFscDll
    psi.ArgumentList.Add("@" + rspPath)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    use p = Diagnostics.Process.Start psi
    let stdout = p.StandardOutput.ReadToEndAsync()
    let stderr = p.StandardError.ReadToEndAsync()
    p.WaitForExit()
    [ yield! stdout.Result.Split('\n'); yield! stderr.Result.Split('\n') ]

// ---------- entry point (tupled for C# interop) ----------

type private MutFile =
    { OrigArg: string
      FullPath: string
      Ft: FileText
      TempPath: string
      mutable Cands: Cand list
      mutable FinalFt: FileText
      mutable Spans: ResizeArray<Span> }

let Run (argv: string[], tempRoot: string, catalogPath: string, dotnetExe: string, realFscDll: string, only: string, log: Action<string>) : string[] =
    let say (s: string) = log.Invoke s

    let outStem =
        argv
        |> Array.tryPick (fun a -> if a.StartsWith "-o:" then Some(Path.GetFileNameWithoutExtension(a.Substring 3)) else None)
        |> Option.defaultValue ""
    if only <> "" && not (String.Equals(outStem, only, StringComparison.OrdinalIgnoreCase)) then
        say $"fcs: skip {outStem} (only={only})"
        argv
    else

    let isSourceArg (a: string) =
        not (a.StartsWith "-") && (a.EndsWith ".fs" || a.EndsWith ".fsi" || a.EndsWith ".fsx")
    let sep = string Path.DirectorySeparatorChar
    let isGenerated (full: string) = full.Contains(sep + "obj" + sep)

    let defines =
        argv |> Array.choose (fun a -> if a.StartsWith "--define:" then Some(a.Substring 9) else None) |> Array.toList

    let checker = FSharpChecker.Create()
    let mutable nextId = 0
    let newId () = nextId <- nextId + 1; nextId

    // Parse + collect per mutable source, in argv order (ids are order-stable).
    let mutFiles = ResizeArray<MutFile>()
    let mutable fileIdx = 0
    for a in argv do
        if isSourceArg a && a.EndsWith ".fs" then
            let full = Path.GetFullPath a
            if not (isGenerated full) then
                fileIdx <- fileIdx + 1
                let text = File.ReadAllText full
                let ft = mkFileText text
                let popts = { FSharpParsingOptions.Default with SourceFiles = [| full |]; ConditionalDefines = defines }
                let parsed = checker.ParseFile(full, SourceText.ofString text, popts) |> Async.RunSynchronously
                if parsed.ParseHadErrors then
                    say $"fcs: WARN parse errors, left unmutated: {a}"
                else
                    let cands = candidatesInFile ft parsed.ParseTree newId
                    if not (List.isEmpty cands) then
                        let dir = Directory.CreateDirectory(Path.Combine(tempRoot, fileIdx.ToString "D3")).FullName
                        mutFiles.Add
                            { OrigArg = a; FullPath = full; Ft = ft
                              TempPath = Path.Combine(dir, Path.GetFileName a)
                              Cands = cands
                              FinalFt = ft; Spans = ResizeArray() }

    if mutFiles.Count = 0 then
        say $"fcs: {outStem}: no candidates, pass-through"
        argv
    else

    let splice (mf: MutFile) =
        let text, spans = render mf.Ft 0 mf.Ft.Text.Length (nest (mf.Cands |> List.sortBy (fun c -> c.Start, -c.End))) None false
        mf.FinalFt <- mkFileText text
        mf.Spans <- spans
        File.WriteAllText(mf.TempPath, text)
    for mf in mutFiles do splice mf

    // Parse gate: an offside-breaking splice is a parse error — catch it with a cheap
    // FCS re-parse of the mutated text instead of burning a full fsc probe on it.
    // Collapsed multi-line candidates are the risky tier, so they go first.
    let droppedByGate = HashSet<int>()
    for mf in mutFiles do
        let parseOk () =
            let popts = { FSharpParsingOptions.Default with SourceFiles = [| mf.TempPath |]; ConditionalDefines = defines }
            let r = checker.ParseFile(mf.TempPath, SourceText.ofString mf.FinalFt.Text, popts) |> Async.RunSynchronously
            not r.ParseHadErrors
        if not (parseOk ()) then
            let multi = mf.Cands |> List.filter (fun c -> c.MultiLine)
            if not (List.isEmpty multi) then
                for c in multi do droppedByGate.Add c.Id |> ignore
                mf.Cands <- mf.Cands |> List.filter (fun c -> not c.MultiLine)
                splice mf
                say $"fcs: parse gate dropped {List.length multi} collapsed multi-line mutant(s) in {mf.OrigArg}"
            if not (List.isEmpty mf.Cands) && not (parseOk ()) then
                for c in mf.Cands do droppedByGate.Add c.Id |> ignore
                say $"fcs: parse gate reverted whole file {mf.OrigArg}"
                mf.Cands <- []
                File.Delete mf.TempPath

    // The runtime module precedes the first source; schemata everywhere may trip
    // style warnings (FS0058 …) that strict projects elevate — demote, like /warn:0
    // on the C# side.
    let runtimePath = Path.Combine(tempRoot, "MutatoRuntime.fs")
    File.WriteAllText(runtimePath, runtimeSource)
    let buildArgv () =
        let items = ResizeArray<string>()
        let mutable injected = false
        for a in argv do
            if isSourceArg a && not injected then
                items.Add runtimePath
                injected <- true
            match mutFiles |> Seq.tryFind (fun m -> m.OrigArg = a && not (List.isEmpty m.Cands)) with
            | Some m -> items.Add m.TempPath
            | None -> items.Add a
        items.Add "--warn:0"
        items.Add "--warnaserror-"
        items.ToArray()

    // Backstop: compile with the real fsc to a probe output; blame each error on the
    // innermost mutated-branch span containing it; drop and re-splice until clean.
    let probeDir = Directory.CreateDirectory(Path.Combine(tempRoot, "probe")).FullName
    let total = nextId
    let dropped = HashSet<int>(droppedByGate)
    let mutable verdict = "ok"
    let mutable iter = 0
    let mutable clean = false
    while not clean && verdict = "ok" && iter < 10 do
        iter <- iter + 1
        let probeArgs =
            buildArgv ()
            |> Array.map (fun a -> if a.StartsWith "-o:" then "-o:" + Path.Combine(probeDir, Path.GetFileName(a.Substring 3)) else a)
        let output = runFsc dotnetExe realFscDll (Path.Combine(probeDir, "probe.rsp")) probeArgs
        let errors =
            output
            |> List.choose (fun line ->
                let m = errorRx.Match line
                if m.Success then Some(Path.GetFullPath(m.Groups.["file"].Value), int m.Groups.["l"].Value, int m.Groups.["c"].Value, line)
                else None)
        if List.isEmpty errors then
            clean <- true
        else
            let mutable changed = false
            for (file, line, col, raw) in errors do
                if verdict = "ok" then
                    match mutFiles |> Seq.tryFind (fun m -> String.Equals(Path.GetFullPath m.TempPath, file, StringComparison.OrdinalIgnoreCase)) with
                    | Some mf when List.isEmpty mf.Cands -> ()   // already reverted this pass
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
                            mf.Cands <- mf.Cands |> List.filter (fun c -> c.Id <> s.Id)
                            say $"fcs: backstop dropped mutant {s.Id} ({raw.Trim()})"
                        | None when not (List.isEmpty containing) ->
                            // Every span here belongs to a mutant already dropped THIS
                            // pass (one bad mutant, several diagnostics) — the pending
                            // re-splice fixes it; nothing further to blame.
                            ()
                        | None ->
                            // Truly unattributable error inside a mutated file: revert it wholesale.
                            changed <- true
                            for c in mf.Cands do dropped.Add c.Id |> ignore
                            mf.Cands <- []
                            say $"fcs: backstop reverted whole file {mf.OrigArg} ({raw.Trim()})"
                    | None ->
                        verdict <- $"error outside mutated files: {raw.Trim()}"
            if verdict = "ok" then
                if not changed then verdict <- "backstop made no progress"
                else
                    for mf in mutFiles do
                        if List.isEmpty mf.Cands then File.Delete mf.TempPath |> ignore else splice mf

    if verdict <> "ok" then
        // Fail open: an unexplained compile problem must never brick the user's build.
        say $"fcs: BAIL to pass-through — {verdict}"
        argv
    elif mutFiles |> Seq.forall (fun m -> List.isEmpty m.Cands) then
        say $"fcs: {outStem}: all {total} candidates dropped by backstop, pass-through"
        argv
    else
        let jsonEsc (s: string) = s.Replace("\\", "\\\\").Replace("\"", "\\\"")
        File.WriteAllLines(catalogPath,
            [ for mf in mutFiles do
                for c in mf.Cands ->
                    sprintf """{"id":%d,"file":"%s","line":%d,"col":%d,"op":"%s","to":"%s"}"""
                        c.Id (jsonEsc mf.FullPath) c.Line c.Col (jsonEsc c.OrigOp) (jsonEsc c.NewOp) ])
        let survivors = total - dropped.Count
        say $"fcs: {outStem}: {survivors}/{total} mutants across {mutFiles |> Seq.filter (fun m -> not (List.isEmpty m.Cands)) |> Seq.length} files (backstop dropped {dropped.Count}, {iter} probe pass(es)); catalog: {catalogPath}"
        buildArgv ()
