namespace Engine.Tests;

/// <summary>
/// Code that runs under a type initializer and at test time too (#825), on the TypeInitDefault fixture:
/// <c>static readonly Options Default = new()</c> runs Strict's initializer once, under the test that first reads
/// Default, and every test that builds its own Options runs it again. The coverage pass credits the line to those tests
/// alone, and the test that would kill <c>true -&gt; false</c> only reads Default (XenoAtom.CommandLine's
/// <c>CommandConfig.StrictOptionParsing</c>). csc-mutato brackets the type initializer, the runtime marks a hit inside it, and the mutant
/// runs warm first on its covering tests, then goes to a cold full-suite run if it survives them.
/// </summary>
public class TypeInitRoutingTests
{
    private static ProcResult Run(string root, string report, bool on, string history) => Harness.MutateIn(
        root,
        new Dictionary<string, string> { ["MUTATO_TYPE_INIT_FIRST"] = on ? "1" : "0" },
        [
            "--project", Path.Combine(root, "TypeInitDefault", "TypeInitDefault.csproj"),
            "--test-project", Path.Combine(root, "TypeInitDefault.Tests", "TypeInitDefault.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--history", history,
        ]);

    /// <summary>The mutants of the initializer on the line of Options.cs that holds <paramref name="text"/>.</summary>
    private static List<ReportMutant> On(string root, string report, string text)
    {
        var line = Array.FindIndex(
            File.ReadAllLines(Path.Combine(root, "TypeInitDefault", "Options.cs")),
            l => l.Contains(text, StringComparison.Ordinal)) + 1;
        return Harness.ParseReport(report).Where(m => m.File.EndsWith("Options.cs", StringComparison.Ordinal)
            && m.Line == line).ToList();
    }

    /// <summary>
    /// Strict's <c>true -&gt; false</c> is killed, by its cold run; Name's <c>"app"</c>, which the test that built Default
    /// asserts, is killed either way.
    ///
    /// Revert check: the first run, with the routing off (MUTATO_TYPE_INIT_FIRST=0), reads Strict's mutant Survived. That
    /// also keeps the fixture honest: if the test that kills it ever builds Default itself, it is credited, and the test
    /// fails there rather than passing without testing anything. The second run reads the first's history, so a history
    /// that kept the survivor would hand it back unread.
    /// </summary>
    [Test]
    public async Task A_mutant_hit_under_a_type_initializer_is_read_by_the_whole_suite_when_it_survives()
    {
        var root = Harness.CopyFixture("TypeInitDefault", "type-init-default");
        var scratch = Harness.ScratchDir("type-init-default-out");
        var history = Path.Combine(scratch, "history.bin");

        var offReport = Path.Combine(scratch, "off.json");
        var off = Run(root, offReport, on: false, history);
        await Assert.That(off.TimedOut).IsFalse().Because(off.Merged);
        var offStrict = On(root, offReport, "bool Strict");
        await Assert.That(offStrict).Contains(m => m.Replacement == "false" && m.Status == "Survived").Because(
            "the fixture must leave Strict's initializer uncredited to the test that kills it:\n"
            + string.Join("\n", offStrict) + "\n" + off.Merged);

        var report = Path.Combine(scratch, "on.json");
        var r = Run(root, report, on: true, history);
        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        var strict = On(root, report, "bool Strict");
        var name = On(root, report, "string Name");
        var all = string.Join("\n", strict.Concat(name)) + "\n" + r.Merged;
        await Assert.That(strict).Contains(m => m.Replacement == "false").Because(all);
        await Assert.That(strict.All(m => m.Status == "Killed")).IsTrue().Because(
            "Strict's initializer ran under Options' type initializer, so the tests reading Default cover it:\n" + all);
        await Assert.That(name.Count).IsGreaterThan(0).Because(all);
        await Assert.That(name.All(m => m.Status == "Killed")).IsTrue().Because(all);
        await Assert.That(r.StdOut).Contains("type initializer").Because(all);
    }
}
