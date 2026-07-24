namespace TUnitPropertyInjection;

// One mutable method so the fixture produces a mutant and a real run/verdict — the fixture
// exists to exercise the tunit-direct property-injection GATE, not any particular verdict.
public static class Ops
{
    public static int Add(int a, int b) => a + b;
}
