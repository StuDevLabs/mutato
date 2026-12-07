using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Orchestrator.UpToDateSkipPlausible gates the "target obj assembly not found" warning:
/// MSBuild can only skip the target's Csc as up to date when a previous build left outputs
/// in the output tree, so absence of the derived obj assembly is only suspicious once a
/// configuration dir exists there. Before the gate, every first-ever run — where the
/// assembly CANNOT exist yet — opened with a `!` warning about a perfectly normal state.
/// </summary>
public class UpToDateSkipWarningTests
{
    [Test]
    public async Task Never_built_tree_is_not_suspicious()
    {
        // First run: obj/mutato exists (mutato.build.props, stamp) but no configuration
        // dir — nothing MSBuild could deem up to date, so no warning.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato"));
            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll, "net10.0")).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>#853: SageTUI's target compiled (its instrumented obj assembly was there afterwards) but fsc-mutato died
    /// before writing a catalog, and the run said the compile was skipped as up to date, which a rerun couldn't change.
    /// An assembly this build wrote rules that guess out; the line names the catalog it looked for instead.</summary>
    [Test]
    public async Task A_target_this_build_compiled_is_not_called_up_to_date()
    {
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SageTUI.Library.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(objDll)!);
            var started = DateTime.UtcNow.AddMinutes(-1);

            // Missing, or from before the build: no evidence the build compiled it.
            await Assert.That(Orchestrator.CompiledSince(objDll, started)).IsNull();
            File.WriteAllText(objDll, "");
            File.SetLastWriteTimeUtc(objDll, started.AddHours(-1));
            await Assert.That(Orchestrator.CompiledSince(objDll, started)).IsNull();
            File.SetLastWriteTimeUtc(objDll, DateTime.UtcNow);
            await Assert.That(Orchestrator.CompiledSince(objDll, started)).IsEqualTo(objDll);

            var project = Path.Combine(root, "SageTUI.Library.fsproj");
            var catalog = Path.Combine(root, "obj", "mutato", "mutants.json");
            var reason = Orchestrator.NoCatalogReason("SageTUI.Library.dll", project,
                Path.Combine(root, "SageTUI.Tests", "SageTUI.Tests.fsproj"), objDll, catalog);
            await Assert.That(reason).IsEqualTo(
                $"single-pass build compiled SageTUI.Library.dll ({objDll}) but no mutant catalog appeared at {catalog}: "
                + "fsc-mutato failed without saying why. Set MUTATO_LOG=<file> and rerun to keep its log, and please "
                + "report it");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>#865 review: the build routes an F# target's compile through fsc-mutato only when both it and the SDK's
    /// fsc.dll are there. Without either, the plain compiler writes the assembly, and "fsc-mutato failed" would blame a
    /// wrapper that never ran; the line says which one was missing instead.</summary>
    [Test]
    public async Task A_target_the_build_could_not_route_through_its_wrapper_says_why()
    {
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            var fsproj = Path.Combine(root, "SageTUI.Library.fsproj");
            var wrapper = Path.Combine(root, "tool", "fsc-mutato.dll");
            var fsc = Path.Combine(root, "sdk", "FSharp", "fsc.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(wrapper)!);
            Directory.CreateDirectory(Path.GetDirectoryName(fsc)!);

            var noWrapper = BuildTooling.NotWrappedWhy(fsproj, wrapper, fsc);
            await Assert.That(noWrapper).IsEqualTo($"fsc-mutato is missing ({wrapper})");
            File.WriteAllText(wrapper, "");
            await Assert.That(BuildTooling.NotWrappedWhy(fsproj, wrapper, fsc))
                .IsEqualTo($"the SDK has no F# compiler for fsc-mutato to hand on to ({fsc})");
            File.WriteAllText(fsc, "");
            await Assert.That(BuildTooling.NotWrappedWhy(fsproj, wrapper, fsc)).IsNull();
            // csc-mutato is the C# build's compiler itself: nothing to route around.
            await Assert.That(BuildTooling.NotWrappedWhy(Path.Combine(root, "Lib.csproj"), "/none", "/none")).IsNull();

            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SageTUI.Library.dll");
            var catalog = Path.Combine(root, "obj", "mutato", "mutants.json");
            var reason = Orchestrator.NoCatalogReason("SageTUI.Library.dll", fsproj,
                Path.Combine(root, "SageTUI.Tests", "SageTUI.Tests.fsproj"), objDll, catalog, noWrapper);
            await Assert.That(reason).IsEqualTo(
                $"single-pass build produced no mutant catalog for SageTUI.Library.dll at {catalog}: the build couldn't "
                + $"route its compile through fsc-mutato, so it compiled plain — fsc-mutato is missing ({wrapper})");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>#865 review: fsc-mutato keeps no compile ledger, and a bail deletes the catalog, so a bail after a source
    /// edit read as "compiled without being instrumented" (the stale-assembly refusal) instead of its recorded reason.
    /// A recovery record this build wrote says the wrapper ran on the target, as a rewritten catalog does.</summary>
    [Test]
    public async Task A_recovery_record_this_build_wrote_means_the_wrapper_ran()
    {
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            var catalog = Path.Combine(root, "mutants.json");
            var record = InstrumentationRecovery.PathFor(catalog);
            var started = DateTime.UtcNow.AddMinutes(-1);

            await Assert.That(Orchestrator.WrapperRanSince(catalog, default, started)).IsFalse();
            File.WriteAllText(record, "{}");
            File.SetLastWriteTimeUtc(record, started.AddHours(-1));
            await Assert.That(Orchestrator.WrapperRanSince(catalog, default, started)).IsFalse();
            File.SetLastWriteTimeUtc(record, DateTime.UtcNow);
            await Assert.That(Orchestrator.WrapperRanSince(catalog, default, started)).IsTrue();

            // A catalog rewritten since its pre-build stamp is the other sign, as before.
            File.Delete(record);
            File.WriteAllText(catalog, "[]");
            await Assert.That(Orchestrator.WrapperRanSince(catalog, File.GetLastWriteTimeUtc(catalog), started))
                .IsFalse();
            await Assert.That(Orchestrator.WrapperRanSince(catalog, started.AddHours(-2), started)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("Debug/net8.0", "Debug/net10.0")]
    [Arguments("debug_net8.0", "debug_net10.0")]
    // A RuntimeIdentifier puts the RID below the TFM; the TFM directory is still the one to swap.
    [Arguments("Debug/net8.0/linux-x64", "Debug/net10.0/linux-x64")]
    [Arguments("debug_net8.0_linux-x64", "debug_net10.0_linux-x64")]
    public async Task Forcing_the_compile_reaches_the_assembly_of_every_tfm(string asked, string built)
    {
        // #522: the tests' build compiles the target TFM they reference, not necessarily the one --tf names.
        var objDll = Path.Combine("/r", "obj", "mutato", asked, "SampleLib.dll");
        var all = Orchestrator.ObjAssembliesOfEveryTfm(objDll, "net8.0", ["net8.0", "net10.0", "netstandard2.0"])
            .Select(p => p.Replace('\\', '/')).ToList();
        await Assert.That(all).Contains($"/r/obj/mutato/{built}/SampleLib.dll");
        await Assert.That(all).Contains($"/r/obj/mutato/{asked}/SampleLib.dll");
        await Assert.That(all.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments("/r/obj/custom/SampleLib.dll")]
    // A TFM-named directory above a TFM-less output tree is someone else's, not this target's TFM.
    [Arguments("/repo/net8.0/obj/custom/SampleLib.dll")]
    public async Task No_directory_naming_the_tfm_forces_only_the_assembly_itself(string objDll)
    {
        await Assert.That(Orchestrator.ObjAssembliesOfEveryTfm(objDll, "net8.0", ["net8.0", "net10.0"]).ToList())
            .IsEquivalentTo(new[] { objDll });
    }

    [Test]
    [Arguments("net8.0", ".NETCoreApp,Version=v10.0", ".NETCoreApp,Version=v10.0")]
    [Arguments("net10.0", ".NETCoreApp,Version=v10.0", null)]
    [Arguments("net48", ".NETFramework,Version=v4.8", null)]
    [Arguments("netstandard2.0", ".NETCoreApp,Version=v10.0", null)]
    [Arguments("net8.0", "", null)]
    public async Task A_tf_the_tests_dont_load_is_named(string tf, string loaded, string? said)
    {
        await Assert.That(Orchestrator.TfMismatch(tf, loaded)).IsEqualTo(said);
    }

    [Test]
    [Arguments("debug", "net7.0")] // artifacts output, one TFM: no TFM in the pivot (Pidgin, #574)
    [Arguments("debug_net10.0", "net10.0")] // artifacts output, several TFMs (Kevlar, #395)
    public async Task Never_built_artifacts_tree_is_not_suspicious(string pivot, string tf)
    {
        // UseArtifactsOutput puts the configuration and TFM in ONE directory under obj/mutato, so the
        // directory above it is obj/mutato itself, which exists before the first build ever runs.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato"));
            var objDll = Path.Combine(root, "obj", "mutato", pivot, "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll, tf)).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("debug", "net7.0", "debug")] // an earlier build left the pivot, but not the assembly
    [Arguments("debug_net10.0", "net10.0", "debug_net8.0")] // a sibling TFM built (#78's shape)
    [Arguments("debug_net10.0", "net10.0", "Debug_net9.0")] // pivots compare without case
    public async Task Artifacts_outputs_of_this_configuration_keep_the_warning_armed(
        string pivot,
        string tf,
        string built)
    {
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato", built));
            var objDll = Path.Combine(root, "obj", "mutato", pivot, "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll, tf)).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("debug_net10.0", "net10.0", "release_net10.0")]
    [Arguments("debug", "net7.0", "release")]
    public async Task Another_configurations_artifacts_do_not_arm_it(string pivot, string tf, string built)
    {
        // A Release build cannot make the Debug compile up to date, as in the standard layout.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato", built));
            var objDll = Path.Combine(root, "obj", "mutato", pivot, "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll, tf)).IsFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Sibling_tfm_outputs_keep_the_warning_armed()
    {
        // The genuine hazard (#78's shape): a previous build produced net9.0 outputs, the
        // derived path says net10.0 — the delete misses, the real assembly stays up to
        // date, and the run must warn that instrumentation may be skipped.
        var root = Directory.CreateTempSubdirectory("mutato-skip-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "obj", "mutato", "Debug", "net9.0"));
            var objDll = Path.Combine(root, "obj", "mutato", "Debug", "net10.0", "SampleLib.dll");
            await Assert.That(Orchestrator.UpToDateSkipPlausible(objDll, "net10.0")).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments(true, false, true)] // the build left the target alone: its compile may have been skipped
    [Arguments(true, true, false)] // #772: the first build after a TFM change compiled it, so nothing was skipped
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    public async Task The_warning_waits_for_the_build_to_leave_the_target_uncompiled(
        bool suspected,
        bool compiled,
        bool warns)
    {
        // Before the build, a missing assembly beside an earlier one only says the compile COULD be skipped; the
        // build then says whether it was.
        var warning = Orchestrator.ObjMissingWarning("/r/obj/mutato/Debug/net10.0/SampleLib.dll", suspected, compiled);
        await Assert.That(warning is not null).IsEqualTo(warns);
        if (warns)
        {
            await Assert.That(warning!).Contains("/r/obj/mutato/Debug/net10.0/SampleLib.dll");
        }
    }
}
