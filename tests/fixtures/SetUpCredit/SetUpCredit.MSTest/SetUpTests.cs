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
