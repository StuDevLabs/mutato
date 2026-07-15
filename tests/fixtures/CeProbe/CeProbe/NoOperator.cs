namespace CeProbe;

// Constructs the ticket names as CE sources for SYNTAX-ONLY engines. mutato has no
// operator for any of them, so it should emit ZERO mutants here (and therefore zero
// CE) — evidence the classes are avoided at emission, not merely caught by backstop.
public readonly struct Money
{
    public Money(decimal amount) => Amount = amount;
    public decimal Amount { get; }
}

public static class NoOperator
{
    // struct constructor -> null (CS0037): no null-injection operator exists.
    public static Money MakeMoney(decimal a) => new Money(a);

    // is-pattern -> is-not on a declaration pattern (CS0165): no is/is-not operator.
    public static int PatternMatch(object o)
    {
        if (o is string s)
        {
            return s.Length;
        }

        return -1;
    }

    // async Task<T> return-type retype (CS4016): no return-retype operator.
    public static async System.Threading.Tasks.Task<int> Compute()
    {
        await System.Threading.Tasks.Task.Yield();
        return 5;
    }
}
