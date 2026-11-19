using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Mutato.Cli;

/// <summary>
/// PROFILING ONLY (branch t3/profile-lane-offcpu-hangs, not for main). Reads the kernel's per-thread
/// scheduler accounting for a worker process: <c>/proc/&lt;pid&gt;/task/*/schedstat</c> gives each thread's
/// on-CPU ns and run-queue wait ns; <c>/proc/&lt;pid&gt;/task/*/stat</c> its state (R = running or runnable).
/// <para>
/// <c>MUTATO_SCHEDSTAT=&lt;csv&gt;</c> turns it on in the orchestrator: every warm RUN span gets the deltas over
/// its window, and a sampler thread appends one row per live worker every <c>MUTATO_SCHEDSTAT_MS</c>
/// (default 50) to the csv, so a worker that dies mid-run still has a last reading.
/// </para>
/// <para>
/// <c>MUTATO_HANG_AUTOPSY=&lt;dir&gt;</c>: a worker whose overstay watchdog fires writes two thread snapshots
/// 300 ms apart and a heap dump (the runtime's <c>createdump</c>) to the dir before it exits 87; the
/// orchestrator waits for that dump before it kills the worker, and dumps a worker it is about to
/// hard-kill that never fired its watchdog.
/// </para>
/// </summary>
internal static class SchedProbe
{
    internal readonly record struct ThreadStat(int Tid, string Comm, char State, long CpuNs, long WaitNs, long Slices);

    internal sealed record Snapshot(long UnixMs, int Pid, Dictionary<int, ThreadStat> Threads)
    {
        public long CpuNs => Threads.Values.Sum(t => t.CpuNs);
        public long WaitNs => Threads.Values.Sum(t => t.WaitNs);
        public int Runnable => Threads.Values.Count(t => t.State == 'R');
    }

    public static readonly string? CsvPath = Environment.GetEnvironmentVariable("MUTATO_SCHEDSTAT") is { Length: > 0 } p
        ? p
        : null;
    public static bool Enabled => CsvPath is not null;
    public static readonly string? AutopsyDir =
        Environment.GetEnvironmentVariable("MUTATO_HANG_AUTOPSY") is { Length: > 0 } d ? d : null;

    private static readonly ConcurrentDictionary<int, Snapshot> Last = new();
    private static readonly ConcurrentDictionary<int, byte> Watched = new();
    private static int samplerStarted;

    public static long UnixMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static Snapshot? Read(int pid)
    {
        var dir = $"/proc/{pid}/task";
        string[] tids;
        try
        {
            tids = Directory.GetDirectories(dir);
        }
        catch
        {
            return null;
        }

        var threads = new Dictionary<int, ThreadStat>(tids.Length);
        foreach (var t in tids)
        {
            try
            {
                var tid = int.Parse(Path.GetFileName(t), CultureInfo.InvariantCulture);
                var ss = File.ReadAllText(t + "/schedstat").Split(' ');
                var st = File.ReadAllText(t + "/stat");
                int lp = st.IndexOf('('), rp = st.LastIndexOf(')');
                var comm = st.Substring(lp + 1, rp - lp - 1);
                var state = st[rp + 2];
                threads[tid] = new ThreadStat(tid, comm, state, long.Parse(ss[0], CultureInfo.InvariantCulture),
                    long.Parse(ss[1], CultureInfo.InvariantCulture), long.Parse(
                        ss[2].Trim(),
                        CultureInfo.InvariantCulture));
            }
            catch
            {
                // A thread that exited between the listing and the read.
            }
        }

        if (threads.Count == 0)
        {
            return null;
        }

        var snap = new Snapshot(UnixMs(), pid, threads);
        if (Watched.ContainsKey(pid))
        {
            Last[pid] = snap;
        }

        return snap;
    }

    /// <summary>The live reading, or the sampler's last one if the process is gone.</summary>
    public static (Snapshot? Snap, bool Live) ReadOrLast(int pid)
    {
        var s = Read(pid);
        if (s is not null)
        {
            return (s, true);
        }

        return (Last.TryGetValue(pid, out var l) ? l : null, false);
    }

    public static void Watch(int pid)
    {
        if (!Enabled)
        {
            return;
        }

        Watched[pid] = 0;
        if (Interlocked.Exchange(ref samplerStarted, 1) == 0)
        {
            var interval = int.TryParse(Environment.GetEnvironmentVariable("MUTATO_SCHEDSTAT_MS"), out var ms) && ms > 0
                ? ms
                : 50;
            var t = new Thread(() => SamplerLoop(interval)) { IsBackground = true, Name = "mutato-schedstat" };
            t.Start();
        }
    }

    private static void SamplerLoop(int intervalMs)
    {
        using var w = new StreamWriter(CsvPath!, append: false) { AutoFlush = false };
        w.WriteLine("unix_ms,pid,threads,runnable,cpu_ns,wait_ns,top_tid,top_cpu_ns,top_wait_ns,top_state");
        var flushAt = Environment.TickCount64 + 1000;
        while (true)
        {
            foreach (var pid in Watched.Keys)
            {
                var s = Read(pid);
                if (s is null)
                {
                    if (!Directory.Exists($"/proc/{pid}"))
                    {
                        Watched.TryRemove(pid, out _);
                    }

                    continue;
                }

                // The thread with the most CPU so far: on a one-test-at-a-time host, the test thread or the
                // pool thread it lives on is the one that matters, and its own wait is the clean signal.
                var top = s.Threads.Values.MaxBy(t => t.CpuNs);
                w.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{s.UnixMs},{pid},{s.Threads.Count},{s.Runnable},{s.CpuNs},{s.WaitNs},{top.Tid},{top.CpuNs},{top.WaitNs},{top.State}"));
            }

            if (Environment.TickCount64 >= flushAt)
            {
                w.Flush();
                flushAt = Environment.TickCount64 + 1000;
            }

            Thread.Sleep(intervalMs);
        }
    }

    /// <summary>Deltas between two snapshots of one process, for a span's tags.</summary>
    public static IEnumerable<KeyValuePair<string, object?>> Deltas(Snapshot a, Snapshot b, bool live)
    {
        long cpu = 0, wait = 0, slices = 0, mainCpu = -1, mainWait = 0;
        int active = 0;
        foreach (var (tid, tb) in b.Threads)
        {
            a.Threads.TryGetValue(tid, out var ta); // a thread born in the window starts from 0
            long dc = tb.CpuNs - ta.CpuNs, dw = tb.WaitNs - ta.WaitNs;
            cpu += dc;
            wait += dw;
            slices += tb.Slices - ta.Slices;
            if (dc > 0)
            {
                active++;
            }

            if (dc > mainCpu)
            {
                mainCpu = dc;
                mainWait = dw;
            }
        }

        yield return new("sched_t0", a.UnixMs);
        yield return new("sched_t1", b.UnixMs);
        yield return new("sched_cpu_ms", cpu / 1e6);
        yield return new("sched_wait_ms", wait / 1e6);
        yield return new("sched_slices", slices);
        yield return new("sched_main_cpu_ms", Math.Max(0, mainCpu) / 1e6);
        yield return new("sched_main_wait_ms", mainWait / 1e6);
        yield return new("sched_active_threads", active);
        yield return new("sched_live", live);
    }

    // ---- hang autopsy ----

    public static string MarkerPath(int pid) => Path.Combine(AutopsyDir!, $"{pid}.dumping");

    /// <summary>Worker side, called by the overstay watchdog just before it would exit 87.</summary>
    public static void WorkerAutopsy(
        int mutantId,
        string overstayUid,
        long overstayMs,
        int budgetMs,
        IEnumerable<string> inflight)
    {
        if (AutopsyDir is null)
        {
            return;
        }

        try
        {
            var pid = Environment.ProcessId;
            var stem = Path.Combine(AutopsyDir, $"{mutantId}-{pid}");
            File.WriteAllText(MarkerPath(pid), "");
            Capture(
                pid,
                stem,
                "worker",
                $"uid={overstayUid}\noverstay_ms={overstayMs}\nbudget_ms={budgetMs}\ninflight={string.Join("|", inflight)}\n");
            File.Delete(MarkerPath(pid));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("autopsy failed: " + e);
        }
    }

    /// <summary>Orchestrator side, before a hard kill: wait for a dump the worker is writing, or take one.</summary>
    public static async Task BeforeHardKillAsync(int pid, bool exited, int mutantId)
    {
        if (AutopsyDir is null || exited)
        {
            return;
        }

        var marker = MarkerPath(pid);
        var until = Environment.TickCount64 + 90_000;
        // The watchdog may be a few hundred ms from firing; give it the chance to claim the dump.
        await Task.Delay(800);
        while (File.Exists(marker) && Environment.TickCount64 < until)
        {
            await Task.Delay(100);
        }

        if (!Directory.Exists($"/proc/{pid}") || File.Exists(Path.Combine(AutopsyDir, $"{mutantId}-{pid}.meta")))
        {
            return;
        }

        await Task.Run(() => Capture(pid, Path.Combine(AutopsyDir, $"{mutantId}-{pid}"), "orchestrator", ""));
    }

    private static void Capture(int pid, string stem, string by, string meta)
    {
        var s1 = Read(pid);
        Thread.Sleep(300);
        var s2 = Read(pid);
        using (var w = new StreamWriter(stem + ".threads.tsv"))
        {
            w.WriteLine("tid\tcomm\tstate1\tstate2\tcpu_ms_delta_300ms\twait_ms_delta_300ms\tcpu_ms_total");
            foreach (var (tid, b) in s2?.Threads ?? new())
            {
                ThreadStat a = default;
                s1?.Threads.TryGetValue(tid, out a);
                w.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{tid}\t{b.Comm}\t{(a.Tid == 0 ? '?' : a.State)}\t{b.State}\t{(b.CpuNs - a.CpuNs) / 1e6:F1}\t{(b.WaitNs - a.WaitNs) / 1e6:F1}\t{b.CpuNs / 1e6:F1}"));
            }
        }

        var sw = Stopwatch.StartNew();
        // Not createdump directly: under yama ptrace_scope 1 only an ancestor may attach, and neither the
        // worker (its parent) nor the orchestrator (a sibling) is one. dotnet-dump asks the runtime over its
        // diagnostics IPC, and the runtime launches createdump with PR_SET_PTRACER itself.
        var tool = Environment.GetEnvironmentVariable("MUTATO_DOTNET_DUMP") ?? "dotnet-dump";
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[]
        {
            "collect",
            "-p",
            pid.ToString(CultureInfo.InvariantCulture),
            "--type",
            "Heap",
            "-o",
            stem + ".dmp"
        })
        {
            psi.ArgumentList.Add(a);
        }
        int code = -1;
        string err = "";
        try
        {
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000))
            {
                p.Kill();
            }

            code = p.ExitCode;
            err = (o.Result + " " + e.Result).Trim();
        }
        catch (Exception ex)
        {
            err = ex.Message;
        }

        File.WriteAllText(stem + ".meta",
            $"by={by}\npid={pid}\nunix_ms={UnixMs()}\ndump_ms={sw.ElapsedMilliseconds}\ndump_exit={code}\ndump_err={err.Replace('\n', ' ')}\n{meta}");
    }
}
