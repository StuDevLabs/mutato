using System.Diagnostics;
using Mutato.Cli.Infra;

namespace Cli.Tests;

/// <summary>What each live test process has to itself: a number and a temp directory.</summary>
// The key of the tests that run mutato in this process, whose end deletes the directory every slot's is in.
[NotInParallel("setup-log")]
public class TestSlotTests
{
    // A developer's own setting would leave the slots without a directory.
    [Before(Class)]
    public static void OwnTempDirectories() => Environment.SetEnvironmentVariable("MUTATO_SHARED_TEMP", null);

    [Test]
    public async Task Live_slots_share_neither_number_nor_temp_directory_and_a_released_one_leaves_nothing()
    {
        using var a = TestSlot.Take();
        var b = TestSlot.Take();
        await Assert.That(a.Number).IsGreaterThan(0).And.IsNotEqualTo(b.Number);
        await Assert.That(a.Temp).IsNotNull().And.IsNotEqualTo(b.Temp);
        File.WriteAllText(Path.Combine(b.Temp!, "left.txt"), "");

        b.Dispose();

        await Assert.That(Directory.Exists(b.Temp)).IsFalse();
        await Assert.That(Directory.Exists(a.Temp)).IsTrue();
    }

    [Test]
    public async Task A_kept_slot_is_not_given_out_again()
    {
        var kept = TestSlot.Take();
        kept.Keep();
        kept.Dispose();
        using var next = TestSlot.Take();

        await Assert.That(next.Number).IsNotEqualTo(kept.Number);
        await Assert.That(Directory.Exists(kept.Temp)).IsTrue();
    }

    [Test]
    public async Task The_lowest_free_number_is_taken()
    {
        await Assert.That(TestSlot.LowestFree([])).IsEqualTo(1);
        await Assert.That(TestSlot.LowestFree([1, 2, 4])).IsEqualTo(3);
        await Assert.That(TestSlot.LowestFree([2])).IsEqualTo(1);
    }

    [Test]
    public async Task A_process_finds_its_slot_in_its_environment()
    {
        using var slot = TestSlot.Take();
        var psi = new ProcessStartInfo("dotnet");
        slot.ApplyTo(psi);

        await Assert.That(psi.Environment["MUTATO_WORKER_ID"]).IsEqualTo(slot.Number.ToString());
        foreach (var name in (string[])["TMPDIR", "TMP", "TEMP"])
        {
            await Assert.That(psi.Environment[name]).IsEqualTo(slot.Temp);
        }
    }

    // The system caps a Unix socket's whole path, and .NET puts a named pipe under the temp directory.
    [Test]
    public async Task A_named_pipe_opens_under_a_slots_temp_directory()
    {
        using var slot = TestSlot.Take();
        await Assert.That(TestSlot.FitsAPipe(slot.Temp!)).IsTrue();
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(slot.Temp!, "CoreFxPipe_" + Guid.NewGuid());
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        await Assert.That(File.Exists(path)).IsTrue();
        await Assert.That(TestSlot.FitsAPipe("/" + new string('d', 60))).IsFalse();
    }
}
