using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Engine.Tests;

/// <summary>
/// Incident (found running against Shouldly): the injected runtime — MutantContext plus
/// the guard exceptions — is compiled INTO the target assembly. When those top-level
/// types were <c>public</c> they landed on the target's PUBLIC API surface and broke two
/// of the most common .NET convention-test patterns on a clean baseline: a public-API
/// approval test (PublicApiGenerator: <c>ApprovePublicApi.ShouldlyApi</c>) saw an extra
/// <c>namespace Mutator { public static class MutantContext … }</c>, and a
/// reflect-over-types test went red with "All exception types must be covered … Missing:
/// MutationLoopException, MutationTimeoutException, MutationBudgetException".
///
/// The injected copy is only ever called from within the same assembly, and cross-copy
/// state is shared through corlib-typed AppDomain cells (never a direct type reference),
/// so it needs no more than assembly-INTERNAL visibility. RuntimeVisibilityRewriter
/// demotes it at injection time; this pins that so the runtime can never leak back onto a
/// mutated target's public surface. (The standalone Mutator.Runtime.dll stays public — a
/// separate compile, unaffected.)
/// </summary>
public class InjectedRuntimeVisibilityTests
{
    [Fact]
    public void Injected_runtime_types_are_internal_in_the_target_assembly()
    {
        // A --baseline-only run still performs the single-pass instrumented build, so the
        // instrumented target assembly lands next to the tests dll — cheaper than a sweep.
        Harness.CleanFixture("KnownVerdicts");
        var fx = Harness.Fixture("KnownVerdicts");
        var r = Harness.Mutate("KnownVerdicts",
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--baseline-only");
        Assert.False(r.TimedOut, "mutate timed out:\n" + r.Merged);
        Assert.True(r.ExitCode == 0, $"--baseline-only exited {r.ExitCode}:\n" + r.Merged);

        var targetDll = Path.Combine(fx, "KnownVerdicts.Tests", "bin", "Debug", "net10.0", "KnownVerdicts.dll");
        Assert.True(File.Exists(targetDll), "instrumented target assembly not found: " + targetDll);

        var (publicTypes, allTypes) = TypeNames(targetDll);

        // The runtime really is woven in (else the assertion below would pass vacuously)…
        Assert.Contains("Mutator.MutantContext", allTypes);

        // …but NONE of it may be public.
        var leaked = publicTypes.Where(n => n.StartsWith("Mutator.", StringComparison.Ordinal)).ToList();
        Assert.True(leaked.Count == 0,
            "injected runtime types must be internal, but these are public on the target's API surface:\n  " +
            string.Join("\n  ", leaked));
    }

    /// <summary>(public top-level type names, all type names) read straight from the PE
    /// metadata — no assembly load, so the target framework / deps never matter.</summary>
    private static (List<string> Public, List<string> All) TypeNames(string dll)
    {
        using var fs = File.OpenRead(dll);
        using var pe = new PEReader(fs);
        var mr = pe.GetMetadataReader();
        var pub = new List<string>();
        var all = new List<string>();
        foreach (var handle in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(handle);
            var ns = mr.GetString(td.Namespace);
            var name = mr.GetString(td.Name);
            var full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            all.Add(full);
            if ((td.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
            {
                pub.Add(full);   // top-level public only (nested-public has a different flag)
            }
        }

        return (pub, all);
    }
}
