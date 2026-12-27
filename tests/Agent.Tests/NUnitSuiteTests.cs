using Mutato.Cli;

namespace Agent.Tests;

/// <summary>
/// The NUnit host's reading of NUnit's own XML: which explored cases a run may select, the ids that stay
/// the same in every worker, and the filter it hands back. Pinned against hand-written <c>ExploreTests</c> output,
/// no NUnit loaded; the end-to-end runs are in Engine.Tests (NUnitHostTests).
/// </summary>
public class NUnitSuiteTests
{
    // The shape NUnit's ExploreTests returns, cut down: an assembly, a namespace, fixtures, a parameterized method.
    private const string Explored = """
        <test-run>
        <test-suite type="Assembly" id="0-1009" name="T.dll" fullname="/x/T.dll" runstate="Runnable" testcasecount="7">
          <properties><property name="_PID" value="1" /></properties>
          <test-suite type="TestSuite" id="0-1010" name="T" fullname="T" runstate="Runnable" testcasecount="7">
            <test-suite type="TestFixture" id="0-1000" name="CalcTests" fullname="T.CalcTests" classname="T.CalcTests" runstate="Runnable" testcasecount="5">
              <test-case id="0-1001" name="Adds" fullname="T.CalcTests.Adds" methodname="Adds" classname="T.CalcTests" runstate="Runnable" seed="1" />
              <test-suite type="ParameterizedMethod" id="0-1004" name="Rows" fullname="T.CalcTests.Rows" classname="T.CalcTests" runstate="Runnable" testcasecount="2">
                <test-case id="0-1002" name="Rows(1)" fullname="T.CalcTests.Rows(1)" methodname="Rows" classname="T.CalcTests" runstate="Runnable" seed="2" />
                <test-case id="0-1003" name="Rows(1)" fullname="T.CalcTests.Rows(1)" methodname="Rows" classname="T.CalcTests" runstate="Runnable" seed="3" />
              </test-suite>
              <test-case id="0-1005" name="Slow" fullname="T.CalcTests.Slow" methodname="Slow" classname="T.CalcTests" runstate="Explicit" seed="4">
                <properties><property name="_SKIPREASON" value="manual" /></properties>
              </test-case>
              <test-case id="0-1006" name="Ignored" fullname="T.CalcTests.Ignored" methodname="Ignored" classname="T.CalcTests" runstate="Ignored" seed="5" />
            </test-suite>
            <test-suite type="TestFixture" id="0-1007" name="ManualTests" fullname="T.ManualTests" classname="T.ManualTests" runstate="Explicit" testcasecount="1">
              <test-case id="0-1008" name="Runs" fullname="T.ManualTests.Runs" methodname="Runs" classname="T.ManualTests" runstate="Runnable" seed="6" />
            </test-suite>
            <test-suite type="TestFixture" id="0-1011" name="Empty" fullname="T.Empty" classname="T.Empty" runstate="Runnable" testcasecount="0" />
            <test-suite type="TestFixture" id="0-1012" name="OtherTests" fullname="T.OtherTests" classname="T.OtherTests" runstate="Runnable" testcasecount="1">
              <test-case id="0-1013" name="Works" fullname="T.OtherTests.Works" methodname="Works" classname="T.OtherTests" runstate="Runnable" seed="7" />
            </test-suite>
          </test-suite>
        </test-suite>
        </test-run>
        """;

    [Test]
    public async Task Explicit_cases_and_cases_under_an_explicit_fixture_are_left_out()
    {
        // NUnit runs an explicit test only when a filter names it, and the full pass names none: it can never
        // cover a mutant, and a run that selects by id must not start running it. Ignored cases stay (they report
        // a skip, as under the adapter); an empty fixture closes without unbalancing the explicit stack.
        var ids = NUnitSuite.Explore(Explored, selection: null).Select(c => c.Id).ToArray();
        await Assert.That(ids).IsEquivalentTo(new[] { "0-1001", "0-1002", "0-1003", "0-1006", "0-1013" });
    }

    [Test]
    public async Task Uids_hash_the_full_name_and_number_the_repeats()
    {
        var cases = NUnitSuite.Explore(Explored, selection: null);
        var rows = cases.Where(c => c.FullName == "T.CalcTests.Rows(1)").ToArray();
        await Assert.That(rows.Length).IsEqualTo(2);
        // Two rows with the same arguments share a full name; the second is told apart by its place, not by
        // NUnit's id, which numbers tests as they load and so shifts with any data source before it.
        await Assert.That(rows[0].Uid).IsEqualTo(NUnitSuite.UidOf("T.CalcTests.Rows(1)", 1));
        await Assert.That(rows[1].Uid).IsEqualTo(NUnitSuite.UidOf("T.CalcTests.Rows(1)", 2));
        await Assert.That(rows[0].Uid).IsNotEqualTo(rows[1].Uid);
        // Hex only, so a name with tabs or spaces can't split the worker protocol's lines.
        await Assert.That(cases.All(c => c.Uid.Length == 32 && c.Uid.All(Uri.IsHexDigit))).IsTrue();
        await Assert.That(cases.Single(c => c.Id == "0-1001")).IsEqualTo(
            new NUnitCase("0-1001", NUnitSuite.UidOf("T.CalcTests.Adds", 1), "Adds", "T.CalcTests.Adds", "T.CalcTests"));
    }

    [Test]
    public async Task A_name_ending_in_a_line_break_and_a_number_is_not_another_rows_repeat()
    {
        // NUnit lets a row name itself, line breaks and all: "Row\n2" is a name of its own, not Row's second.
        await Assert.That(NUnitSuite.UidOf("T.C.Row\n2", 1)).IsNotEqualTo(NUnitSuite.UidOf("T.C.Row", 2));
    }

    [Test]
    public async Task A_selection_keeps_its_classes_without_renumbering_the_rest()
    {
        var all = NUnitSuite.Explore(Explored, selection: null);
        var other = NUnitSuite.Explore(Explored, TestSelection.From(null, "T.CalcTests")!);
        await Assert.That(other.Select(c => c.Id).ToArray()).IsEquivalentTo(new[] { "0-1013" });
        // The same test has the same uid whatever the selection, so a coverage pass and a rerun agree.
        await Assert.That(other[0].Uid).IsEqualTo(all.Single(c => c.Id == "0-1013").Uid);
    }

    [Test]
    public async Task A_selection_reaches_NUnits_load_by_metadata_name_and_generics_both_ways()
    {
        string[] candidates = ["T.CalcTests", "T.Outer+Inner", "T.Fixture`1", "T.Fixture`1+Nested`2", "T.TailTests"];
        // NUnit 3.14 finds a generic fixture by its metadata name, 4.x and 5.x only by the name cut at its first
        // backtick, which for one nested in a generic is the outer class's: LOAD carries both, since a name NUnit
        // can't match drops the fixture's tests from the run.
        await Assert.That(NUnitSuite.LoadNames(TestSelection.From(null, "T.TailTests")!, candidates)).IsEquivalentTo(
            new[]
            {
                "T.CalcTests",
                "T.Outer+Inner",
                "T.Fixture`1",
                "T.Fixture",
                "T.Fixture`1+Nested`2",
                "T.Fixture"
            });
        await Assert.That(NUnitSuite.LoadNames(TestSelection.From("Inner", null)!, candidates))
            .IsEquivalentTo(new[] { "T.Outer+Inner" });
        // Nothing selected: empty, and the host loads nothing rather than hand NUnit an empty LOAD (which builds all).
        await Assert.That(NUnitSuite.LoadNames(TestSelection.From("Nope", null)!, candidates)).IsEmpty();
    }

    [Test]
    public async Task An_inherited_test_belongs_to_the_fixture_that_runs_it()
    {
        // NUnit names an inherited test's declaring class in its classname (checked on 3.14, 4.6 and 5.0), and its
        // fixture in its full name: a selection by the fixture keeps it, and it is reported under the fixture.
        const string inherited = """
            <test-run>
            <test-suite type="Assembly" id="0-1004" name="T.dll" fullname="/x/T.dll" runstate="Runnable" testcasecount="2">
              <test-suite type="TestSuite" id="0-1003" name="T" fullname="T" runstate="Runnable" testcasecount="2">
                <test-suite type="TestFixture" id="0-1000" name="DerivedTests" fullname="T.DerivedTests" classname="T.DerivedTests" runstate="Runnable" testcasecount="2">
                  <test-case id="0-1001" name="Adds" fullname="T.DerivedTests.Adds" methodname="Adds" classname="T.BaseTests" runstate="Runnable" seed="1" />
                  <test-case id="0-1002" name="Own" fullname="T.DerivedTests.Own" methodname="Own" classname="T.DerivedTests" runstate="Runnable" seed="2" />
                </test-suite>
              </test-suite>
            </test-suite>
            </test-run>
            """;
        var selected = NUnitSuite.Explore(inherited, TestSelection.From("T.DerivedTests", null));
        await Assert.That(selected.Select(c => c.Id).ToArray()).IsEquivalentTo(new[] { "0-1001", "0-1002" });
        await Assert.That(selected.All(c => c.ClassName == "T.DerivedTests")).IsTrue();
        await Assert.That(NUnitSuite.Explore(inherited, TestSelection.From("T.BaseTests", null))).IsEmpty();
    }

    [Test]
    public async Task The_filter_is_an_or_of_ids_with_markup_escaped()
    {
        await Assert.That(NUnitSuite.FilterOf(["0-1001", "0-1002"]))
            .IsEqualTo("<filter><or><id>0-1001</id><id>0-1002</id></or></filter>");
        await Assert.That(NUnitSuite.FilterOf(["a<b&c"])).IsEqualTo("<filter><or><id>a&lt;b&amp;c</id></or></filter>");
    }

    [Test]
    public async Task A_category_leaves_out_its_own_tests_and_never_an_explicit_tests_neighbours()
    {
        const string xml = """
            <test-suite type="Assembly"><properties><property name="Category" value="All" /></properties>
              <test-suite type="TestFixture" classname="T.A">
                <test-case id="1" fullname="T.A.Manual" methodname="Manual" classname="T.A" runstate="Explicit">
                  <properties><property name="Category" value="Slow" /></properties></test-case>
                <test-case id="2" fullname="T.A.Plain" methodname="Plain" classname="T.A" runstate="Runnable" />
                <test-case id="3" fullname="T.A.Heavy" methodname="Heavy" classname="T.A" runstate="Runnable">
                  <properties><property name="Category" value="Slow" /></properties></test-case>
              </test-suite>
              <test-suite type="TestFixture" classname="T.B">
                <properties><property name="Category" value="Slow" /></properties>
                <test-case id="4" fullname="T.B.Plain" methodname="Plain" classname="T.B" runstate="Runnable" />
              </test-suite>
              <test-case id="5" fullname="T.C.Last" methodname="Last" classname="T.C" runstate="Runnable" />
            </test-suite>
            """;

        string[] Ids(string? tests, string? categories) =>
            [.. NUnitSuite.Explore(xml, TestSelection.From(null, null, tests, categories)).Select(c => c.Id)];

        await Assert.That(Ids(null, "slow")).IsEquivalentTo(new[] { "2", "5" });
        await Assert.That(Ids("A.Plain", null)).IsEquivalentTo(new[] { "3", "4", "5" });
        await Assert.That(Ids(null, "All")).IsEmpty();
    }
}
