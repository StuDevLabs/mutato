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
        Assert.True(rows.Count(m => m.Mutator == "Arithmetic") >= 2,
            "expected >= 2 Arithmetic mutants in the [LoggerMessage] file, got:\n" + string.Join("\n", rows));
        // The LogSent(total) call statement (the generated partial's own invocation).
        Assert.Contains(rows, m => m.Mutator == "BlockRemoval");
        // IsLowerWord: s.Length > 0 && Lower().IsMatch(s) beside the [GeneratedRegex].
        Assert.Contains(rows, m => m.Mutator == "Comparison");
        Assert.Contains(rows, m => m.Mutator == "Logical");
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
        Assert.True(rows.Count(m => m.Mutator == "Equality") >= 2,
            "expected >= 2 Equality mutants in the nullable-guarded file, got:\n" + string.Join("\n", rows));
        // The dereference AFTER the guard — exactly where CS8602 fires under schemata.
        Assert.Contains(rows, m => m.Mutator == "Arithmetic" && m.Replacement == "s.Length - 1");
        Assert.Contains(rows, m => m.Mutator == "Logical");
    }
}
