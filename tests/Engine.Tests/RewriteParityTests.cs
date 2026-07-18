namespace Engine.Tests;

/// <summary>
/// Pure-rewrite fixtures: statement schemata shape (dangling else), out-var scope,
/// LINQ swap arity/type edges. Each pins one of the csc-mutato fixes from 1e130f0 —
/// bugs that CHANGED INACTIVE BEHAVIOUR or silently dropped mutants.
/// </summary>
public class BracelessIfElseTests
{
    [Test]
    public async Task Baseline_parity_holds_and_statement_schemata_still_engage()
    {
        // The strict invariant-A shape, including the --baseline-only contract.
        await Parity.Check("BracelessIfElse",
            "BracelessIfElse/BracelessIfElse.csproj",
            "BracelessIfElse.Tests/BracelessIfElse.Tests.csproj",
            baselineOnly: true);

        // Full sweep: the brace-less statements must still CARRY their statement-family
        // mutants (a rewriter that dodged the construct instead of emitting blocks would
        // pass parity while silently losing the operators).
        var (_, report) = await Parity.Check("BracelessIfElse",
            "BracelessIfElse/BracelessIfElse.csproj",
            "BracelessIfElse.Tests/BracelessIfElse.Tests.csproj",
            baselineOnly: false);

        var rows = report!;
        // Register (then + else), Bucket (3 branches), UseOnce (using body) = 6 void-call removals.
        await Assert.That(rows.Count(m => m.Mutato == "BlockRemoval") >= 6).IsTrue().Because(
            "expected >= 6 BlockRemoval mutants in brace-less statement positions, got:\n" + string.Join("\n", rows));
        // Balance (+=, -=), SumTo (+=) compound assignments; Advance's i++ statement.
        await Assert.That(rows.Count(m => m.Mutato == "Assignment") >= 3).IsTrue().Because(
            "expected >= 3 Assignment mutants, got:\n" + string.Join("\n", rows));
        await Assert.That(rows).Contains(m => m.Mutato == "Update");
    }
}

public class OutVarCallTests
{
    [Test]
    public async Task No_removal_mutant_for_out_var_statements_and_file_keeps_its_mutants()
    {
        // No backstop: the rewriter must not OFFER the removal in the first place —
        // with the net up, a regression would be silently pruned (or silently revert
        // the file) instead of failing loudly here.
        var (_, report) = await Parity.Check("OutVarCall",
            "OutVarCall/OutVarCall.csproj",
            "OutVarCall.Tests/OutVarCall.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        // `Seed(out var x);` statements: offering removal would shrink x's scope (CS0103).
        await Assert.That(rows).DoesNotContain(m => m.Mutato == "BlockRemoval");
        // The file must KEEP its other mutants — the pre-fix failure mode was an
        // unattributable CS0103 reverting the whole file (0 mutants left).
        await Assert.That(rows).Contains(m => m.Mutato == "Arithmetic" && m.Replacement == "x - 1");
        await Assert.That(rows).Contains(m => m.Mutato == "Assignment" && m.Replacement == "y -= 1;");
        await Assert.That(rows).Contains(m => m.Mutato == "Arithmetic" && m.Replacement == "y / 2");
    }
}

public class DataTableTests
{
    [Test]
    public async Task Static_and_readonly_typed_tables_collapse_to_one_hom_others_stay_per_element()
    {
        // No backstop: a gate regression (collapsing a mutable local, or failing to
        // collapse a read-only-typed one) must surface here, not vanish into a prune.
        var (_, report) = await Parity.Check("DataTable",
            "DataTable/DataTable.csproj",
            "DataTable.Tests/DataTable.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        // Four DATA contexts collapse to one HOM each: the static HashSet reference table,
        // the IReadOnlyList<int> local, the ReadOnlySpan<char> local, and the static
        // Dictionary<string, Schema> `{ [k] = new(...) }` lookup table (A3 dictionary form).
        await Assert.That(rows.Count(m => m.Mutato == "DataTable")).IsEqualTo(4);
        // The bare `var table = new[]{ "aa",… }` local (mutable string[]) and the
        // sub-threshold static `string[] Small` must NOT collapse — every entry keeps
        // its own String mutant (10 + 3 = 13 "" replacements). The dictionary's ~12 value
        // literals ("boolean", "uuid", …) must add NONE — exactly 13 total pins the collapse
        // (a regression that failed to collapse the dictionary would push this well past 13).
        await Assert.That(rows.Count(m => m.Mutato == "String" && m.Replacement == "\"\"")).IsEqualTo(13);
    }
}

public class LinqEdgesTests
{
    [Test]
    public async Task Sibling_swaps_respect_arity_and_result_type()
    {
        // No backstop, same reason as OutVarCall: an arity regression must surface as
        // a failed build here, not vanish into the backstop's prune.
        var (_, report) = await Parity.Check("LinqEdges",
            "LinqEdges/LinqEdges.csproj",
            "LinqEdges.Tests/LinqEdges.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        var linq = rows.Where(m => m.Mutato == "Linq").ToList();
        // Predicate-less Any() has no All() sibling (would be CS1501).
        await Assert.That(linq).DoesNotContain(m => m.Replacement.Contains("xs.All()"));
        // Count() offers no swap at all (LongCount changes the result type -> distant CS0266/CS1503).
        await Assert.That(rows).DoesNotContain(m => m.Replacement.Contains("LongCount"));
        // Predicated swaps must still be offered.
        await Assert.That(linq).Contains(m => m.Replacement.Contains("xs.All(x => x > 0)"));
        await Assert.That(linq).Contains(m => m.Replacement.Contains("xs.Last(x => x > 10)"));
        // And the file kept its non-LINQ mutants (no whole-file revert).
        await Assert.That(rows).Contains(m => m.Mutato == "String");
        await Assert.That(rows).Contains(m => m.Mutato == "Comparison");
    }
}

public class GenericTypeFilterTests
{
    [Test]
    public async Task Bare_type_filter_scopes_a_generic_type_and_excludes_siblings()
    {
        // The declaring-type name a --filter matches against is a Roslyn display string,
        // so a generic type reads as "GenericTypeFilter.Box<T>". A bare filter must strip
        // the arity and match it — before the fix, EVERY mutant in a generic type was
        // silently dropped (ZLinq-style generic-struct operator libraries were unfilterable).
        var (_, report) = await Parity.Check("GenericTypeFilter",
            "GenericTypeFilter/GenericTypeFilter.csproj",
            "GenericTypeFilter.Tests/GenericTypeFilter.Tests.csproj",
            baselineOnly: false,
            env: null,
            "--filter", "GenericTypeFilter.Box");

        var rows = report!;
        // The generic type is now reachable (the whole point — was 0 rows before the fix)…
        await Assert.That(rows).Contains(m => m.File.EndsWith("Box.cs") && m.Mutato == "Comparison");
        await Assert.That(rows).Contains(m => m.File.EndsWith("Box.cs") && m.Mutato == "Arithmetic");
        // …and the filter still scopes: the non-generic sibling in Plain.cs is excluded
        // (a match-all regression — e.g. stripping generics off both sides too aggressively
        // — would let Plain.Double's Arithmetic mutant leak in here).
        await Assert.That(rows).DoesNotContain(m => m.File.EndsWith("Plain.cs"));
    }
}

public class CompoundSwapGateTests
{
    [Test]
    public async Task Compound_swap_is_type_gated_to_operands_where_the_swapped_operator_compiles()
    {
        // No backstop, same reason as OutVarCall/LinqEdges: the swap must not be OFFERED on
        // non-numeric operands. With the net up a regression would be silently pruned (or
        // revert the whole file); with it down the CE mutant fails the instrumented build and
        // surfaces loudly here. This is the default-on ~8% CE source from the #96 audit.
        var (_, report) = await Parity.Check("CompoundSwapGate",
            "CompoundSwapGate/CompoundSwapGate.csproj",
            "CompoundSwapGate.Tests/CompoundSwapGate.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        // The numeric `n += 1` still yields its swap — the gate must not over-fire.
        await Assert.That(rows).Contains(m => m.Mutato == "Assignment" && m.Replacement == "n -= 1;");
        // …and it is the ONLY compound swap: `s += "x"` (string concat -> CS0019) and
        // `acc += 5` (operator + but no operator - -> CS0019) are both suppressed. Exactly
        // one Assignment mutant pins both directions — a gate that let either CE case through
        // would push this above 1 (and, backstop-off, break the build).
        await Assert.That(rows.Count(m => m.Mutato == "Assignment")).IsEqualTo(1);
        // The file keeps its valid non-swap mutants (no whole-file revert): the `"x"` string
        // literal is still mutated where its own operator swap was correctly declined.
        await Assert.That(rows).Contains(m => m.Mutato == "String" && m.Replacement == "\"\"");
    }
}

public class GotoCaseConstSlotTests
{
    [Test]
    public async Task Numeric_literal_in_a_goto_case_target_is_not_mutated_but_ordinary_literals_are()
    {
        // No backstop, same reason as CompoundSwapGate: the numeric-literal operator must not
        // OFFER a Sel() schema in the `goto case <const>;` target — a compile-time-constant
        // slot where a runtime switch is CS0150. With the net up a regression would be silently
        // pruned (or revert the whole file); with it down the CE mutant fails the instrumented
        // build and surfaces loudly here. This is the opt-in `--numeric-literals` const-slot
        // hole from the #96/#97 audit (G-96b/G-97).
        var (_, report) = await Parity.Check("GotoCaseConstSlot",
            "GotoCaseConstSlot/GotoCaseConstSlot.csproj",
            "GotoCaseConstSlot.Tests/GotoCaseConstSlot.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string>
            {
                ["CSC_MUT_NUMERIC"] = "1",
                ["CSC_MUT_NO_BACKSTOP"] = "1",
            });

        var rows = report!;
        // The ordinary-slot `bump = 100` literal still yields both Literal mutants — the gate
        // must not over-fire and suppress every literal in the method.
        await Assert.That(rows).Contains(m => m.Mutato == "Literal" && m.Replacement == "101");
        await Assert.That(rows).Contains(m => m.Mutato == "Literal" && m.Replacement == "99");
        // …and the `goto case 5;` target is NOT mutated: its only Literal replacements would be
        // "6" / "4" (5±1), the CS0150 leak. A gate that missed the goto-case arm would offer
        // them (and, backstop-off, break the build).
        await Assert.That(rows).DoesNotContain(m => m.Mutato == "Literal" && m.Replacement is "6" or "4");
    }
}

public class CeProbeSentinelTests
{
    // The CeProbe fixture (docs/wayfinder/CE-NOISE-AUDIT.md, #99) puts one source file per
    // classic compile-error class — compound swap, literal-in-constant-slot, ROR/AOR on
    // string/ref operands, and constructs mutato has NO operator for. It was a MANUAL audit
    // asset; this promotes it to a CI sentinel (#109, G-99D).
    //
    // The sweep runs the whole operator set over the probe with the BACKSTOP OFF under each
    // config — default, --numeric-literals, --data-detail. Parity.Check demands a green
    // baseline, and with the net down ANY emitted compile-error mutant fails the instrumented
    // build (or, for the const-slot CS0150, cascades a whole method away) — so a green run IS
    // the "zero CE" assertion, per config. The catalog assertions then pin that the probe is
    // LIVE (operators actually fired, not silently emitting nothing) and that the two shipped
    // gates stay closed: G-96a (compound-swap type-gate, default-on) and G-96b (goto-case /
    // const-slot literal guard, --numeric-literals). Either hole re-regressing fails CI here.
    [Test]
    [Arguments("default")]
    [Arguments("numeric-literals")]
    [Arguments("data-detail")]
    public async Task No_operator_emits_a_compile_error_mutant_under_any_config(string config)
    {
        var env = new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" };
        switch (config)
        {
            case "numeric-literals":
                env["CSC_MUT_NUMERIC"] = "1";
                break;
            case "data-detail":
                env["CSC_MUT_DATA_DETAIL"] = "1";
                break;
        }

        var (_, report) = await Parity.Check("CeProbe",
            "CeProbe/CeProbe.csproj",
            "CeProbe.Tests/CeProbe.Tests.csproj",
            baselineOnly: false,
            env: env);

        var rows = report!;
        // The operator set actually fired: a run that silently emitted nothing would also be
        // "zero CE" and pass the green-baseline check — rule that out.
        await Assert.That(rows).IsNotEmpty();

        // G-96a — compound-assignment swap is type-gated. The numeric `n += 3` still swaps to
        // `n -= 3;` (the gate must not over-fire), but no swap is offered on a string operand
        // (`s += "x"` -> `s -= "x"` is CS0019). Backstop-off, a regression would break the
        // build; the explicit rows keep the failure legible.
        await Assert.That(rows).Contains(m => m.Mutato == "Assignment" && m.Replacement == "n -= 3;");
        await Assert.That(rows).DoesNotContain(m => m.Mutato == "Assignment" && m.Replacement.Contains('"'));

        // ROR/AOR type-gating: the string/reference `==`/`!=` operands (TypeGating lines 9/11/13)
        // yield ONLY equality negation, never a relational/arithmetic mutant (CS0019); the numeric
        // control on line 15 still carries its Comparison mutants.
        await Assert.That(rows).DoesNotContain(m => m.File.EndsWith("TypeGating.cs")
            && m.Line is 9 or 11 or 13 && m.Mutato is "Comparison" or "Arithmetic");
        await Assert.That(rows).Contains(m => m.File.EndsWith("TypeGating.cs") && m.Line == 15 && m.Mutato == "Comparison");

        // No-operator classes (struct ctor->null, is->is-not, async return-retype) are avoided at
        // EMISSION, not merely caught by the backstop: NoOperator.cs only ever carries numeric
        // Literal mutants (in its ordinary return slots), never a CE-class operator, in any config.
        await Assert.That(rows).DoesNotContain(m => m.File.EndsWith("NoOperator.cs") && m.Mutato != "Literal");

        if (config == "numeric-literals")
        {
            // G-96b / const-slot guard: numeric-literal mutation fires in the ordinary return slot
            // (`Attributed() => 42`, line 38) but in NO constant-required slot in ConstContext.cs —
            // the const field, the `case` / `goto case` labels, and the default parameter are all
            // suppressed. A leak there is CS0150/CS0133/CS1736, i.e. (backstop-off) a build break.
            await Assert.That(rows).Contains(m => m.File.EndsWith("ConstContext.cs") && m.Mutato == "Literal" && m.Line == 38);
            await Assert.That(rows).DoesNotContain(m => m.File.EndsWith("ConstContext.cs") && m.Mutato == "Literal" && m.Line != 38);
        }
    }
}

public class IQueryableEscapeTests
{
    [Test]
    public async Task Query_syntax_over_iqueryable_is_not_mutated_but_over_ienumerable_it_is()
    {
        // No backstop, AND the escape is not a compile error the backstop could catch anyway:
        // a Sel() schema injected into an IQueryable query clause lands in the expression tree
        // the provider must translate -> a runtime NotSupportedException that poisons the very
        // baseline (Parity.Check's instrumented re-run would throw, failing loudly here). The
        // guard (InExpressionTree extended to IQueryable-sourced query syntax) is what keeps
        // this green. This is the G-99C / #99 escape, reproduced by StrictQueryable (a provider
        // that translates a known vocabulary and rejects untranslatable CLR calls, like EF).
        var (_, report) = await Parity.Check("IQueryableEscape",
            "IqEscape/IqEscape.csproj",
            "IqEscape.Tests/IqEscape.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        // The two methods carry byte-identical `where x.A == x.B` clauses (lines 16 and 22).
        // The guard must suppress ONLY the IQueryable one: exactly one `==`->`!=` mutant, and
        // it is the IEnumerable clause on line 22 — NOT the IQueryable clause on line 16.
        var eq = rows.Where(m => m.Mutato == "Equality" && m.Replacement == "x.A != x.B").ToList();
        await Assert.That(eq).HasSingleItem();
        await Assert.That(eq[0].Line).IsEqualTo(22);
        await Assert.That(rows).DoesNotContain(m => m.Line == 16);
    }
}

public class InputEdgeTests
{
    // Per-file rewrite isolation (#101 / G-101). The rewrite/analysis phase is the one place
    // hand-written visitors walk arbitrary user syntax, and it had NO per-file boundary: a throw
    // in one file's rewrite unwound to the top-level catch, dropped the WHOLE project to
    // original-source passthrough, wrote no catalog, and the orchestrator turned the empty catalog
    // into exit 1 with no report — one bad file aborting the whole run. The fix WARNs + skips the
    // offending file (leaving it unmutated) and carries on. Fault injected via CSC_MUT_FAULT_FILE.
    [Test]
    public async Task A_rewrite_fault_in_one_file_is_isolated_and_the_run_still_reports()
    {
        var log = Path.Combine(Harness.ScratchDir("inputedge-fault"), "csc.log");
        // Backstop off: this is a rewrite-phase throw, a different path from the compile backstop —
        // with the net down the boundary is the only thing keeping the run alive, so a regression
        // (throw unwinds to passthrough -> empty catalog -> exit 1, no report) fails loudly here.
        var (_, report) = await Parity.Check("InputEdge",
            "InputEdge/InputEdge.csproj",
            "InputEdge.Tests/InputEdge.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string>
            {
                ["CSC_MUT_FAULT_FILE"] = "Edges.cs",
                ["CSC_MUT_LOG"] = log,
                ["CSC_MUT_NO_BACKSTOP"] = "1",
            });

        // Parity.Check already asserts exit 0/2, a green baseline, and that a report exists — i.e.
        // the run did NOT abort. Now pin the isolation itself.
        var rows = report!;
        // The faulted file contributes NO mutants (skipped, not partially / orphan-emitted)…
        await Assert.That(rows).DoesNotContain(m => m.File == "Edges.cs");
        // …while its sibling Ordinary.cs is fully mutated — the fault didn't take its neighbours.
        await Assert.That(rows).Contains(m => m.File == "Ordinary.cs" && m.Mutato == "Arithmetic");
        await Assert.That(rows).Contains(m => m.File == "Ordinary.cs" && m.Mutato == "Comparison");
        // …and the skip surfaces as a WARN naming the file, never a silent drop.
        await Assert.That(File.ReadAllText(log)).Contains("rewrite skipped Edges.cs");
    }

    // Belt-and-braces: with no fault injected, the C#-14 edge shapes in Edges.cs (interpolated
    // string in a literal slot; the `field`/lambda-modifier shapes are N/A by construction) flow
    // through the rewrite untouched — the run reports, Ordinary.cs is mutated, and NO file is
    // skipped on a fault. A visitor that started throwing on one of these shapes would regress
    // here as either an aborted run (Parity.Check) or a "rewrite skipped" line.
    [Test]
    public async Task Named_csharp14_edges_flow_through_the_rewrite_without_a_fault()
    {
        var log = Path.Combine(Harness.ScratchDir("inputedge-clean"), "csc.log");
        var (_, report) = await Parity.Check("InputEdge",
            "InputEdge/InputEdge.csproj",
            "InputEdge.Tests/InputEdge.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string>
            {
                ["CSC_MUT_LOG"] = log,
                ["CSC_MUT_NO_BACKSTOP"] = "1",
            });

        var rows = report!;
        await Assert.That(rows).Contains(m => m.File == "Ordinary.cs");
        await Assert.That(File.ReadAllText(log)).DoesNotContain("rewrite skipped");
    }
}
