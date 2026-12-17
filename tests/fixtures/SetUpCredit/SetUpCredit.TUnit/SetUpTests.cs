using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace SetUpCredit.TUnit;

public static class AssemblyHooks
{
    public static string? Value;

    [Before(Assembly)]
    public static void Before() => Value = Setup.AssemblyLevel();
}

// TUnit runs class and assembly hooks inside the first test that needs them, after that test is reported started.
[NotInParallel]
public class ClassTests
{
    private static string? value;
    private static bool unread;

    [Before(Class)]
    public static void Before()
    {
        value = Setup.ClassLevel();
        unread = Setup.Unread();
    }

    [Test, NotInParallel(Order = 1)]
    public async Task A_runs_first() => await Assert.That(1).IsEqualTo(1);

    [Test, NotInParallel(Order = 2)]
    public async Task B_checks_class() => await Assert.That(value).IsEqualTo("class_ref");

    [Test, NotInParallel(Order = 3)]
    public async Task C_checks_assembly() => await Assert.That(AssemblyHooks.Value).IsEqualTo("asm_ref");
}
