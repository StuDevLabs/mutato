namespace Cli.Tests;

/// <summary>
/// The ALC-isolation boundary contract must stay corlib-only: it is the one shared
/// type identity between the default and the isolated MTP host context, so ANY
/// non-framework reference (worst of all an MTP one) would reintroduce the version
/// coupling the isolation exists to remove (renovate #64). Moved here from
/// Engine.Tests — it is pure reflection over the built dll, no subprocess.
/// </summary>
public class HostContractTests
{
    [Test]
    public async Task Host_contract_references_only_the_framework()
    {
        // Mutato.HostContract.dll flows into this test's output via the Mutato.Cli
        // project reference — the same assembly that ships beside the CLI.
        var contractDll = Path.Combine(AppContext.BaseDirectory, "Mutato.HostContract.dll");
        await Assert
            .That(File.Exists(contractDll))
            .IsTrue()
            .Because("Mutato.HostContract.dll not found beside the tests: " + contractDll);

        var refs = System
            .Reflection
            .Assembly
            .LoadFile(contractDll)
            .GetReferencedAssemblies()
            .Select(a => a.Name!)
            .ToList();
        var foreign = refs.Where(
            n => !n.StartsWith("System.", StringComparison.Ordinal) && n != "mscorlib" && n != "netstandard").ToList();
        await Assert.That(foreign).IsEmpty().Because(
            "Mutato.HostContract must reference nothing but the framework, found: " + string.Join(", ", foreign));
    }
}
