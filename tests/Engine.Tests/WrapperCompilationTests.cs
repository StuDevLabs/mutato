namespace Engine.Tests;

/// <summary>
/// Wrapper compilation environment fixtures: the analysis + backstop compilations
/// must see the SAME program the real csc compiles (generator output present) and
/// judge REAL errors only (warnaserror/nullable projects keep their mutants and the
/// real, /warn:0-patched build still compiles). Both pre-fix failure modes were the
/// same symptom: a silent whole-file revert -> 0 mutants where there should be many.
/// </summary>
public class GeneratedPartialsTests
{
    [Fact]
    public void Generator_backed_files_keep_their_mutants()
    {
        var (_, report) = Parity.Check("GeneratedPartials",
            "GeneratedPartials/GeneratedPartials.csproj",
            "GeneratedPartials.Tests/GeneratedPartials.Tests.csproj",
            baselineOnly: false);

        var rows = report!;
        // Send: a + b, total * 2. Phantom CS8795s would have reverted the file to zero.
        Assert.True(rows.Count(m => m.Mutato == "Arithmetic") >= 2,
            "expected >= 2 Arithmetic mutants in the [LoggerMessage] file, got:\n" + string.Join("\n", rows));
        // The LogSent(total) call statement (the generated partial's own invocation).
        Assert.Contains(rows, m => m.Mutato == "BlockRemoval");
        // IsLowerWord: s.Length > 0 && Lower().IsMatch(s) beside the [GeneratedRegex].
        Assert.Contains(rows, m => m.Mutato == "Comparison");
        Assert.Contains(rows, m => m.Mutato == "Logical");
    }
}

public class WarnAsErrorTests
{
    [Fact]
    public void Warnaserror_nullable_project_keeps_mutants_and_still_compiles()
    {
        var (_, report) = Parity.Check("WarnAsError",
            "WarnAsError/WarnAsError.csproj",
            "WarnAsError.Tests/WarnAsError.Tests.csproj",
            baselineOnly: false);

        var rows = report!;
        // The null guards themselves (s == null, s.Length == 0).
        Assert.True(rows.Count(m => m.Mutato == "Equality") >= 2,
            "expected >= 2 Equality mutants in the nullable-guarded file, got:\n" + string.Join("\n", rows));
        // The dereference AFTER the guard — exactly where CS8602 fires under schemata.
        Assert.Contains(rows, m => m.Mutato == "Arithmetic" && m.Replacement == "s.Length - 1");
        Assert.Contains(rows, m => m.Mutato == "Logical");
    }
}

public class EmptyLoopBodyTests
{
    [Fact]
    public void Empty_loop_body_survives_the_guard_rewrite_under_a_no_empty_statement_analyzer()
    {
        // Two layered fixes, one fixture. The project SUPPRESSES Meziantou MA0037 in its
        // .editorconfig (severity = none), so the original brace-less `for (…) ;` builds clean;
        // but csc-mutato rewrites into a temp dir OUTSIDE the tree, where that path-scoped
        // suppression no longer matches — so (RE-2) the instrument compile must disable analyzer
        // diagnostics globally, else MA0037 fires at its default and fails the build, reverting
        // the whole file to zero mutants (the SuperLinq FillForward/FillBackward failure). The
        // loop-guard also (RE-1) no longer re-emits the original bare `;`. Either fix alone keeps
        // this green; both are load-bearing on other shapes.
        var (_, report) = Parity.Check("EmptyLoopBody",
            "EmptyLoopBody/EmptyLoopBody.csproj",
            "EmptyLoopBody.Tests/EmptyLoopBody.Tests.csproj",
            baselineOnly: false);

        var rows = report!;
        // The mutants live ON the empty-bodied loops (the `<` comparisons and the `&&`).
        // A reverted file would surface here as zero of them.
        Assert.True(rows.Count(m => m.Mutato == "Comparison") >= 2,
            "expected >= 2 Comparison mutants on the empty-bodied loops, got:\n" + string.Join("\n", rows));
        Assert.Contains(rows, m => m.Mutato == "Logical");
    }
}
