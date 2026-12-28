using Agent.Tests.SetUpShapes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mutato.Cli;

namespace Agent.Tests
{
    /// <summary>
    /// The set-up a test assembly declares is read from its metadata (this assembly declares the shapes below), and a
    /// test that carried it is credited to the tests the set-up belongs to.
    /// </summary>
    public class SetUpCarriersTests
    {
        private const string Shapes = "Agent.Tests.SetUpShapes.";

        private static SetUpDeclarations Declared() =>
            SetUpDeclarations.Read(typeof(SetUpCarriersTests).Assembly.Location)!;

        [Test]
        public async Task Class_set_up_is_read_on_the_class_and_on_every_class_derived_from_it()
        {
            var declared = Declared();

            await Assert.That(declared.HasClassSetUp(Shapes + nameof(MSTestClass))).IsTrue();
            await Assert.That(declared.HasClassSetUp(Shapes + nameof(TUnitClass))).IsTrue();
            await Assert.That(declared.HasClassSetUp(Shapes + nameof(DerivedFromTUnitClass))).IsTrue();
            await Assert.That(declared.HasClassSetUp(Shapes + nameof(DerivedFromGeneric))).IsTrue();
            await Assert.That(declared.HasClassSetUp(Shapes + nameof(NoSetUp))).IsFalse();
            await Assert.That(declared.HasClassSetUp(null)).IsFalse();
        }

        [Test]
        [Arguments(Shapes + "Outer+Inner")]
        [Arguments(Shapes + "Outer.Inner")]
        [Arguments(Shapes + "GenericBase`1")]
        [Arguments(Shapes + "GenericBase<int>")]
        [Arguments(Shapes + "GenericBase`1[[System.Int32, System.Private.CoreLib]]")]
        public async Task A_class_is_matched_however_a_host_spells_it(string className) =>
            await Assert.That(Declared().HasClassSetUp(className)).IsTrue();

        [Test]
        public async Task Assembly_set_up_is_read_from_any_class()
        {
            var declared = Declared();

            await Assert.That(declared.Assembly).IsTrue();
            await Assert.That(declared.EveryClass).IsFalse();
        }

        [Test]
        public async Task An_assembly_with_no_set_up_reads_as_none() =>
            await Assert.That(SetUpDeclarations.Read(typeof(SetUpCarriers).Assembly.Location)).IsNull();

        [Test]
        public async Task The_first_test_of_a_class_is_credited_to_every_test_of_the_class_and_outside_any_test()
        {
            var carriers = new SetUpCarriers(Declared());
            var cls = Shapes + nameof(MSTestClass);
            var other = Shapes + nameof(NoSetUp);
            foreach (var (uid, className) in new[] { ("a", cls), ("b", cls), ("x", other), ("c", cls) })
            {
                carriers.Started(uid, className);
                carriers.Finished(uid);
            }

            await Assert.That(carriers.Credit(Set("a"))).IsEquivalentTo(new[] { "a", "b", "c", "*" });
            await Assert.That(carriers.Credit(Set("b", "x"))).IsEquivalentTo(new[] { "b", "x" });
        }

        [Test]
        public async Task What_a_carrier_reached_only_off_its_flow_is_credited_as_reached_that_way()
        {
            var carriers = new SetUpCarriers(Declared());
            var cls = Shapes + nameof(MSTestClass);
            foreach (var uid in new[] { "a", "b", "c" })
            {
                carriers.Started(uid, cls);
                carriers.Finished(uid);
            }

            // b reached it on its own flow; c only gets what a's set-up did.
            await Assert.That(carriers.Credit(Set("a", "b", "~", "~a")))
                .IsEquivalentTo(new[] { "a", "b", "c", "*", "~", "~a", "~c" });
            await Assert.That(carriers.Credit(Set("a", "~"))).IsEquivalentTo(new[] { "a", "b", "c", "*", "~" });
        }

        [Test]
        public async Task Each_class_has_its_own_first_test()
        {
            var carriers = new SetUpCarriers(Declared());
            foreach (var (uid, className) in new[]
            {
                ("a", Shapes + nameof(MSTestClass)),
                ("t", Shapes + nameof(TUnitClass)),
                ("u", Shapes + nameof(TUnitClass)),
                ("b", Shapes + nameof(MSTestClass)),
            })
            {
                carriers.Started(uid, className);
                carriers.Finished(uid);
            }

            await Assert.That(carriers.Credit(Set("t"))).IsEquivalentTo(new[] { "t", "u" });
            await Assert.That(carriers.Credit(Set("u"))).IsEquivalentTo(new[] { "u" });
        }

        [Test]
        public async Task Tests_started_before_the_first_of_their_class_finished_all_carry_its_set_up()
        {
            // Side by side, the class's set-up runs inside whichever of them reaches it first.
            var carriers = new SetUpCarriers(Declared());
            var cls = Shapes + nameof(MSTestClass);
            carriers.Started("a", cls);
            carriers.Started("b", cls);
            carriers.Finished("b");
            carriers.Started("c", cls);
            carriers.Finished("a");
            carriers.Finished("c");

            await Assert.That(carriers.Credit(Set("b"))).IsEquivalentTo(new[] { "a", "b", "c", "*" });
            await Assert.That(carriers.Credit(Set("c"))).IsEquivalentTo(new[] { "c" });
        }

        [Test]
        public async Task A_carrier_s_declared_size_counts_for_every_test_its_set_up_is_credited_to()
        {
            var carriers = new SetUpCarriers(Declared());
            var cls = Shapes + nameof(MSTestClass);
            foreach (var uid in new[] { "a", "b" })
            {
                carriers.Started(uid, cls);
                carriers.Finished(uid);
            }

            var envelopes = carriers.Envelopes(new Dictionary<string, double> { ["a"] = 10, ["b"] = 3 });

            await Assert.That(envelopes["b"]).IsEqualTo(10);
            await Assert.That(envelopes.ContainsKey("*")).IsFalse();
        }

        [Test]
        public async Task The_sink_reports_each_start_and_finish_with_its_class()
        {
            var carriers = new SetUpCarriers(Declared());
            var sink = new RunSink { SetUp = carriers };
            var cls = Shapes + nameof(MSTestClass);

            sink.CaseStarting("a", "A", cls);
            sink.CaseFinished("a");
            sink.CaseStarting("b", "B", cls);
            sink.CaseFinished("b");

            await Assert.That(carriers.Credit(Set("a"))).IsEquivalentTo(new[] { "a", "b", "*" });
        }

        [Test]
        public async Task A_test_skipped_without_starting_ends_no_carrier_s_window()
        {
            // A host reports a skip as a finish with no start; the run's first real test still carries its set-up.
            var carriers = new SetUpCarriers(Declared());
            var cls = Shapes + nameof(MSTestClass);
            carriers.Finished("skipped");
            carriers.Started("a", cls);
            carriers.Finished("a");

            await Assert.That(carriers.Credit(Set("a"))).IsEquivalentTo(new[] { "a", "*" });
        }

        [Test]
        public async Task Each_scope_s_allowance_is_its_slowest_carrier_s_time()
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var carriers = new SetUpCarriers(Declared(), clock);
            var cls = Shapes + nameof(MSTestClass);
            carriers.Started("a", cls);
            clock.Advance(TimeSpan.FromMilliseconds(3000));
            carriers.Finished("a");
            carriers.Started("b", cls);
            clock.Advance(TimeSpan.FromMilliseconds(5000));
            carriers.Finished("b");

            await Assert.That(carriers.AllowanceLines()).IsEquivalentTo(new[]
            {
                "S\t*\t3000.0",
                $"S\t{cls}\t3000.0",
                $"T\ta\t{cls}",
                $"T\tb\t{cls}",
            });
        }

        private static HashSet<string> Set(params string[] ids) => new(ids, StringComparer.Ordinal);
    }
}

namespace Agent.Tests.SetUpShapes
{
    public class MSTestClass
    {
        [ClassInitialize]
        public static void Before()
        {
        }
    }

    public static class MSTestAssembly
    {
        [AssemblyInitialize]
        public static void Before()
        {
        }
    }

    public class TUnitClass
    {
        [Before(Class)]
        public static void Before()
        {
        }
    }

    public class DerivedFromTUnitClass : TUnitClass;

    public class GenericBase<T>
    {
        [ClassInitialize]
        public static void Before()
        {
        }
    }

    public class DerivedFromGeneric : GenericBase<int>;

    public class Outer
    {
        public class Inner : MSTestClass;
    }

    public class NoSetUp;
}

// MSTest's attributes, matched by name: the scan reads names, not types.
namespace Microsoft.VisualStudio.TestTools.UnitTesting
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class ClassInitializeAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class AssemblyInitializeAttribute : Attribute;
}
