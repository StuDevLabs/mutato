using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SetUpCredit.MSTest;

[TestClass]
public class AssemblyHooks
{
    public static string? Value;

    [AssemblyInitialize]
    public static void Before(TestContext _) => Value = Setup.AssemblyLevel();
}

[TestClass]
public class ClassTests
{
    private static string? value;
    private static bool unread;

    [ClassInitialize]
    public static void Before(TestContext _)
    {
        value = Setup.ClassLevel();
        unread = Setup.Unread();
    }

    [TestMethod]
    public void A_runs_first() => Assert.AreEqual(1, 1);

    [TestMethod]
    public void B_checks_class() => Assert.AreEqual("class_ref", value);

    [TestMethod]
    public void C_checks_assembly() => Assert.AreEqual("asm_ref", AssemblyHooks.Value);
}

// Slow class set-up, when the engine test asks for it: it runs inside whichever of the class's tests runs first, and
// must not read as that test overstaying its budget.
[TestClass]
public class SlowSetUpTests
{
    [ClassInitialize]
    public static void StartSlowly(TestContext _)
    {
        if (Environment.GetEnvironmentVariable("SETUP_CREDIT_SLOW") == "1")
        {
            Thread.Sleep(3000);
        }
    }

    [TestMethod]
    public void First() => Assert.AreEqual(4, 2 + 2);

    // Passes under every mutant of Twice: what survives must read Survived.
    [TestMethod]
    public void TwiceZero() => Assert.AreEqual(0, Calc.Twice(0));
}
