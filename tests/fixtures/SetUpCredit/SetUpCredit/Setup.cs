namespace SetUpCredit;

// Code only class or assembly set-up runs. Each test class's first test checks nothing; a later one checks what the
// set-up built.
public static class Setup
{
    public static string ClassLevel() => "class_ref";

    public static string AssemblyLevel() => "asm_ref";

    // Run by class set-up, read by no test.
    public static bool Unread() => true;
}
