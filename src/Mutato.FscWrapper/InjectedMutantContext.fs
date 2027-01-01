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
// Deliberately ported SUBSET: IsActive/Hit (coverage + selection, with the C# copy's SeenOnly pass,
// generation memo and off-flow attribution) and the cold-run env seeding. The guard surface
// (LoopStep/GuardStack/deadlines/envelope, and the await guard) is not woven into F#
// schemata yet, so it is not ported; runaway mutants fall to the orchestrator's outer timeout
// exactly like any unguarded code path.

open System
open System.Collections.Generic
open System.Threading

module internal MutantContext =

    // Acquire-or-create the cells under one lock. Lock target must be one object ALL copies see: String.Intern returns
    // the single process-wide instance for the literal. Whichever copy creates the cells creates every cell any copy
    // names, the C# copy's included, so once one copy has left this lock no copy adds to the Dictionary again.
    //
    // The cells the C# copy added without bumping the key: SeenOnly/Seen: the second unmutated pass records only which
    // mutants ran. TestGen/GenMemo: on a host that signals its test boundaries (TestChanged), a mutant is recorded once
    // per test. RunningTest: the test a serial host is running, for a hit off the test's async flow. Reached/ReachTests/
    // ReachHits: the active mutant's reach. MutantTicks: how often the active mutant's code ran, for the spin watch; the
    // F# copy weaves no loop guard, so only its point ticks. GuardFired and the TypeInit cells: created here, used only
    // by the C# copy.
    let private rendezvous = String.Intern "Mutato.MutantState.v2"

    let private cells: Dictionary<string, obj> =
        let key = "Mutato.MutantState.v2"
        let domain = AppDomain.CurrentDomain

        lock rendezvous (fun () ->
            let cells =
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
                    d

            let cell name (fresh: obj) =
                if not (cells.ContainsKey name) then
                    cells.[name] <- fresh

            cell "SeenOnly" (Array.zeroCreate<bool> 1)
            cell "Seen" (Array.zeroCreate<bool[]> 1)
            cell "AsyncFlow" (Array.zeroCreate<bool> 1)
            cell "RunningTest" (Array.zeroCreate<string> 1)
            cell "SingleTest" (Array.zeroCreate<string> 1)
            cell "GuardFired" (Array.zeroCreate<int> 1)
            cell "TestGen" (Array.zeroCreate<int> 1)
            cell "GenMemo" (Array.zeroCreate<int[]> 1)
            cell "FastMemo" (Array.zeroCreate<int[]> 1)
            cell "Reached" (Array.zeroCreate<bool> 1)
            cell "ReachTests" (Array.zeroCreate<HashSet<string>> 1)
            cell "ReachHits" (Array.zeroCreate<int> 1)
            cell "MutantTicks" (Array.zeroCreate<int64> 1)
            cell "TypeInitActive" (Array.zeroCreate<int> 1)
            cell "TypeInitFlow" (AsyncLocal<int>())
            cell "TypeInitMarked" (Array.zeroCreate<bool[]> 1)
            cells)

    // Read under the lock too: a read that met another copy's add (a copy of another build that names a cell this one
    // doesn't) could catch the Dictionary mid-resize and miss its key, failing the module's initialization and every
    // test that reaches the target.
    let private read<'T> name : 'T =
        lock rendezvous (fun () -> cells.[name] :?> 'T)

    let private activeId: int[] = read "ActiveId"
    let private recording: bool[] = read "Recording"
    let private gate: obj = read "Gate"
    let private coverage: Dictionary<int, HashSet<string>> = read "Coverage"
    let private coverageEpoch: int[] = read "CoverageEpoch"
    let private currentTest: AsyncLocal<string> = read "CurrentTest"
    let private resolver: Func<string>[] = read "Resolver"
    let private seenOnly: bool[] = read "SeenOnly"
    let private seen: bool[][] = read "Seen"
    let private asyncFlow: bool[] = read "AsyncFlow"
    let private runningTest: string[] = read "RunningTest"
    let private singleTest: string[] = read "SingleTest"
    let private testGen: int[] = read "TestGen"
    let private genMemo: int[][] = read "GenMemo"
    let private fastMemo: int[][] = read "FastMemo"
    let private reached: bool[] = read "Reached"
    let private reachTests: HashSet<string>[] = read "ReachTests"
    let private reachHits: int[] = read "ReachHits"
    let private mutantTicks: int64[] = read "MutantTicks"

    // Mirrors the C# MutantContext.ReachHitCap.
    let private reachHitCap = 1 <<< 16

    // Mirrors the C# MutantContext.MemoCap: an id past it is never stamped in the generation memo.
    let private memoCap = 1 <<< 18

    // Never throws — attribution is best-effort, and coverage may not perturb the
    // code it observes (mirrors the C# ResolveTest contract). A hit the test's own flow can't
    // attribute belongs to the test a serial host is running, if it set one, and sets offFlow.
    let private resolveTest (offFlow: byref<bool>) =
        offFlow <- false

        try
            let viaResolver =
                let r = resolver.[0]
                if obj.ReferenceEquals(r, null) then null else r.Invoke()

            let t =
                if isNull viaResolver then
                    currentTest.Value
                else
                    viaResolver

            if not (isNull t) then
                t
            else
                let running = Volatile.Read(&runningTest.[0])

                if isNull running then
                    "*"
                else
                    offFlow <- true
                    running
        with _ ->
            "*"

    // Caller holds gate. "~" is the C# copy's OffFlow, recorded beside a test that came from RunningTest, and "~" before
    // the test's id its OffFlowOnly, there until the test hits the mutant on its own flow.
    let private record (mutantId: int) (test: string) (offFlow: bool) =
        let set =
            match coverage.TryGetValue mutantId with
            | true, set -> set
            | _ ->
                let set = HashSet<string>()
                coverage.[mutantId] <- set
                set

        let added = set.Add test

        if offFlow then
            set.Add "~" |> ignore

            if added then
                set.Add("~" + test) |> ignore
        elif not added then
            set.Remove("~" + test) |> ignore

    // The C# copy's MarkSeen: the second unmutated pass records each mutant that ran once, under no test.
    let private markSeen (mutantId: int) =
        let s = seen.[0]

        if isNull s || mutantId >= s.Length || not s.[mutantId] then
            lock gate (fun () ->
                let mutable s = seen.[0]

                if isNull s || mutantId >= s.Length then
                    Array.Resize(&s, max 1024 (mutantId * 2))
                    seen.[0] <- s

                if not s.[mutantId] then
                    s.[mutantId] <- true
                    coverage.[mutantId] <- HashSet<string>([| "seen" |]))

    // What each thread has recorded, by mutant id: the last test, true until the coverage is cleared (the epoch).
    type private ThreadMemo() =
        [<ThreadStatic; DefaultValue>]
        static val mutable private tests: string[]

        [<ThreadStatic; DefaultValue>]
        static val mutable private epoch: int

        static member Has(mutantId: int, test: string, epoch: int) =
            if isNull ThreadMemo.tests || ThreadMemo.epoch <> epoch then
                ThreadMemo.tests <- Array.zeroCreate<string> 1024
                ThreadMemo.epoch <- epoch

            mutantId < ThreadMemo.tests.Length
            && String.Equals(ThreadMemo.tests.[mutantId], test, StringComparison.Ordinal)

        static member Add(mutantId: int, test: string) =
            if mutantId >= ThreadMemo.tests.Length then
                let mutable tests = ThreadMemo.tests
                Array.Resize(&tests, max (mutantId + 1) (tests.Length * 2))
                ThreadMemo.tests <- tests

            ThreadMemo.tests.[mutantId] <- test

    // The C# copy's HitOncePerTest: record a hit, and stamp the generation it was recorded in unless the test changed
    // (or the coverage was cleared) meanwhile, when what was resolved may not be its test, or the hit is work an
    // earlier test left behind, which would hide the running test's own. 0 is never a live
    // generation, so a hit with no memo passes it and stamps nothing.
    let private recordHit (mutantId: int) (gen: int) =
        let epoch = Volatile.Read(&coverageEpoch.[0])
        let mutable offFlow = false
        let test = resolveTest &offFlow
        let offFlow = offFlow
        let inRange = uint32 mutantId < uint32 memoCap

        if
            asyncFlow.[0]
            && not (String.Equals(test, Volatile.Read(&singleTest.[0]), StringComparison.Ordinal))
        then
            if not (inRange && not offFlow && ThreadMemo.Has(mutantId, test, epoch)) then
                lock gate (fun () -> record mutantId test offFlow)

                if inRange && not offFlow then
                    ThreadMemo.Add(mutantId, test)
        else
            lock gate (fun () ->
                record mutantId test offFlow
                let mutable gens = genMemo.[0]

                if not (isNull gens) && inRange && Volatile.Read(&testGen.[0]) = gen then
                    if mutantId >= gens.Length then
                        let mutable size = gens.Length

                        while size <= mutantId do
                            size <- size * 2

                        Array.Resize(&gens, size)
                        genMemo.[0] <- gens

                    gens.[mutantId] <- gen)

    // Called from woven code at every mutation point; must not throw.
    let Hit (mutantId: int) : unit =
        if recording.[0] then
            if seenOnly.[0] then
                markSeen mutantId
            else
                // A host that signals its test boundaries: already recorded in this test, done. The array before the
                // generation, so an array from before a clear is only compared against a generation newer than
                // anything stamped into it.
                let gens = genMemo.[0]

                if isNull gens then
                    recordHit mutantId 0
                else
                    let gen = Volatile.Read(&testGen.[0])

                    if not (uint32 mutantId < uint32 gens.Length && gens.[mutantId] = gen) then
                        recordHit mutantId gen

    // This assembly's id base (ADR 0002), the C# copy's IdBaseOf: the woven ids are local to the assembly, and the
    // run keeps its targets' ranges apart by base, since every copy shares one active id. 0 with no map, as outside a
    // run; a map without this assembly throws, so a target an earlier run instrumented fails its tests rather than
    // scoring under another target's ids.
    let private idBase: int =
        let map = Environment.GetEnvironmentVariable "MUTATO_ID_BASES"
        let assembly = Reflection.Assembly.GetExecutingAssembly().GetName().Name

        if String.IsNullOrEmpty map then
            0
        else
            let found =
                map.Split '|'
                |> Array.tryPick (fun entry ->
                    let colon = entry.LastIndexOf ':'

                    if
                        colon > 0
                        && String.Equals(entry.Substring(0, colon), assembly, StringComparison.OrdinalIgnoreCase)
                    then
                        match
                            Int32.TryParse(
                                entry.Substring(colon + 1),
                                Globalization.NumberStyles.None,
                                Globalization.CultureInfo.InvariantCulture
                            )
                        with
                        | true, b -> Some b
                        | _ -> None
                    else
                        None)

            match found with
            | Some b -> b
            | None ->
                raise (
                    InvalidOperationException(
                        "mutato: "
                        + assembly
                        + " carries mutants this run didn't instrument (MUTATO_ID_BASES has no base for it). "
                        + "An earlier run instrumented it; rebuild it, or delete its obj/mutato."
                    )
                )

    // The schemata's single call: records coverage and says whether this mutant is the active one,
    // which the if-chain selects on — `(if IsActive id then mutated else original)`. The woven id is local to this assembly;
    // what is recorded and compared is the run's global one, base plus it.
    let IsActive (mutantId: int) : bool =
        let id = mutantId + idBase

        if recording.[0] then
            let fast = fastMemo.[0]

            if
                isNull fast
                || uint32 id >= uint32 fast.Length
                || fast.[id] <> Volatile.Read(&testGen.[0])
            then
                Hit id

        let active = activeId.[0] = id

        if active then
            // The C# copy's Reach: a tick, then the record under the gate and only while this mutant is still active,
            // since the host may have moved on (and cleared the reach) since the check above.
            mutantTicks.[0] <- mutantTicks.[0] + 1L

            let perTest =
                not (isNull reachTests.[0]) && Volatile.Read(&reachHits.[0]) < reachHitCap

            if perTest || not (Volatile.Read(&reached.[0])) then
                let test =
                    if perTest then
                        let mutable offFlow = false
                        resolveTest &offFlow
                    else
                        null

                lock gate (fun () ->
                    if activeId.[0] = id then
                        if not reached.[0] then
                            Volatile.Write(&reached.[0], true)

                        let tests = reachTests.[0]

                        if not (isNull test) && not (isNull tests) && reachHits.[0] < reachHitCap then
                            reachHits.[0] <- reachHits.[0] + 1
                            tests.Add test |> ignore)

        active
