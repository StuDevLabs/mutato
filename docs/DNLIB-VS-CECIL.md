# dnlib vs Mono.Cecil for the mutation engine — findings

**Question:** should we swap Mono.Cecil for [dnlib](https://github.com/0xd4d/dnlib)
(dnSpy's IL library) as the read+write backend of the static-rewrite engine?
We're still prototyping, so the brief was "go nuts."

**Answer:** dnlib is a **drop-in-shaped** replacement — the port is mechanical and
reaches **exact operator parity** with the production Cecil engine — and it unlocks
**one concrete capability Cecil forced us to give up: a valid PDB on the woven
assembly.** But it is *not* a performance play (dnlib, like Cecil, builds a full
mutable object graph — it is not the SRM read-speed win from the
`richlander/dotnet-inspect` investigation). Recommendation at the bottom.

Spike: `experiments/E21_DnlibRewrite` (reuses `experiments/E15_Target` + `SampleLib`).
Run: `dotnet run --project experiments/E21_DnlibRewrite -c Debug`.

---

## What the spike does

It re-runs the **E15 Cecil spike on dnlib**, file-for-file, so the comparison is
apples-to-apples. Four ports of the production `src/Mutator` files:

- **`DnlibOperators.cs`** — line-for-line port of `MutationOperators.cs`. dnlib's
  `OpCodes`/`Code` enum share ECMA names+values with Cecil, so the arithmetic /
  comparison / branch / bitwise / string / literal operators are a
  find-and-replace. The only real edits are operand types: `IMethod`/`IField`
  instead of `MethodReference`/`FieldReference`, and a `MethodSpec` (via
  `MethodSpecUser` + `GenericInstMethodSig`) instead of `GenericInstanceMethod`
  for the LINQ sibling swap.
- **`DnlibScanner.cs`** — port of `MutationScanner.cs`. Identical control flow;
  `TypeDef`/`MethodDef`/`Instruction` for `TypeDefinition`/`MethodDefinition`.
- **`DnlibSchemataWriter.cs`** — port of the load-bearing `SchemataWriter.cs`. The
  weave (coverage `Hit` + `if (ActiveId==id) goto mutated` dispatch + loop guard)
  and the branch/exception-handler retarget-by-object-identity are unchanged in
  spirit.
- **`Program.cs`** — weave → load in a shared-runtime ALC → flip `ActiveId`, plus
  operator-parity diff against the **production Cecil scanner**, plus the PDB proof.

## Results (all green)

```
Scanned E15_Target: 16 mutants across 4 methods.  (+ .pdb: True)

Compute / Classify / SafeDivide / SumTo:   all mutants flip correctly
  - exception regions survive   (SafeDivide(10,0) → catch → -1; div→mul → 0, finally ran)
  - loop guard fires in-process (i++→i-- → "KILLED by loop guard", no hang)

Operator parity: dnlib scan vs production Cecil scan
  E15_Target: dnlib=16 cecil=16  agreeing=16  → exact match
  SampleLib:  dnlib=59 cecil=59  agreeing=59  → exact match   (incl. all 9 LINQ swaps)

PDB preservation through the weave (dnlib)
  SafeDivide: 10 sequence points survived the weave, mapping to Targets.cs
              lines 40,42,43,45,46,47,50,51,52,53
```

The E15 Cecil spike only got *49/59* on SampleLib because it never ported LINQ.
The dnlib spike ports the whole operator set and lands **exact**, which is the
strongest evidence the operator+weave layer moves across with no loss.

---

## The one real capability win: PDB preservation

Today `CecilInstrumenter.cs:57-58` **deletes the PDB** after weaving:

```csharp
// The rewritten IL no longer matches the original PDB; drop it so a test
// host doesn't bind stale symbols. (Source is already captured above.)
var outPdb = Path.ChangeExtension(outputDll, ".pdb");
if (File.Exists(outPdb)) File.Delete(outPdb);
```

dnlib makes it fall out for free because **sequence points live on the
`Instruction` itself** (`instr.SequencePoint`), not in a side table keyed by
offset. Original instructions keep their points across insertion; inserted
instructions simply have none. `mod.Write(out, new ModuleWriterOptions(mod){
WritePdb = true })` then emits a valid portable PDB. The spike reopens that PDB
and confirms the mutated method still maps to real source lines.

> **RESOLVED — Cecil does this too; we kept Cecil and just enabled it.** The
> "delete the pdb" comment claimed the rewritten IL "no longer matches" the
> symbols. That was over-cautious: Cecil binds each `SequencePoint` to its
> `Instruction` (we splice via `ILProcessor`) and recomputes sequence-point
> offsets from the final instruction offsets on write, so the points move *with*
> their instructions rather than misaligning. `experiments/E22_CecilSymbols`
> proves it — instrument E15_Target with the production engine, reopen the
> **written** pdb, and **21/21 source lines land on their original opcode**
> (SafeDivide's try/catch/finally lines 40–53 all correct). So
> `CecilInstrumenter` now does `module.Write(out, new WriterParameters {
> WriteSymbols = hasPdb })` instead of deleting the pdb — no dnlib needed. E16
> re-run confirms no regression (baseline GREEN, 30/30 killed, 55/55
> source-mapped, and the instrumented `SampleLib.pdb` is now present).

Why we'd want it:
- **Real line numbers in killed-mutant stack traces** (crash/timeout mutants
  point at the actual source, not `<unknown>`).
- A cleaner story than the current "capture `SourceInfo` before weaving, then
  throw the symbols away" dance — though note that dance already works, so this
  is an upgrade, not a fix.

This is the item the architecture memory explicitly flagged as a thing Cecil
prevents. dnlib removes the blocker.

---

## Pros / cons, grounded in the spike

### Pros of dnlib
1. **Exact-parity, mechanical port.** OpCodes, instruction model, branch/EH
   targets-by-identity, `SimplifyBranches`/`OptimizeBranches` all map 1:1. Risk of
   the swap is low; the spike is ~4 small files.
2. **PDB write through the weave** (above). The concrete new capability.
3. **Richer PE-writer control.** `ModuleWriterOptions` exposes deterministic MVID,
   PE layout, strong-name re-signing, timestamp, and `WritePdb` in one place —
   directly useful for the deterministic-caching / warm-pool ambitions (stamp a
   content-hash MVID so identical instrumented assemblies cache across runs).
4. **Robustness reputation.** dnlib is built for dnSpy to round-trip hostile,
   obfuscated, and spec-corner assemblies that Cecil chokes on. We haven't *needed*
   this (Polly.Core round-trips fine on Cecil), but it's insurance for whatever
   real-world target breaks Cecil later. Portable-PDB read/write is first-class and
   needs no extra package; only *Windows* PDB writing wants
   `Microsoft.DiaSymReader.Native`.
5. **Actively maintained** — 4.5.0 (May 2025), single NuGet package, pure managed.

### Cons / non-wins
1. **Not a performance win.** dnlib builds a full mutable metadata graph exactly
   like Cecil. The "reads are markedly faster/lower-alloc" upside from the earlier
   investigation belongs to **`System.Reflection.Metadata` (SRM)**, not dnlib.
   Switching Cecil→dnlib buys robustness and PDB write, **not** scan speed. (E18
   already showed injection is negligible — ~38 ms for all 1048 Polly.Core mutants —
   so raw library speed isn't the lever anyway.)
2. **API friction, mostly one-time.** Gotchas the spike hit:
   - No `ILProcessor`. Instructions are a plain `IList<Instruction>`; inserts are
     index-based (`_ins.Insert(_ins.IndexOf(target), ni)`). A 6-line `Editor`
     shim restores Cecil's `InsertBefore/After` ergonomics.
   - `ModuleContext` must be built via `new ModuleContext(assemblyResolver)` (not
     `new ModuleContext()` + set the resolver) or `Context.Resolver` stays null and
     `TypeRef.ResolveTypeDef()` **silently returns null** — which quietly dropped
     all 9 LINQ mutants until diagnosed. And the resolver needs the shared-framework
     dir on `PreSearchPaths` to resolve `System.Linq.Enumerable` (Cecil's default
     resolver does this for us).
   - `Name` is `UTF8String`, so `is "MoveNext" or ...` patterns don't compile
     (use `==`), and `Params.Count` on a `MethodSig` excludes `this` (mind arity).
3. **Bigger single dependency.** dnlib is one ~1.5 MB assembly vs Cecil's smaller
   split assemblies. Neither is AOT/trim-friendly; this doesn't move that needle.
4. **Migration cost for real.** The spike proves the *engine* files port cleanly,
   but `SourceMapper.cs`, `CecilInstrumenter.cs`, and the `InstrumentOptions`
   public surface (`Func<TypeDefinition,bool>`) are Cecil-typed and would need
   porting + re-validation on Polly (E17/E19) before it's a true swap.

---

## Recommendation

**Don't swap yet, but keep dnlib staged behind the one thing it's clearly better
at.** The engine already works on Cecil (E15–E20, Polly at 69.4% parity), and
dnlib is a lateral move on everything except symbols and writer control — it does
**not** deliver the read-speed win, which remains an SRM story.

Pull the trigger when a concrete driver lands:
- ~~**We want valid PDBs on woven assemblies**~~ — **DONE on Cecil.** Turned out
  Cecil's `WriteSymbols` aligns correctly through the weave (E22); no dnlib needed.
- **Deterministic-MVID caching** for the warm pool becomes a priority — dnlib's
  `ModuleWriterOptions` is the nicer surface.
- **A real target breaks Cecil's reader/writer** — dnlib's robustness earns its keep.

If/when we do swap, the spike is the template: it's an exact-parity, ~4-file port,
and the only surprises (ModuleContext resolver wiring, index-based inserts,
UTF8String) are now documented above.

> Orthogonal reminder from the earlier investigation: the *read half* could move to
> **SRM** (in-BCL, faster, lower-alloc) independently of what writes the IL. dnlib
> and SRM answer different questions — dnlib = "a more robust Cecil that also writes
> PDBs"; SRM = "own the read path for speed." They can even coexist (SRM read →
> dnlib/Cecil write), the hybrid the Cecil-vs-self-host memo already floated.
