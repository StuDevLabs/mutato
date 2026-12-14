using System.Reflection;
using System.Runtime.CompilerServices;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The CRIU warm-restore spike's hook (docs/SPIKE-CRIU-WARM-RESTORE.md). A warm worker that has written READY
/// is parked on stdin with its driver loaded and its tests discovered; the spike's harness checkpoints it there and
/// restores copies of it for cold runs. Run before READY, this says which mutants the start-up already reached (a
/// restored copy has run their code unmutated, so it cannot judge them) and can JIT-compile the suite's and the
/// frameworks' methods ahead, so the image carries the code.
/// </summary>
internal static class CriuSpike
{
    public static bool ParksCold => EnvKnobs.SpikeCold.Value is { Length: > 0 };

    /// <summary>The parked cold one-shot: READY, then one <c>COLD &lt;mutant&gt; &lt;deadline-ms&gt;</c> line (read
    /// after a restore, or at once in a fresh process), then the same whole-suite, exit-on-first-failure run a cold
    /// one-shot makes, with the verdict in the exit code.</summary>
    public static async Task<int> ServeColdAsync(ITestHost host, TextWriter ipc, string hostName)
    {
        ipc.WriteLine(WorkerProtocol.FormatReady(host.TestCount, hostName));
        var parts = Console.In.ReadLine()?.Split(' ');
        if (parts is not ["COLD", var idText, var deadlineText]
            || !int.TryParse(idText, out var id) || !int.TryParse(deadlineText, out var deadlineMs))
        {
            return ColdVerdict.Incomplete;
        }

        // As a cold one-shot stands: no host flag, the mutant named in the environment hooks read, the woven deadline
        // armed and the same budget mirrored on the run's token (ColdOneShot reads it from the environment).
        host.PrepareRun();
        MutantContext.HostActive = false;
        Environment.SetEnvironmentVariable("MUTANT_ACTIVE_ID", idText);
        Environment.SetEnvironmentVariable("MUTANT_DEADLINE_MS", deadlineText);
        MutantContext.ActiveId = id;
        MutantContext.ArmDeadline(deadlineMs);
        // The verdict lines go to the process's real stderr: a framework may have swapped Console.Error for its own
        // capture while it discovered (TUnit does), and ColdOneShot writes to whatever Console.Error is when it starts.
        Console.SetError(new StreamWriter(Console.OpenStandardError(), WorkerProtocol.Utf8) { AutoFlush = true });
        return await ColdOneShot.RunAsync(_ => null, TimeProvider.System, async (sink, cts) =>
        {
            await host.RunAllAsync(sink, cts.Token);
            return cts.IsCancellationRequested;
        });
    }

    public static void BeforeReady()
    {
        if (EnvKnobs.SpikePrejit.Value is { Length: > 0 })
        {
            // Recorded, so a type initializer the compiler ran shows up in the list below.
            MutantContext.Recording = true;
            try
            {
                Prejit();
            }
            finally
            {
                MutantContext.Recording = false;
            }
        }

        if (EnvKnobs.SpikePark.Value is { Length: > 0 } file)
        {
            using var w = new StreamWriter(file, false, WorkerProtocol.Utf8);
            foreach (var (mid, uids) in MutantContext.Coverage)
            {
                w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
            }
        }
    }

    /// <summary>PrepareMethod on every non-generic method body of every loaded assembly that is not the shared
    /// framework's (which is ReadyToRun already). Compiling a method does not run its type's initializer.</summary>
    private static void Prejit()
    {
        var start = TimeProvider.System.GetTimestamp();
        var fx = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        int methods = 0, failed = 0, asms = 0;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location)
                || asm.Location.StartsWith(fx, StringComparison.Ordinal))
            {
                continue;
            }

            asms++;
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.Where(t => t is not null).ToArray()!;
            }

            foreach (var t in types)
            {
                if (t.ContainsGenericParameters)
                {
                    continue;
                }

                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                    | BindingFlags.Static | BindingFlags.DeclaredOnly;
                MethodBase[] ms;
                try
                {
                    ms = [.. t.GetMethods(all), .. t.GetConstructors(all)];
                }
                catch
                {
                    continue;
                }

                foreach (var m in ms)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.IsConstructor && m.IsStatic
                        || (m.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0
                        || m.GetMethodBody() is null)
                    {
                        continue;
                    }

                    try
                    {
                        RuntimeHelpers.PrepareMethod(m.MethodHandle);
                        methods++;
                    }
                    catch
                    {
                        failed++;
                    }
                }
            }
        }

        // Into a file beside the park list: TUnit has swapped Console.Error for its own capture by now.
        var line = $"prejit {methods} methods ({failed} failed) in {asms} assemblies, "
            + $"{TimeProvider.System.GetElapsedTime(start).TotalMilliseconds:F0} ms";
        if (EnvKnobs.SpikePark.Value is { Length: > 0 } park)
        {
            File.WriteAllText(park + ".prejit", line + "\n", WorkerProtocol.Utf8);
        }
    }
}
