using System.Reflection;

namespace Mutato.Cli;

/// <summary>The worker's process-wide last-chance <c>AssemblyResolve</c> handler, and the odometer of the names it
/// could not resolve (#298, #334).</summary>
internal static class LastChanceResolver
{
    /// <summary>Unresolved <c>AssemblyResolve</c> raises over this worker's whole life — see the
    /// handler below, and <c>WarmHostLoop.Stats</c>, which reports it as the <c>binds</c> column.</summary>
    private static int unresolvedBinds;

    internal static int UnresolvedBinds => Volatile.Read(ref unresolvedBinds);

    /// <summary>How many times ONE assembly name may come back unresolved before this worker
    /// says so out loud. Not a tuned number and not a self-scaling one — the evidence base is two
    /// points, 0 and 10,000 (#302's fixture), which is not enough to calibrate anything against.
    /// It is deliberately far above CI's own <c>&lt; 5</c>: that assertion is calibrated on a
    /// fixture we control, whereas this fires on unknown projects with their own resolvers, and
    /// crying wolf on a target whose ordinary discovery misses a dozen times would retire the
    /// signal on the first run that mattered. See the field-signal section of
    /// <c>docs/WARM-HOST-DRIFT.md</c>.</summary>
    internal const int RecurringMissThreshold = 100;

    /// <summary>Per-NAME miss counts. The name is what matters, not the total: the total counts
    /// the ordinary misses discovery fires before the host ALC has loaded the test closure, so its
    /// healthy floor is a property of the target and no threshold on it means the same thing twice.
    /// A miss that RECURS on one name is the pathology itself (#298), and it is also the number
    /// <c>RerunDriftGuardTests.WorstRepeatedMiss</c> asserts — so what a user is shown and what CI
    /// asserts are one measurement. Keyed on the full display name, as the guard's trace is.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> missesByName = new();

    /// <summary>The worst repeated miss so far — <c>WarmHostLoop.Stats</c>'s <c>missrepeat</c>
    /// column, beside <c>binds</c>.</summary>
    internal static int WorstRepeatedMiss => missesByName.IsEmpty ? 0 : missesByName.Values.Max();

    // The push channel. The resolver is installed BEFORE WarmHostLoop.Preamble hands stdout to
    // the protocol, so a crossing can happen with nowhere to write: hold the line and flush it on
    // attach. A QUEUE rather than a slot, because AssemblyResolve fires on whatever thread touched
    // the type and two names can cross together — a single slot lets the second writer overwrite
    // the first before either flushes, which silently drops a worker or reports the wrong worst
    // count. Written to under `lock (writer)`, the same discipline WorkerProtocol.Heartbeat uses.
    private static TextWriter? ipc;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> pendingNotices = new();

    /// <summary>Hand the worker's IPC channel to the resolver's odometer, flushing anything it
    /// wanted to say before the channel existed. Called by <c>WarmHostLoop.Preamble</c>.</summary>
    internal static void AttachIpc(TextWriter writer)
    {
        Volatile.Write(ref ipc, writer);
        FlushNotices(writer);
    }

    // Drain under the lock so the lines keep their order and none is left behind: a notice
    // enqueued after this drain belongs to the enqueuer, which flushes it in turn.
    private static void FlushNotices(TextWriter writer)
    {
        lock (writer)
        {
            while (pendingNotices.TryDequeue(out var line))
            {
                writer.WriteLine(line);
            }
        }
    }

    /// <summary>The threshold itself, then each further power of ten — 100, 1,000, 10,000. A
    /// bounded handful of lines per worker, and the reason the run's worst count means something:
    /// announcing only on the first crossing would make every report read exactly
    /// <see cref="RecurringMissThreshold"/>.</summary>
    private static bool IsAnnouncePoint(int repeats)
    {
        for (long mark = RecurringMissThreshold; mark <= repeats; mark *= 10)
        {
            if (mark == repeats)
            {
                return true;
            }
        }

        return false;
    }

    private static void Announce(string line)
    {
        pendingNotices.Enqueue(line);
        if (Volatile.Read(ref ipc) is { } writer)
        {
            FlushNotices(writer);
        }
    }

    // Set once by Install; read on every raise of the handler.
    private static string testDir = "";
    private static bool naive;
    private static string? bindTrace;

    // Successes memoize; a genuine miss stays un-memoized so it can succeed later (the host ALC loads the test
    // closure AFTER discovery first fires the handler).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Assembly> resolvedByName = new();

    private static readonly Lazy<System.Runtime.Loader.AssemblyLoadContext> fallbackAlc = new(() =>
    {
        var alc = new System.Runtime.Loader.AssemblyLoadContext("mutato-lastchance", isCollectible: false);
        SuiteNativeLibraries.Hook(alc);
        return alc;
    });

    /// <summary>Install the handler, resolving from <paramref name="wDir"/>, the test output folder.</summary>
    public static void Install(string wDir)
    {
        testDir = wDir;
        // The pre-#311 resolver, on request: LoadFrom only, no already-loaded preference and no
        // fallback context, so a TPA-shadowed ref stays unresolved and re-fails on every touch.
        // This is the fault the CI guard (#302) injects — the bug class cannot be written down
        // as a fixture (it needs the runtime to pin an exception per failed attempt), but it can
        // be re-enabled, which is what lets the guard prove in CI that it still fails.
        naive = EnvKnobs.InjectNaiveResolver.Value == "1";
        // MUTATO_BIND_TRACE=<path> — the investigation hatch for the #298 class, off unless set.
        // Every raise of the handler below appends a line, so a recurring MISS is visible by
        // eye, and the header records which FSharp.Core the worker's TPA actually carries: a
        // skew that has quietly evaporated (the fixture's pin catching down to ours) looks
        // exactly like a fixed engine, and this line is what tells the two apart.
        bindTrace = EnvKnobs.BindTrace.Value;
        if (bindTrace is { Length: > 0 })
        {
            var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator).Where(x => x.Contains("FSharp.Core"));
            try
            {
                File.AppendAllText(
                    bindTrace,
                    $"[worker] naive-resolver={naive} tpa-fsharp-core=[{string.Join(";", tpa)}]\n");
            }
            catch { }
        }
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    // This handler is the process-wide last chance, and it MUST resolve or the failure
    // repeats forever: the runtime does not cache a failed bind as an answer — every
    // reflection touch of the unresolved ref re-fails, and each failed attempt is
    // recorded in the binder's failure cache with a strong GC handle to a fresh
    // exception. On Giraffe under vstest that was ~1,400 handles + ~5 MB of live
    // FileLoadExceptions per rerun (the VSTest ObjectModel's PortableSymbolReader
    // Assembly.Load()s the test assembly into Default and GetTypes()es it per RUN, and
    // Default's TPA pins mutato's OWN FSharp.Core at a version below the target's) — a
    // monotonically growing GC handle table, every collection slower, the whole process
    // degrading ~0.15 s per rerun (#298, the warm-lane rerun drift).
    //
    // So: prefer an already-loaded copy (typically the host ALC's private one — same
    // identity the tests run against), then LoadFrom, and when LoadFrom is refused
    // because Default's TPA shadows the name at another version, load the test dir's
    // file into a private fallback context and answer with that.
    private static Assembly? Resolve(object? sender, ResolveEventArgs e)
    {
        if (resolvedByName.TryGetValue(e.Name, out var hit))
        {
            return hit;
        }

        var req = new AssemblyName(e.Name);
        var reqToken = req.GetPublicKeyToken();
        // VERSION is the only component we roll forward — that skew IS the bug above. The
        // rest of the requested identity has to match, because whatever this handler returns
        // is what the runtime binds: a same-named assembly with a different public key token
        // (a strong-named vs unsigned copy) or a different culture (a satellite) is a
        // DIFFERENT assembly, and answering with it just moves the failure to the first
        // type load. A component the caller left UNSPECIFIED (`null` — e.g. Assembly.Load by
        // simple name) constrains nothing; an explicitly empty one (`PublicKeyToken=null` /
        // `Culture=neutral` in a full display name) is a real constraint and must match.
        bool Satisfies(AssemblyName n) =>
            n.Name == req.Name
            && (req.Version is null || n.Version >= req.Version)
            && (req.CultureName is null
                || string.Equals(n.CultureName ?? "", req.CultureName, StringComparison.OrdinalIgnoreCase))
            && (reqToken is null || (n.GetPublicKeyToken() ?? []).SequenceEqual(reqToken));

        var resolved = naive
            ? null
            : AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && Satisfies(a.GetName()))
                .OrderByDescending(a => a.GetName().Version)
                .FirstOrDefault();
        resolved ??= LoadFromTestDir(Path.Combine(testDir, req.Name + ".dll"), Satisfies);

        if (bindTrace is { Length: > 0 })
        {
            try
            {
                File.AppendAllText(bindTrace, $"{e.Name} -> {(resolved is null ? "MISS" : "ok")}\n");
            }
            catch { }
        }

        if (resolved is not null)
        {
            resolvedByName.TryAdd(e.Name, resolved);
        }
        else
        {
            // The leak's own odometer. A miss is not by itself a bug — discovery fires this
            // before the host ALC has loaded the test closure — but a miss that RECURS is:
            // nothing memoizes it, so every reflection touch re-fails, and the runtime pins
            // a fresh FileLoadException per attempt (#298). A healthy worker's count stops
            // growing once the closure is loaded; a leaking one adds hundreds per rerun.
            // The total is read through STATS, which the orchestrator never sends —
            // diagnostic only. The PER-NAME count is the field signal (#323/#334): once one
            // name has recurred past the threshold, tell the run, unprompted, and again at
            // each further power of ten so the number the user sees is the size of the leak
            // and not the size of the threshold. Report only — the drift watch owns recycle.
            Interlocked.Increment(ref unresolvedBinds);
            var repeats = missesByName.AddOrUpdate(e.Name, 1, static (_, n) => n + 1);
            if (repeats >= RecurringMissThreshold && IsAnnouncePoint(repeats))
            {
                Announce(WorkerProtocol.FormatBind(repeats, e.Name));
            }
        }

        return resolved;
    }

    private static Assembly? LoadFromTestDir(string path, Func<AssemblyName, bool> satisfies)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return Assembly.LoadFrom(path);
        }
        catch (FileLoadException)
        {
            // TPA-shadowed (or otherwise refused) in the Default context — bind
            // the file where nothing shadows it, provided it can honour the ref.
            try
            {
                var candidate = naive ? null : fallbackAlc.Value.LoadFromAssemblyPath(path);
                return candidate is not null && satisfies(candidate.GetName()) ? candidate : null;
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null; // native or corrupt — stay unresolved
        }
    }
}
