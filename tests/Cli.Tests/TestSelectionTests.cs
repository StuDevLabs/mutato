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

        await Assert.That(TestSelection.From("*Csv*", null)!.TUnitTreeFilter(classes))
            .IsEqualTo("/*/*/(CsvTests)/*");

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
        await Assert.That(TestSelection.From("*Fast*", null)!.TUnitTreeFilter(nested))
            .IsEqualTo("/*/*/(FastTests)|(FastTests+Payload)/*");
        await Assert.That(TestSelection.From("Inner", null)!.TUnitTreeFilter(nested))
            .IsEqualTo("/*/*/(Generic+Inner)/*");

        // Both namespaces selected, and the left-out class shares a name with a selected one in a selected namespace:
        // no tree filter runs exactly this, so it is refused rather than over-run.
        await Assert.That(() => TestSelection.From("App.Tests.CsvTests,MiscTests", null)!.TUnitTreeFilter(
                ["App.Tests.CsvTests", "App.Other.CsvTests", "App.Other.MiscTests"]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Tunit_cold_filter_spells_leaving_classes_out_as_their_negation_when_that_is_shorter()
    {
        // A large suite with one class left out: the filter names the one, not the thousands kept, so it stays far
        // below the size Linux allows one argument (MAX_ARG_STRLEN, 128 KiB).
        var classes = Enumerable.Range(0, 5000).Select(
                i => $"App.Tests.Observability.Feature{i}.SomeLongishTestClassName{i}")
            .Append("App.Tests.SweeperStateAllocationTests").ToList();
        await Assert.That(TestSelection.From(null, "App.Tests.SweeperStateAllocationTests")!.TUnitTreeFilter(classes))
            .IsEqualTo("/*/*/(*)&(!SweeperStateAllocationTests)/*");

        string[] nested = [
            "App.Tests.FastTests",
            "App.Tests.FastTests+Payload",
            "App.Tests.SlowTests",
            "App.Tests.SlowTests+Payload",
            "App.Tests.Generic`1+Inner",
        ];
        await Assert.That(TestSelection.From(null, "*Slow*")!.TUnitTreeFilter(nested))
            .IsEqualTo("/*/*/(*)&(!SlowTests)&(!SlowTests+Payload)/*");

        // A left-out class shares its name with a kept one in another namespace: negating the name would leave both
        // out, so the kept classes are listed, the namespace separating them.
        string[] clash = ["App.Tests.CsvTests", "App.Other.CsvTests", "App.Other.MiscTests", "App.Other.JsonTests"];
        await Assert.That(TestSelection.From(null, "App.Tests.CsvTests")!.TUnitTreeFilter(clash))
            .IsEqualTo("/*/(App.Other)/(CsvTests)|(JsonTests)|(MiscTests)/*");

        // Everything selected by a pattern: nothing to leave out.
        await Assert.That(TestSelection.From("App.*", null)!.TUnitTreeFilter(clash)).IsEqualTo("/*/*/*/*");

        // Shorter is counted in the bytes the command line holds: names in a script of 3-byte characters, short in
        // UTF-16, are long there.
        var wide = Enumerable.Range(0, 6000).Select(i => $"App.Tests.Keep{i:D5}")
            .Concat(Enumerable.Range(0, 2000).Select(i => $"App.Tests.{new string('汉', 20)}{i:D5}")).ToList();
        await Assert.That(TestSelection.From("Keep*", null)!.TUnitTreeFilter(wide)).StartsWith("/*/*/(Keep00000)|");
    }

    [Test]
    public async Task Tunit_cold_filter_escapes_what_it_would_read_as_its_own_in_a_class_name()
    {
        // An F# class may be named ``A|B``: unescaped, the filter would read A or B. Checked on TUnit 1.95.10.
        string[] classes = ["App.Tests.A", "App.Tests.B", "App.Tests.A|B", "App.Tests.A!B"];
        await Assert.That(TestSelection.From(null, "App.Tests.A|B")!.TUnitTreeFilter(classes))
            .IsEqualTo(@"/*/*/(*)&(!A\|B)/*");
        await Assert.That(TestSelection.From("App.Tests.A|B,App.Tests.A!B", null)!.TUnitTreeFilter(classes))
            .IsEqualTo(@"/*/*/(A\!B)|(A\|B)/*");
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

    private static readonly KeyValuePair<string, string>[] NoTraits = [];

    private static TestSelection Excluding(string? tests = null, string? categories = null, string? classes = null,
        string? include = null) => TestSelection.From(include, classes, tests, categories)!;

    [Test]
    [Arguments("ParserTests.Reads", "Lib.Tests.ParserTests", "Reads", true)]
    [Arguments("Lib.Tests.ParserTests.Reads", "Lib.Tests.ParserTests", "Reads", true)]
    [Arguments("Lib.Tests.Outer.Inner.Reads", "Lib.Tests.Outer+Inner", "Reads", true)]
    [Arguments("Lib.Tests.Outer+Inner.Reads", "Lib.Tests.Outer+Inner", "Reads", true)]
    [Arguments("GenericTests.Reads", "Lib.Tests.GenericTests`1", "Reads", true)]
    [Arguments("Reads", "Lib.Tests.ParserTests", "Reads", true)]
    [Arguments("Read*", "Lib.Tests.ParserTests", "Reads", true)]
    [Arguments("ParserTests.*", "Lib.Tests.ParserTests", "Reads", true)]
    [Arguments("ParserTests", "Lib.Tests.ParserTests", "Reads", false)]
    [Arguments("Tests.ParserTests.Reads", "Lib.Tests.ParserTests", "Reads", false)]
    [Arguments("ParserTests.Read", "Lib.Tests.ParserTests", "Reads", false)]
    [Arguments("ParserTests.reads", "Lib.Tests.ParserTests", "Reads", false)]
    [Arguments("ParserTests.reads (a+b) fast", "Lib.Tests.ParserTests", "reads (a+b) fast", true)]
    [Arguments("ParserTests.Reads", null, "Reads", false)]
    [Arguments("Reads", null, "Reads", true)]
    [Arguments("Reads", "Lib.Tests.ParserTests", null, false)]
    public async Task A_left_out_test_is_named_by_its_class_and_method(string pattern, string? cls, string? method,
        bool leftOut)
    {
        var selection = Excluding(tests: pattern);
        await Assert.That(selection.ByClass).IsFalse();
        await Assert.That(selection.Matches(cls, method, NoTraits)).IsEqualTo(!leftOut);
        await Assert.That(selection.Matches(cls)).IsTrue();
    }

    [Test]
    [Arguments("Slow", "Category", "slow", true)]
    [Arguments("Category=Slow", "category", "Slow", true)]
    [Arguments("Slow", "Kind", "Slow", false)]
    [Arguments("Kind=Net", "Kind", "Net", true)]
    [Arguments("Kind=Net", "Category", "Net", false)]
    [Arguments("Slow", "Category", "SlowTests", false)]
    public async Task A_category_is_a_trait_the_framework_reports(string category, string name, string value,
        bool leftOut)
    {
        await Assert.That(Excluding(categories: category).Matches("A", "M", [new(name, value), new("Other", "x")]))
            .IsEqualTo(!leftOut);
    }

    [Test]
    public async Task Test_exclusions_travel_with_the_selection()
    {
        var a = Excluding("A.One, B.Two", "Slow,Category=slow,Kind=Net", "C");
        await Assert.That(a.Describe())
            .IsEqualTo("--exclude-test-class C --exclude-test A.One,B.Two --exclude-test-category Slow,Kind=Net");
        await Assert.That(a.WorkerArgs()).IsEquivalentTo(new[]
        {
            "--exclude-test-class",
            "C",
            "--exclude-test",
            "A.One,B.Two",
            "--exclude-test-category",
            "Slow,Kind=Net",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The same tests in another order or case of category are the same selection; others are not.
        await Assert.That(Excluding("B.Two,A.One", "kind=Net,slow", "C").Key()).IsEqualTo(a.Key());
        await Assert.That(Excluding("A.One", "Slow,Kind=Net", "C").Key()).IsNotEqualTo(a.Key());
        await Assert.That(Excluding("A.One,B.Two", "Slow", "C").Key()).IsNotEqualTo(a.Key());
        await Assert.That(Excluding(classes: "C").Key()).IsEqualTo("!C");
    }

    private static readonly TestCandidates Candidates = new(["P.A", "P.B", "Q.Outer+C"],
        () => [new("P.A", "One"), new("P.A", "Two"), new("P.B", "Three"), new("Q.Outer+C", "Four")]);

    [Test]
    public async Task Xunit_args_leave_out_methods_and_traits_beside_the_classes()
    {
        var selection = Excluding("One,Outer.C.Four,B.Three", "Slow,Kind=Net", classes: "B");
        // B is left out whole, so its method needs no naming.
        await Assert.That(selection.XunitArgs(Candidates, new Version(3, 2))).IsEquivalentTo(new[]
        {
            "-class-",
            "P.B",
            "-method-",
            "P.A.One",
            "-trait-",
            "Category=Slow",
            "-trait-",
            "Kind=Net",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Excluding("A.One", "Slow").XunitArgs(Candidates, new Version(1, 1))).IsEquivalentTo(
            new[] { "-nomethod", "P.A.One", "-notrait", "Category=Slow" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Excluding("One,Two", "Slow").XunitMtpArgs(Candidates)).IsEquivalentTo(
            new[] { "--filter-not-method", "P.A.One", "P.A.Two", "--filter-not-trait", "Category=Slow" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Mstest_filter_escapes_what_it_would_read_as_an_operator()
    {
        await Assert.That(Excluding("A.One", "Long (Running),Kind=Net").MSTestFilter(Candidates)).IsEqualTo(
            @"FullyQualifiedName!=P.A.One&TestCategory!=Long \(Running\)&Kind!=Net");
        await Assert.That(Excluding(categories: "Slow", include: "P.A").MSTestFilter(Candidates))
            .IsEqualTo("(ClassName=P.A)&TestCategory!=Slow");
        await Assert.That(Excluding("Missing").MSTestFilter(Candidates)).IsNull();
    }

    [Test]
    [Arguments("One", null, "/*/*/*/(*)&(!One)")]
    [Arguments("One,Two", "Slow", "/*/*/*/(*[Category!=Slow])&(!One)&(!Two)")]
    [Arguments(null, "Slow,a/b=c", @"/*/*/*/*[(Category!=Slow)&(a\/b!=c)]")]
    public async Task Tunit_filter_narrows_the_method_segment(string? tests, string? categories, string filter)
    {
        await Assert.That(Excluding(tests, categories).TUnitTreeFilter(Candidates)).IsEqualTo(filter);
    }

    [Test]
    public async Task Tunit_filter_refuses_to_leave_out_a_name_a_kept_test_shares()
    {
        var shared = new TestCandidates(["P.A", "P.B"], () => [new("P.A", "One"), new("P.B", "One")]);
        await Assert.That(() => Excluding("A.One").TUnitTreeFilter(shared)).Throws<InvalidOperationException>()
            .WithMessageContaining("keeps another of that name in P.B");
        // Fine once both go, or the other's class does.
        await Assert.That(Excluding("One").TUnitTreeFilter(shared)).EndsWith("(!One)");
        await Assert.That(Excluding("A.One", classes: "B").TUnitTreeFilter(shared)).EndsWith("(!One)");
    }

    [Test]
    public async Task Candidate_methods_include_inherited_ones_under_the_class_that_runs_them()
    {
        var tests = TestCandidates.Of(typeof(TestSelectionTests).Assembly.Location);
        await Assert.That(tests.Methods).Contains(new TestMethod(typeof(TestSelectionTests).FullName!,
            nameof(Candidate_methods_include_inherited_ones_under_the_class_that_runs_them)));
        await Assert.That(tests.Methods).Contains(new TestMethod(typeof(InheritingSample).FullName!, "Marked"));
        await Assert.That(tests.Methods.Any(t => t.Method is "Unmarked" or "Helper" or "AsyncHelper")).IsFalse();

        await Assert.That(Excluding("InheritingSample.Marked,InheritingSample.Unmarked,Marked,Nope*")
            .UnmatchedTests(tests.Methods)).IsEquivalentTo(new[] { "InheritingSample.Unmarked", "Nope*" });
    }

    [Test]
    public async Task A_category_the_assembly_never_mentions_is_told_apart()
    {
        var dll = typeof(TestSelectionTests).Assembly.Location;
        await Assert.That(TestCandidates.Mentions(dll, TestCategory.Parse("sample-CATEGORY"))).IsTrue();
        await Assert.That(TestCandidates.Mentions(dll, TestCategory.Parse(Guid.NewGuid().ToString()))).IsFalse();
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MarkerAttribute(string name) : Attribute
    {
        public string Name => name;
    }

    public abstract class GenericSampleBase<T>
    {
        [Marker("Sample-Category")]
        public void Marked() => _ = typeof(T);

        public void Unmarked() => _ = typeof(T);

        [Obsolete("A helper: .NET's own attributes mark no test.")]
        public void Helper() => _ = typeof(T);

        public async Task AsyncHelper() => await Task.Yield();
    }

    public class InheritingSample : GenericSampleBase<int>;
}
