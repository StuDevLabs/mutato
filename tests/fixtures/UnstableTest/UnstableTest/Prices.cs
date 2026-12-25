namespace UnstableTest;

// UNSTABLE-TEST fixture: a suite whose LiveTests call a "service" that answers the first time only, as a public one
// does once a mutation run has called it hundreds of times.
public static class Prices
{
    // Covered by the live test and pinned by a stable one: killed whether or not the service answers.
    public static int Pinned(int x) => x * 3;

    // Covered by the live test, and by a stable one that doesn't pin it: only the service's refusal "kills" it.
    public static int Loose(int x) => x + 7;

    // Covered by a live test whose service is only sometimes busy: it passes with the mutant when it answers.
    public static int Busy(int x) => x - 9;

    // Covered by the live test alone.
    public static int Lonely(int x) => x - 5;
}
