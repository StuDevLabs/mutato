using AssemblyName = System.Reflection.AssemblyName;

namespace Engine.Tests;

/// <summary>
/// The ALC-isolated MTP warm host (docs/PROPOSAL-ALC-ISOLATED-MTP-HOST.md) — since
/// the 2026-07-21 promotion this IS --host mtp (mtp-isolated is an alias;
/// mtp-inproc is the legacy default-context variant). The driver loads in a
/// test-rooted AssemblyLoadContext where the suite's OWN Microsoft.Testing.Platform
/// wins the bind, retiring the "mutato's baked MTP must be newest, forever"
/// treadmill (renovate #64). Pinned here: verdict parity on both shims (TUnit +
/// xunit mtp-v2), the roll-forward scenario itself (both directions), and the
/// corlib-only purity of the boundary contract.
/// </summary>
public class IsolatedMtpHostTests
{
    /// <summary>Acceptance (a)+(c): a full KnownVerdicts sweep under the isolated host
    /// must reproduce the same expectation file as the default host — same mutants,
    /// same verdicts (survivors included). Repeated RUNs share one persistent child
    /// ALC, so TUnit double-registration drift would surface as verdict drift.</summary>
    [Test]
    public async Task KnownVerdicts_parity_under_the_isolated_host()
    {
        Harness.CleanFixture("KnownVerdicts");
        var scratch = Harness.ScratchDir("known-verdicts-isolated");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("KnownVerdicts");

        var r = Harness.Mutate("KnownVerdicts",
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--host", "mtp-isolated",
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        var actual = Harness.ParseReport(report);
        var expected = Harness.ParseRows(File.ReadAllText(Path.Combine(fx, "expected-mutants.tsv")));
        await KnownVerdictsTests.AssertSameVerdicts(expected, actual, r);
        await Assert.That(r.ExitCode).IsEqualTo(2);   // survivors exist by design
    }

    /// <summary>Acceptance (a), xunit shim: the mtp-v2 adapter binds inside the child
    /// ALC too — theory-case counting and uid round-tripping intact (mirrors
    /// TheoryRowsTests, host forced).</summary>
    [Test]
    public async Task Xunit_mtp_adapter_binds_in_the_isolated_host()
    {
        var (mutate, report) = await Parity.Check("TheoryRows",
            "TheoryRows/TheoryRows.csproj",
            "TheoryRows.Tests/TheoryRows.Tests.csproj",
            baselineOnly: false,
            env: null,
            "--host", "mtp-isolated");

        await Assert.That(await SerialSuiteTests.BaselineCount(mutate)).IsEqualTo(25);
        var killed = report!.Count(m => m.Status == "Killed");
        await Assert.That(killed >= 4).IsTrue().Because($"expected >= 4 mutants killed via theory-row uids, got {killed}:\n" + string.Join("\n", report!));
    }

    /// <summary>Acceptance (b) — the whole point: a suite whose adapter needs an MTP
    /// NEWER than the driver's compiled floor (TUnit 1.61 → MTP 2.3.2 vs the 2.3.1
    /// pin) must run green under the AUTO-SELECTED host (mtp = isolated since the
    /// 2026-07-21 promotion). The legacy default-context variant (mtp-inproc)
    /// hard-fails this exact fixture with the renovate-#64 FileLoadException —
    /// asserted below, which both proves the isolation is what does the work and
    /// keeps the legacy path exercised until it is removed.</summary>
    [Test]
    public async Task Newer_suite_MTP_rolls_forward_over_the_driver_floor()
    {
        Harness.CleanFixture("MtpRollForward");
        var fx = Harness.Fixture("MtpRollForward");
        var scratch = Harness.ScratchDir("mtp-roll-forward");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("MtpRollForward",
            "--project", Path.Combine(fx, "MtpRollForward", "MtpRollForward.csproj"),
            "--tests-project", Path.Combine(fx, "MtpRollForward.Tests", "MtpRollForward.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        await Assert.That(r.ExitCode).IsEqualTo(0).Because($"expected a clean full-kill run, got exit {r.ExitCode}:\n" + r.Merged);
        var rows = Harness.ParseReport(report);
        await Assert.That(rows.All(m => m.Status == "Killed")).IsTrue()
            .Because("every MtpRollForward mutant is fully tested and must be Killed:\n" + string.Join("\n", rows));

        // Guard the guard: the fixture only proves roll-forward while its MTP stays
        // AHEAD of the driver's compiled floor (= the copy in mutato's bin). If the
        // floor catches up, bump the fixture's TUnit so the scenario stays real.
        var fixtureMtp = AssemblyName.GetAssemblyName(Path.Combine(
            fx, "MtpRollForward.Tests", "bin", "Debug", "net10.0", "Microsoft.Testing.Platform.dll")).Version!;
        var driverFloor = AssemblyName.GetAssemblyName(Path.Combine(
            Path.GetDirectoryName(Harness.MutateDll)!, "Microsoft.Testing.Platform.dll")).Version!;
        await Assert.That(fixtureMtp > driverFloor).IsTrue().Because(
            $"MtpRollForward's MTP ({fixtureMtp}) no longer exceeds the driver floor ({driverFloor}) — "
            + "the fixture has stopped testing roll-forward; bump its TUnit version");

        // The other direction: the legacy default-context host must still trip the
        // treadmill on this fixture (mutato's older MTP wins the bind). If this ever
        // PASSES, the fixture no longer reproduces the scenario the isolation exists
        // for — same maintenance signal as the version guard above.
        var legacy = Harness.Mutate("MtpRollForward",
            "--project", Path.Combine(fx, "MtpRollForward", "MtpRollForward.csproj"),
            "--tests-project", Path.Combine(fx, "MtpRollForward.Tests", "MtpRollForward.Tests.csproj"),
            "--host", "mtp-inproc",
            "--baseline-only");
        await Assert.That(legacy.ExitCode).IsNotEqualTo(0).Because(
            "the legacy mtp-inproc host unexpectedly survived the newer-suite-MTP fixture:\n" + legacy.Merged);
        await Assert.That(legacy.Merged).Contains("Microsoft.Testing.Platform");
    }

    /// <summary>The boundary contract must stay corlib-only: it is the one shared
    /// type identity between the default and the isolated context, so ANY
    /// non-framework reference (worst of all an MTP one) would reintroduce the
    /// version coupling the isolation exists to remove.</summary>
    [Test]
    public async Task Host_contract_references_only_the_framework()
    {
        var contractDll = Path.Combine(Path.GetDirectoryName(Harness.MutateDll)!, "Mutato.HostContract.dll");
        await Assert.That(File.Exists(contractDll)).IsTrue().Because("Mutato.HostContract.dll not found beside the CLI: " + contractDll);

        var refs = System.Reflection.Assembly.LoadFile(contractDll).GetReferencedAssemblies().Select(a => a.Name!).ToList();
        var foreign = refs.Where(n => !n.StartsWith("System.", StringComparison.Ordinal) && n != "mscorlib" && n != "netstandard").ToList();
        await Assert.That(foreign).IsEmpty().Because(
            "Mutato.HostContract must reference nothing but the framework, found: " + string.Join(", ", foreign));
    }
}
