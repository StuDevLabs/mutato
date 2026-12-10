namespace TUnitClassSelection;

// Seed's mutant runs cold (a `.cctor` mutant): a bare `dotnet exec` of TUnit's runner, told which classes to run by a
// tree filter. Only a nested test class reads Seed, so the mutant is killed only when that filter reaches it.
public static class Calc
{
    public static readonly int Seed = 10 + 5;

    public static int Add(int a, int b) => a + b;
}
