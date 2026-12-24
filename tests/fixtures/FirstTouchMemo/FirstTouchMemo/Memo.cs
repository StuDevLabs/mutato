namespace FirstTouchMemo;

// ===========================================================================================
// FIRST-TOUCH MEMO fixture: a value computed once per process, under a test that doesn't check it.
//
// Load runs under whichever test asks first, A_Values_are_read, which asserts nothing. The test that
// would notice a wrong value, B_Rate_is_doubled, only reads the cached one, so the coverage pass doesn't
// credit it: Load's mutants survive their covering tests in any worker, warm or fresh, and only a full
// suite run kills them.
//
// Rates.cs is the same shape with the helper also run by a type initializer.
// ===========================================================================================
public static class Memo
{
    private static int? s_rate;

    public static int Rate() => s_rate ??= Load(2);

    private static int Load(int units) => units * 60;
}
