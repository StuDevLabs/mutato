namespace OrderGate;

// A covering test that reaches the code only after another test ran (#855). The coverage pass runs the whole suite,
// so it credits Triple to B_triples_through_an_open_gate; run alone, as a warm or fresh worker runs a mutant's
// covering tests, that test finds the gate shut, never calls Triple, and passes. Only a full-suite run tests
// Triple's mutants. NUnit3TestAdapter 3.10's late test boundaries look the same from here: the credited test passes
// without running the code another test reached.
public static class Gate
{
    // A field: no mutant of its own, so only the tests set it.
    public static bool Open;

    public static int Triple(int n) => n * 3;
}
