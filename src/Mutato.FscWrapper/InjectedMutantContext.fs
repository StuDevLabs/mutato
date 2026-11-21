namespace Mutato

// The F# port of the injected mutation runtime — the schemata's only callee.
// INJECTED as source into mutated F# compilations (never compiled into fsc-mutato).
//
// STATE CELLS (schema v2): this module holds no state of its own — all mutable state
// lives in corlib-typed cells acquired once from the process-global AppDomain data
// store, under the SAME key and cell layout as the C# MutantContext (Mutato.Runtime).
// Any number of copies — this F# one inside the target, the C# one compiled into the
// host/workers, another injected into a sibling C# target — alias the same cells and
// behave as one. That is the whole integration: the existing hosts set Recording /
// ActiveId and read Coverage through their own copy, and this copy answers.
//
// Deliberately ported SUBSET: Sel/Hit (coverage + selection) and the cold-run env
// seeding. The guard surface (LoopStep/GuardStack/deadlines/envelope, and the await
// guard, #540) is not woven into F# schemata yet, so it is not ported; runaway mutants fall to the
// orchestrator's outer timeout exactly like any unguarded code path.

open System
open System.Collections.Generic
open System.Threading

module internal MutantContext =

    let private cells: Dictionary<string, obj> =
        // Acquire-or-create. Lock target must be one object ALL copies see:
        // String.Intern returns the single process-wide instance for the literal.
        let key = "Mutato.MutantState.v2"
        let domain = AppDomain.CurrentDomain

        lock (String.Intern key) (fun () ->
            match domain.GetData key with
            | :? Dictionary<string, obj> as existing -> existing
            | _ ->
                let d = Dictionary<string, obj>()
                d.["ActiveId"] <- box (Array.zeroCreate<int> 1)
                d.["HostActive"] <- box (Array.zeroCreate<bool> 1)
                d.["Recording"] <- box (Array.zeroCreate<bool> 1)
                d.["Gate"] <- obj ()
                d.["Coverage"] <- box (Dictionary<int, HashSet<string>>())
                d.["CoverageEpoch"] <- box (Array.zeroCreate<int> 1)
                d.["CurrentTest"] <- box (AsyncLocal<string>())
                d.["Resolver"] <- box (Array.zeroCreate<Func<string>> 1)
                d.["EnvelopeCeiling"] <- box (Array.zeroCreate<double> 1)
                d.["EnvelopeBaseline"] <- box (Dictionary<string, double>())
                d.["DeadlineTs"] <- box (Array.zeroCreate<int64> 1)
                d.["DeadlineCts"] <- box (Array.zeroCreate<CancellationTokenSource> 1)
                d.["LoopBudget"] <- box [| 1_000_000L |]
                // SELF-HOSTING (cold) process: no host is in-process to set ActiveId, so
                // the cells' creator seeds it from the env var the orchestrator passed.
                match Int32.TryParse(Environment.GetEnvironmentVariable "MUTANT_ACTIVE_ID") with
                | true, id ->
                    (d.["ActiveId"] :?> int[]).[0] <- id
                    // Cold deadline parity with the C# copy: arm the shared cells so a
                    // C#-side guard in a mixed-language process still fires.
                    match Int32.TryParse(Environment.GetEnvironmentVariable "MUTANT_DEADLINE_MS") with
                    | true, ms when ms > 0 ->
                        let cts = new CancellationTokenSource()
                        cts.CancelAfter ms
                        (d.["DeadlineCts"] :?> CancellationTokenSource[]).[0] <- cts

                        (d.["DeadlineTs"] :?> int64[]).[0] <-
                            Diagnostics.Stopwatch.GetTimestamp()
                            + int64 (float ms * (float Diagnostics.Stopwatch.Frequency / 1000.0))
                    | _ -> ()
                | _ -> ()

                domain.SetData(key, d)
                d)

    let private activeId = cells.["ActiveId"] :?> int[]
    let private recording = cells.["Recording"] :?> bool[]
    let private gate = cells.["Gate"]
    let private coverage = cells.["Coverage"] :?> Dictionary<int, HashSet<string>>
    let private currentTest = cells.["CurrentTest"] :?> AsyncLocal<string>
    let private resolver = cells.["Resolver"] :?> Func<string>[]

    // Never throws — attribution is best-effort, and coverage may not perturb the
    // code it observes (mirrors the C# ResolveTest contract).
    let private resolveTest () =
        try
            let viaResolver =
                let r = resolver.[0]
                if obj.ReferenceEquals(r, null) then null else r.Invoke()

            let t =
                if isNull viaResolver then
                    currentTest.Value
                else
                    viaResolver

            if isNull t then "*" else t
        with _ ->
            "*"

    /// Called from woven code at every mutation point; must not throw.
    let Hit (mutantId: int) : unit =
        if recording.[0] then
            let test = resolveTest ()

            lock gate (fun () ->
                match coverage.TryGetValue mutantId with
                | true, set -> set.Add test |> ignore
                | _ ->
                    let set = HashSet<string>()
                    set.Add test |> ignore
                    coverage.[mutantId] <- set)

    /// The schemata's single call: records coverage and returns the active id the
    /// if-chain selects on — `(if Sel id = id then mutated else original)`.
    let Sel (mutantId: int) : int =
        Hit mutantId
        activeId.[0]
