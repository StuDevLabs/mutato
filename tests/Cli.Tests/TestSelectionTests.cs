using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The test selection: which classes' tests a run uses, decided by mutato from each host's discovery, and
/// handed to a bare cold exec only as the exact class names it resolved to.
/// </summary>
public class TestSelectionTests
{
    [Test]
    public async Task No_patterns_select_everything_and_are_no_selection()
    {
        await Assert.That(TestSelection.From((string?)null, null)).IsNull();
        await Assert.That(TestSelection.From(" , ", "")).IsNull();
    }

    [Test]
    [Arguments("MyLib.Tests.ParserTests", "MyLib.Tests.ParserTests", true)]
    [Arguments("ParserTests", "MyLib.Tests.ParserTests", true)]
    [Arguments("Tests.ParserTests", "MyLib.Tests.ParserTests", false)]
    [Arguments("MyLib.Tests.*", "MyLib.Tests.ParserTests", true)]
    [Arguments("MyLib.Tests.*", "MyLib.Tests.Deep.ParserTests", true)]
    [Arguments("MyLib.Tests.*", "MyLib.TestsExtra.ParserTests", false)]
    [Arguments("*EndToEnd*", "MyLib.Tests.EndToEndTests", true)]
    [Arguments("*EndToEnd*", "MyLib.EndToEnd.CliTests", true)]
    [Arguments("*EndToEnd*", "MyLib.Tests.ParserTests", false)]
    [Arguments("*Tests", "MyLib.Tests.ParserTests", true)]
    [Arguments("Parser*", "MyLib.Tests.ParserTests", true)]
    [Arguments("parsertests", "MyLib.Tests.ParserTests", false)]
    [Arguments("MyLib.Tests.Outer+Inner", "MyLib.Tests.Outer+Inner", true)]
    [Arguments("MyLib.Tests.Outer.Inner", "MyLib.Tests.Outer+Inner", true)]
    [Arguments("Inner", "MyLib.Tests.Outer+Inner", true)]
    [Arguments("Outer", "MyLib.Tests.Outer+Inner", false)]
    // A generic class by its declared name, however a host spells its arity or type arguments.
    [Arguments("GenFixture", "MyLib.Tests.GenFixture`1", true)]
    [Arguments("MyLib.Tests.GenFixture", "MyLib.Tests.GenFixture<Int32>", true)]
    [Arguments("GenFixture", "MyLib.Tests.GenFixture`1[[System.Int32, System.Private.CoreLib]]", true)]
    [Arguments("Inner", "MyLib.Tests.Outer`1+Inner", true)]
    // A class by its type, without the constructor data a host may print after it, on either side.
    [Arguments("SlowTests", "MyLib.Tests.SlowTests(SharedFixture)", true)]
    [Arguments("SlowTests(SharedFixture)", "MyLib.Tests.SlowTests", true)]
    [Arguments("MyLib.Tests.SlowTests", "MyLib.Tests.SlowTests(\"a.b\", 1)", true)]
    [Arguments("*Slow*", "MyLib.Tests.FastTests(SlowFixture)", false)]
    public async Task A_pattern_matches_a_full_name_and_a_dotless_one_the_bare_name(
        string pattern,
        string cls,
        bool matches)
    {
        await Assert.That(TestSelection.From(pattern, null)!.Matches(cls)).IsEqualTo(matches);
        await Assert.That(TestSelection.From(null, pattern)!.Matches(cls)).IsEqualTo(!matches);
    }

    [Test]
    public async Task Include_is_any_of_and_exclude_wins()
    {
        var s = TestSelection.From("CsvFormatterTests, JsonFormatterTests,MyLib.Slow.*", "*Flaky*")!;
        await Assert.That(s.Include).IsEquivalentTo(new[]
        {
            "CsvFormatterTests",
            "JsonFormatterTests",
            "MyLib.Slow.*"
        });
        await Assert.That(s.Matches("MyLib.Tests.CsvFormatterTests")).IsTrue();
        await Assert.That(s.Matches("MyLib.Tests.JsonFormatterTests")).IsTrue();
        await Assert.That(s.Matches("MyLib.Slow.BigTests")).IsTrue();
        await Assert.That(s.Matches("MyLib.Slow.FlakyTests")).IsFalse();
        await Assert.That(s.Matches("MyLib.Tests.XmlFormatterTests")).IsFalse();
    }

    [Test]
    public async Task Repeated_flags_and_commas_read_the_same()
    {
        var a = TestSelection.From(["A", "B,C"], ["D"])!;
        var b = TestSelection.From("A,B,C", "D")!;
        await Assert.That(a.Include).IsEquivalentTo(b.Include);
        await Assert.That(a.Exclude).IsEquivalentTo(b.Exclude);
        await Assert.That(a.Describe()).IsEqualTo("--test-class A,B,C --exclude-test-class D");
        await Assert.That(a.WorkerArgs().ToArray())
            .IsEquivalentTo(new[] { "--test-class", "A,B,C", "--exclude-test-class", "D" });
    }

    /// <summary>A comma in the constructor data or type arguments a pattern spells is the name's own, so a pattern
    /// copied from a host's class name stays one pattern, and draws no "matches no test class" warning for a piece of
    /// it.</summary>
    [Test]
    public async Task A_comma_inside_brackets_or_quotes_is_no_separator()
    {
        var s = TestSelection.From(
            "Fixture<Int32, String>, Other",
            "SlowTests(SharedFixture, OtherFixture),Rows(\"a,b)\", 1),Last")!;
        await Assert.That(s.Include).IsEquivalentTo(new[] { "Fixture<Int32, String>", "Other" });
        await Assert.That(s.Exclude)
            .IsEquivalentTo(new[] { "SlowTests(SharedFixture, OtherFixture)", "Rows(\"a,b)\", 1)", "Last" });
        await Assert.That(s.Unmatched([
            "App.Tests.Fixture`2", "App.Tests.Other", "App.Tests.SlowTests", "App.Tests.Rows", "App.Tests.Last",
        ])).IsEmpty();
        // The worker re-reads the joined lists into the same patterns.
        var worker = s.WorkerArgs().ToArray();
        var again = TestSelection.From(worker[1], worker[3])!;
        await Assert.That(again.Key()).IsEqualTo(s.Key());
    }

    [Test]
    public async Task A_test_whose_class_is_unknown_is_in_only_an_exclude_only_selection()
    {
        await Assert.That(TestSelection.From(null, "X")!.Matches(null)).IsTrue();
        await Assert.That(TestSelection.From("X", null)!.Matches(null)).IsFalse();
    }

    [Test]
    [Arguments("Ns.Class.Method", "Ns.Class")]
    [Arguments("Ns.Fixture(1).Method(\"a.b\")", "Ns.Fixture")]
    [Arguments("Ns.Outer+Inner.Method", "Ns.Outer+Inner")]
    // A quoted argument's parentheses (and an escaped quote) aren't the name's.
    [Arguments("Ns.SlowTests(\"(\").Test", "Ns.SlowTests")]
    [Arguments("Ns.SlowTests(\"a\\\")(\").Test(')')", "Ns.SlowTests")]
    [Arguments("Method", null)]
    public async Task A_vstest_name_gives_its_class(string fqn, string? cls)
    {
        await Assert.That(TestSelection.ClassOfQualifiedName(fqn)).IsEqualTo(cls);
    }

    [Test]
    public async Task A_vstest_case_names_its_class_by_the_adapters_managed_type_when_it_has_one()
    {
        // NUnit puts a custom test name with dots into the fully qualified name; its ManagedType is still the class.
        var managedType = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestProperty.Register(
            "TestCase.ManagedType", "ManagedType", typeof(string),
            typeof(Microsoft.VisualStudio.TestPlatform.ObjectModel.TestCase));
        var custom = new Microsoft.VisualStudio.TestPlatform.ObjectModel.TestCase(
            "Ns.Fixture.Named.With.Dots", new Uri("executor://nunit"), "tests.dll");
        custom.SetPropertyValue(managedType, "Ns.Fixture");
        await Assert.That(
            Mutato.VsTestDriver.VsTestDriver.ClassOf(custom, TestSelection.ClassOfQualifiedName)).IsEqualTo(
            "Ns.Fixture");

        var plain = new Microsoft.VisualStudio.TestPlatform.ObjectModel.TestCase(
            "Ns.Fixture.Method", new Uri("executor://other"), "tests.dll");
        await Assert.That(
            Mutato.VsTestDriver.VsTestDriver.ClassOf(plain, TestSelection.ClassOfQualifiedName)).IsEqualTo(
            "Ns.Fixture");
    }

    [Test]
    public async Task Xunit_cold_args_name_exact_classes_and_take_the_shorter_list()
    {
        string[] classes = [
            "App.Tests.CsvTests",
            "App.Tests.JsonTests",
            "App.Tests.EndToEndTests",
            "App.Tests.Helpers"
        ];

        // One class out of four: -class- is the shorter spelling, from xUnit v3 2.0 on.
        var exclude = TestSelection.From(null, "EndToEndTests")!;
        await Assert.That(exclude.XunitClassArgs(classes, new Version(3, 2, 2)))
            .IsEquivalentTo(new[] { "-class-", "App.Tests.EndToEndTests" });
        await Assert.That(exclude.XunitClassArgs(classes, new Version(1, 0, 0)))
            .IsEquivalentTo(new[]
            {
                "-class",
                "App.Tests.CsvTests",
                "-class",
                "App.Tests.JsonTests",
                "-class",
                "App.Tests.Helpers"
            });
        await Assert.That(exclude.XunitClassArgs(classes, null))
            .IsEquivalentTo(new[]
            {
                "-class",
                "App.Tests.CsvTests",
                "-class",
                "App.Tests.JsonTests",
                "-class",
                "App.Tests.Helpers"
            });

        // A wildcard never reaches xUnit, which only takes one at the ends of a name.
        var include = TestSelection.From("App.*.CsvTests,App.*.JsonTests", null)!;
        await Assert.That(include.XunitClassArgs(classes, new Version(3, 2, 2)))
            .IsEquivalentTo(new[] { "-class", "App.Tests.CsvTests", "-class", "App.Tests.JsonTests" });

        // Nothing selected runs nothing, never everything.
        var none = TestSelection.From("Nope", null)!;
        var args = none.XunitClassArgs(classes, new Version(3, 2, 2));
        await Assert.That(args.Length).IsEqualTo(2);
        await Assert.That(args[0]).IsEqualTo("-class");
        await Assert.That(classes).DoesNotContain(args[1]);
    }

    [Test]
    public async Task Xunit_mtp_args_name_exact_classes_in_the_adapters_spelling()
    {
        string[] classes = ["App.Tests.CsvTests", "App.Tests.JsonTests", "App.Tests.EndToEndTests"];
        await Assert.That(TestSelection.From(null, "*EndToEnd*")!.XunitMtpClassArgs(classes))
            .IsEquivalentTo(new[] { "--filter-not-class", "App.Tests.EndToEndTests" });
        await Assert.That(TestSelection.From("CsvTests", null)!.XunitMtpClassArgs(classes))
            .IsEquivalentTo(new[] { "--filter-class", "App.Tests.CsvTests" });
        await Assert.That(TestSelection.From("App.*", null)!.XunitMtpClassArgs(classes)).IsEmpty();
        await Assert.That(TestSelection.From("Nope", null)!.XunitMtpClassArgs(classes)[0]).IsEqualTo("--filter-class");
    }

    [Test]
    public async Task Tunit_cold_filter_lists_bare_names_and_adds_namespaces_only_to_separate_a_clash()
    {
        string[] classes = [
            "App.Tests.CsvTests",
            "App.Tests.EndToEndTests",
            "App.Other.CsvTests",
            "App.Other.MiscTests"
        ];

        await Assert.That(TestSelection.From(null, "*EndToEnd*")!.TUnitTreeFilter(classes))
            .IsEqualTo("/*/*/(CsvTests)|(MiscTests)/*");

        // TUnit names a generic class's segment by its declared name, without metadata's arity.
        await Assert.That(TestSelection.From("GenFixture", null)!.TUnitTreeFilter([
                "App.Tests.GenFixture`1",
                "App.Tests.CsvTests"
            ]))
            .IsEqualTo("/*/*/(GenFixture)/*");

        // App.Other.CsvTests shares a bare name with the selected App.Tests.CsvTests: the namespace separates them.
        await Assert.That(TestSelection.From("App.Tests.*", "*EndToEnd*")!.TUnitTreeFilter(classes))
            .IsEqualTo("/*/(App.Tests)/(CsvTests)/*");

        // TUnit names a nested class by its nesting, so an inner name repeated under two outer classes is no clash.
        string[] nested = [
            "App.Tests.FastTests",
            "App.Tests.FastTests+Payload",
            "App.Tests.SlowTests",
            "App.Tests.SlowTests+Payload",
            "App.Tests.Generic`1+Inner",
        ];
        await Assert.That(TestSelection.From(null, "*Slow*")!.TUnitTreeFilter(nested))
            .IsEqualTo("/*/*/(FastTests)|(FastTests+Payload)|(Generic+Inner)/*");
        await Assert.That(TestSelection.From("Inner", null)!.TUnitTreeFilter(nested))
            .IsEqualTo("/*/*/(Generic+Inner)/*");

        // Both namespaces selected, and the left-out class shares a name with a selected one in a selected namespace:
        // no tree filter runs exactly this, so it is refused rather than over-run.
        await Assert.That(() => TestSelection.From("App.Tests.CsvTests,MiscTests", null)!.TUnitTreeFilter(
                ["App.Tests.CsvTests", "App.Other.CsvTests", "App.Other.MiscTests"]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Candidate_classes_are_read_from_metadata_with_nesting_and_without_generated_types()
    {
        var classes = TestSelection.CandidateClasses(typeof(TestSelectionTests).Assembly.Location);
        await Assert.That(classes).Contains("Cli.Tests.TestSelectionTests");
        await Assert.That(classes).Contains("Cli.Tests.TestSelectionTests+NestedFixture");
        await Assert.That(classes).DoesNotContain("Cli.Tests.TestSelectionTests+AbstractFixture");
        await Assert.That(classes.Any(c => c.Contains('<'))).IsFalse();
    }

    public class NestedFixture;

    public abstract class AbstractFixture;

    /// <summary>A pattern no class in the run's test assemblies matches is named, so a typo, or a TUnit test id given
    /// as a class (as a slow-test hint names them), doesn't go unnoticed: an exclude that matches nothing leaves nothing
    /// out, and runs without a word otherwise.</summary>
    [Test]
    public async Task The_patterns_that_match_no_class_are_named_as_the_flags_spell_them()
    {
        var classes = new[] { "NCalc.Tests.MultiThreadTests", "NCalc.Tests.ParserTests" };
        var selection = TestSelection.From(
            "ParserTests,Lexer*",
            "NCalc.Tests.MultiThreadTests.1.1.Should_Reuse_Compiled_Expressions_In_Multi_Threaded_Mode.1.1,*Thread*")!;

        await Assert.That(selection.Unmatched(classes)).IsEquivalentTo(new[]
        {
            "--test-class Lexer*",
            "--exclude-test-class NCalc.Tests.MultiThreadTests.1.1.Should_Reuse_Compiled_Expressions_In_Multi_Threaded_Mode.1.1",
        });
        await Assert.That(TestSelection.From("*Tests", "MultiThreadTests")!.Unmatched(classes)).IsEmpty();
        // A class named with the constructor data TUnit prints after it is still that class.
        await Assert.That(TestSelection.From(null, "MultiThreadTests(SharedFixture)")!.Unmatched(classes)).IsEmpty();
    }
}
