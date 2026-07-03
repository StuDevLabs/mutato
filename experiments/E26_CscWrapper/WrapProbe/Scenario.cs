namespace WrapProbe;

// Mirrors how Polly's tests use a fake clock: construct a concrete controllable provider,
// call control methods on it (Advance), then hand it to the code under test through a
// TimeProvider slot. The auto-wrap must guard ONLY the value flowing into the slot — never
// the concretely-typed local — or `fake.Advance(...)` stops compiling. So a SUCCESSFUL build
// is itself the proof that the upcast-only rule is correct.

// Stand-in for FakeTimeProvider (avoids the testing package): a TimeProvider subtype with a
// control method the test relies on.
public sealed class MyFakeTime : TimeProvider
{
    private long _now;
    public void Advance(long ms) => _now += ms;      // control method — must stay callable
    public override long GetTimestamp() => _now;
}

// The "code under test": receives a TimeProvider and schedules delays through it.
public sealed class Sut(TimeProvider tp)
{
    public ITimer Schedule(TimeSpan due) => tp.CreateTimer(_ => { }, null, due, Timeout.InfiniteTimeSpan);
}

public static class Scenario
{
    public static ITimer Schedule(long dueMs)
    {
        var fake = new MyFakeTime();                 // var: NOT an upcast -> must stay MyFakeTime
        fake.Advance(1);                             // control call -> only compiles if NOT wrapped
        var sut = new Sut(fake);                     // fake -> TimeProvider ctor param: UPCAST -> wrapped
        return sut.Schedule(TimeSpan.FromMilliseconds(dueMs));
    }
}
