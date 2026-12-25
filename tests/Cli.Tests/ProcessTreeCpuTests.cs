using System.Diagnostics;
using Mutato.Cli.Infra;

namespace Cli.Tests;

public class ProcessTreeCpuTests
{
    [Test]
    public async Task TryRead_returns_non_negative_cpu_for_current_process()
    {
        using var self = Process.GetCurrentProcess();
        var cpu = ProcessTreeCpu.TryRead(self);

        await Assert.That(cpu).IsNotNull();
        await Assert.That(cpu!.Value).IsGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Linux_tree_cpu_includes_child_process_cpu_that_TotalProcessorTime_misses()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // Parent shell waits on a busy child (awk), then pauses so we can sample it before it exits.
        // Its own TotalProcessorTime is ~0 ms while the waited-for child used >50 ms of CPU.
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("awk 'BEGIN{s=0; for(i=0;i<8000000;i++) s+=i}' && echo READY && read _");

        using var parent = Process.Start(psi)!;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(line).IsEqualTo("READY");

            parent.Refresh();
            var ownOnly = parent.TotalProcessorTime;
            var withChildren = ProcessTreeCpu.TryRead(parent);

            await Assert.That(withChildren).IsNotNull();
            await Assert.That(withChildren!.Value).IsGreaterThan(ownOnly + TimeSpan.FromMilliseconds(20));
        }
        finally
        {
            try
            {
                parent.StandardInput.WriteLine();
            }
            catch { }
            try
            {
                parent.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    [Test]
    public async Task Linux_tree_cpu_includes_live_unreaped_child_cpu()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // Busy child burns >50 ms of CPU, signals READY while still alive, and blocks on stdin so
        // it has not been reaped (cutime/cstime stays 0 on the parent shell). Only live-child
        // traversal can observe its CPU.
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(
            "awk 'BEGIN{s=0; for(i=0;i<8000000;i++) s+=i; print \"READY\"; fflush(); getline < \"/dev/stdin\"}'; read _");

        using var parent = Process.Start(psi)!;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(line).IsEqualTo("READY");

            parent.Refresh();
            var ownOnly = parent.TotalProcessorTime;
            var withChildren = ProcessTreeCpu.TryRead(parent);

            await Assert.That(withChildren).IsNotNull();
            await Assert.That(withChildren!.Value).IsGreaterThan(ownOnly + TimeSpan.FromMilliseconds(20));
        }
        finally
        {
            try
            {
                parent.StandardInput.WriteLine();
            }
            catch { }
            try
            {
                parent.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
