using System.Diagnostics;
using ColdHang;

namespace ColdHang.Tests;

public class WidgetTests
{
    [Fact]
    public void Seed_is_pinned()
    {
        // During a COLD one-shot ONLY (the cold recipe sets MUTANT_ACTIVE_ID as an env var;
        // warm workers activate in-process and never set it, and baseline/coverage don't
        // either), leak a child that inherits our stdout and outlives us -> it holds the
        // stdout pipe open after we exit. This is exactly what an ASP.NET in-memory host that
        // a mutant kept from disposing did on alba. Without a bounded drain + tree-kill in the
        // cold phase, mutato blocks forever on ReadToEnd and the whole run hangs.
        if (Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null)
        {
            var psi = new ProcessStartInfo("/bin/sh", "-c \"sleep 100000\"") { UseShellExecute = false };
            using var _ = Process.Start(psi);
        }

        Assert.Equal(42, Widget.Seed);
    }

    [Fact]
    public void Echo_is_pinned() => Assert.Equal(3, Widget.Echo(2));
}
