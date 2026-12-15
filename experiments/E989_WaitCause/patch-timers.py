p='src/Mutato.Agent/WaitCause.cs'
s=open(p).read()
def rep(a,b):
    global s
    assert s.count(a)==1,(a,s.count(a)); s=s.replace(a,b)
rep("""using System.Globalization;""","""using System.Globalization;
using System.Reflection;""")
rep("""        if (kind != 't')
        {
            Threads(mutantId, kind);
        }""","""        if (kind != 't')
        {
            Threads(mutantId, kind);
            Timers(mutantId, kind);
        }""")
rep("""    private static readonly Dictionary<int, long> lastCpu = new();""","""    private static readonly Dictionary<int, long> lastCpu = new();

    /// <summary>The run's own budget source, whose CancelAfter timer is mutato's, not the suite's.</summary>
    public static object? RunSource;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
        | BindingFlags.NonPublic;
    private static readonly Type? TimerQueueType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueue");
    private static readonly Type? TimerType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueueTimer");""")
rep("""    /// <summary>A mutant's run ended, and how.</summary>""","""    /// <summary>Every timer pending in the process at a kill moment, one <c>M</c> line each:
    /// <c>M mutant seq kind dueInMs periodMs callback stateType awaitedBy ours</c>. A run parked on a timer will move
    /// again when it fires, whatever the load; <c>ours</c> marks mutato's own budget timers (1), which say nothing
    /// about the suite. <c>awaitedBy</c> names what waits on a delay's task (its continuation's type).</summary>
    private static void Timers(int mutantId, char kind)
    {
        if (TimerQueueType is null || TimerType is null)
        {
            Log($"M\\t{mutantId}\\t{seq}\\t{kind}\\terror\\tno-timer-queue");
            return;
        }

        var lines = new List<string>();
        try
        {
            var instances = (Array?)TimerQueueType.GetProperty("Instances", Any)?.GetValue(null);
            var shortF = TimerQueueType.GetField("_shortTimers", Any);
            var longF = TimerQueueType.GetField("_longTimers", Any);
            var nextF = TimerType.GetField("_next", Any);
            var startF = TimerType.GetField("_startTicks", Any);
            var dueF = TimerType.GetField("_dueTime", Any);
            var periodF = TimerType.GetField("_period", Any);
            var cbF = TimerType.GetField("_timerCallback", Any);
            var stateF = TimerType.GetField("_state", Any);
            if (instances is null || shortF is null || longF is null || nextF is null || startF is null || dueF is null
                || periodF is null || cbF is null || stateF is null)
            {
                Log($"M\\t{mutantId}\\t{seq}\\t{kind}\\terror\\tfields");
                return;
            }

            var deadline = MutantContext.WaitCauseDeadlineSource;
            var now = Environment.TickCount64;
            foreach (var q in instances)
            {
                if (q is null)
                {
                    continue;
                }

                foreach (var head in new[] { shortF.GetValue(q), longF.GetValue(q) })
                {
                    var n = 0;
                    for (var t = head; t is not null && n < 10_000; t = nextF.GetValue(t), n++)
                    {
                        var due = (uint)dueF.GetValue(t)!;
                        if (due == uint.MaxValue)
                        {
                            continue; // not scheduled
                        }

                        var dueIn = (long)startF.GetValue(t)! + due - now;
                        var period = (uint)periodF.GetValue(t)!;
                        var cb = cbF.GetValue(t) as Delegate;
                        var state = stateF.GetValue(t);
                        var ours = ReferenceEquals(state, RunSource) || ReferenceEquals(state, deadline) ? 1 : 0;
                        lines.Add(string.Create(CultureInfo.InvariantCulture,
                            $"M\\t{mutantId}\\t{seq}\\t{kind}\\t{dueIn}\\t{(period == uint.MaxValue ? -1 : period)}\\t{Name(cb?.Method.DeclaringType)}.{cb?.Method.Name}\\t{Name(state?.GetType())}\\t{AwaitedBy(state)}\\t{ours}"));
                    }
                }
            }
        }
        catch (Exception e) when (e is TargetException or FieldAccessException or InvalidCastException
            or NullReferenceException or MemberAccessException)
        {
            lines.Add($"M\\t{mutantId}\\t{seq}\\t{kind}\\terror\\t{e.GetType().Name}");
        }

        foreach (var l in lines)
        {
            Log(l);
        }
    }

    private static string Name(Type? t) => t is null ? "-" : (t.FullName ?? t.Name).Replace('\\t', ' ').Replace(' ', '_');

    // What waits on a delay's task: the type of the task's continuation, an async method's state machine box
    // (named by its state machine) or a list of them, so a delay the suite's test awaits can be told from one the
    // target or a framework does.
    private static string AwaitedBy(object? state)
    {
        if (state is not Task task)
        {
            return "-";
        }

        var cont = typeof(Task).GetField("m_continuationObject", Any)?.GetValue(task);
        if (cont is System.Collections.IList list)
        {
            cont = list.Count > 0 ? list[0] : null;
        }

        if (cont is null)
        {
            return "none";
        }

        var ct = cont.GetType();
        if (ct.IsGenericType && ct.GetGenericArguments() is { Length: > 0 } args)
        {
            return Name(args[^1]);
        }

        // A continuation wrapper (an awaiter's Action): name the method it runs.
        if (cont is Delegate d)
        {
            return Name(d.Target?.GetType() ?? d.Method.DeclaringType) + "." + d.Method.Name;
        }

        return Name(ct);
    }

    /// <summary>A mutant's run ended, and how.</summary>""")
open(p,'w').write(s)

p='src/Mutato.Agent/WarmHostLoop.cs'
s=open(p).read()
a="""            using var waitCancelled = WaitCause.On"""
assert s.count(a)==1
s=s.replace(a,"""            WaitCause.RunSource = cts;
            using var waitCancelled = WaitCause.On""")
open(p,'w').write(s)

p='src/Mutato.Runtime/MutantContext.cs'
s=open(p).read()
a="""        private static void WaitResumed()"""
assert s.count(a)==1
s=s.replace(a,"""        /// <summary>The armed deadline's source, whose CancelAfter timer is mutato's own.</summary>
        public static object WaitCauseDeadlineSource => _deadlineCts[0];

        private static void WaitResumed()""",1)
open(p,'w').write(s)
