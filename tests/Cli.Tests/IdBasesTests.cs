using System.Diagnostics;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The run's id bases (ADR 0002) and the stale builds they exist to catch (#628). Each target numbers its mutants from
/// 1, so the bases are packed end to end in the run's order; a single target sits at 0, so its ids are its catalog's.
/// The runtime half (each copy adding its base, a copy the map doesn't name failing) is in Rewriter.Tests' IdBaseTests.
/// </summary>
public class IdBasesTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-idbases-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    [Test]
    public async Task Bases_pack_the_targets_end_to_end_in_the_order_given()
    {
        var bases = IdBases.Assign([("A", 5), ("B", 3), ("Empty", 0), ("C", 7)]);

        await Assert.That(bases.Variable).IsEqualTo("A:0|B:5|Empty:8|C:8");
        await Assert.That(MutantContext.IdBaseOf(bases.Variable, "C")).IsEqualTo(8);
    }

    [Test]
    public async Task A_single_target_keeps_its_catalog_ids()
    {
        await Assert.That(IdBases.Single("Lib").Variable).IsEqualTo("Lib:0");
        await Assert.That(MutantContext.IdBaseOf(IdBases.Single("Lib").Variable, "Lib")).IsEqualTo(0);
    }

    [Test]
    public async Task A_test_process_gets_the_map_and_an_unknown_one_clears_an_inherited_one()
    {
        var psi = new ProcessStartInfo("dotnet");
        IdBases.ApplyTo(psi, IdBases.Single("Lib"));
        await Assert.That(psi.Environment[MutantContext.IdBasesVariable]).IsEqualTo("Lib:0");

        IdBases.ApplyTo(psi, null);
        await Assert.That(psi.Environment.ContainsKey(MutantContext.IdBasesVariable)).IsFalse();
    }

    [Test]
    public async Task The_assembly_name_is_read_from_the_assembly_not_its_file_name()
    {
        var renamed = Path.Combine(dir, "renamed.dll");
        File.Copy(typeof(IdBases).Assembly.Location, renamed);

        await Assert.That(IdBases.AssemblyNameOf(renamed)).IsEqualTo(typeof(IdBases).Assembly.GetName().Name);
        await Assert.That(IdBases.AssemblyNameOf(Path.Combine(dir, "missing.dll"))).IsNull();
    }

    InstrumentCache Cache(string? compiled) =>
        new(dir, "stamp", BuildTooling.DefaultConfiguration, compiled);

    [Test]
    public async Task A_stamp_does_not_vouch_for_an_assembly_compiled_after_it()
    {
        var dll = Path.Combine(dir, "Lib.dll");
        File.WriteAllText(dll, "woven");
        var first = Cache(dll);
        File.WriteAllText(first.CatalogPath, "[{\"Id\":1}]");
        first.Commit();
        File.SetLastWriteTimeUtc(dll, File.GetLastWriteTimeUtc(InstrumentCache.StampPath(dir, "Debug")).AddSeconds(-1));

        await Assert.That(Cache(dll).CanReuse).IsTrue();

        // Another target's run recompiled it plain (#628): the stamp and catalog are unchanged, the assembly isn't.
        File.SetLastWriteTimeUtc(dll, File.GetLastWriteTimeUtc(InstrumentCache.StampPath(dir, "Debug")).AddSeconds(1));
        await Assert.That(Cache(dll).CanReuse).IsFalse();

        // No assembly at all is no evidence: MSBuild compiles it through the wrapper, which rewrites the catalog.
        File.Delete(dll);
        await Assert.That(Cache(dll).CanReuse).IsTrue();
        await Assert.That(Cache(null).CanReuse).IsTrue();
    }

    /// <summary>After a build that recorded no compile of the target, an assembly newer than its stamp means the build
    /// compiled it without the wrapper instrumenting it, and the catalog describes the build before.</summary>
    [Test]
    public async Task A_compile_after_the_stamp_is_seen_only_while_the_stamp_stands()
    {
        var dll = Path.Combine(dir, "Lib.dll");
        File.WriteAllText(dll, "woven");
        var cache = Cache(null);
        File.WriteAllText(cache.CatalogPath, "[{\"Id\":1}]");
        cache.Commit();
        var stamped = File.GetLastWriteTimeUtc(InstrumentCache.StampPath(dir, "Debug"));

        File.SetLastWriteTimeUtc(dll, stamped.AddSeconds(-1));
        await Assert.That(cache.CompiledSinceStamp(dll)).IsFalse();
        File.SetLastWriteTimeUtc(dll, stamped.AddSeconds(1));
        await Assert.That(cache.CompiledSinceStamp(dll)).IsTrue();

        // A forced compile invalidated the stamp first: no catalog is left to be stale.
        cache.Invalidate();
        await Assert.That(cache.CompiledSinceStamp(dll)).IsFalse();
    }

    [Test]
    public async Task Each_configuration_has_its_own_stamp()
    {
        await Assert.That(InstrumentCache.StampPath(dir, "Debug")).IsEqualTo(Path.Combine(dir, "instrument.stamp"));
        await Assert.That(InstrumentCache.StampPath(dir, "Release"))
            .IsEqualTo(Path.Combine(dir, "instrument.Release.stamp"));
    }
}
