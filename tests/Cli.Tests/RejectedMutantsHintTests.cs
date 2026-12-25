using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A build step after csc (a Fody weaver) that fails on a mutated file fails the whole build: recovery reads only the
/// compiler's errors. The build-failed message then names the file as <c>--exclude-files</c> takes it.
/// </summary>
public class RejectedMutantsHintTests
{
    const string Mutants = "/repo/src/DotNext/obj/mutato/Debug/net10.0/mutants/";

    static string Weaver(string file, string at = "(132,13,132,103)") =>
        $"8:2>{Mutants}{file}{at}: error : Fody/InlineIL: The result of the IL.Return method should be immediately returned";

    [Test]
    public async Task A_weaver_error_names_each_mutated_file_once_and_the_option()
    {
        var hint = BuildTooling.RejectedMutantsHint(string.Join("\r\n",
            Weaver("Runtime/AdvancedHelpers.RuntimeHelpers.cs"),
            Weaver("Runtime/AdvancedHelpers.RuntimeHelpers.cs", "(140,67,140,178)"),
            Weaver("My Types/List.cs")));

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            "--exclude-files \"Runtime/AdvancedHelpers.RuntimeHelpers.cs,My Types/List.cs\"");
        await Assert.That(hint.Split('\n').Count(l => l.Trim() == "Runtime/AdvancedHelpers.RuntimeHelpers.cs"))
            .IsEqualTo(1).Because(hint);
    }

    [Test]
    [Arguments("Runtime/AdvancedHelpers.RuntimeHelpers.cs", "/repo/src/DotNext/Runtime/AdvancedHelpers.RuntimeHelpers.cs")]
    [Arguments("_external/0A1B2C3D/Shared.cs", "/repo/src/Common/Shared.cs")]
    [Arguments("mutants/Zoo.cs", "/repo/src/DotNext/mutants/Zoo.cs")]
    public async Task The_suggested_glob_matches_the_source_file(string mutated, string source)
    {
        var hint = BuildTooling.RejectedMutantsHint(Weaver(mutated))!;

        var globs = hint.Split("--exclude-files \"")[1].TrimEnd().TrimEnd('"');
        await Assert.That(Mutato.FileGlob.InScope(source, [], Mutato.FileGlob.Split(globs))).IsFalse().Because(hint);
    }

    [Test]
    public async Task A_windows_path_is_read_too()
    {
        var hint = BuildTooling.RejectedMutantsHint(
            @"C:\repo\DotNext\obj\mutato\Debug\net10.0\mutants\Threading\Atomic.cs(3,1): error : Fody: no");

        await Assert.That(hint!).Contains("--exclude-files \"Threading/Atomic.cs\"");
    }

    [Test]
    [Arguments("/repo/src/DotNext/Threading/Atomic.cs(3,1): error : Fody: no")]
    [Arguments(Mutants + "Threading/Atomic.cs(3,1): error CS1002: ; expected")]
    [Arguments(Mutants + "__MutantContext.g.cs(3,1): error : Fody: no")]
    [Arguments("")]
    public async Task No_hint_for_other_errors(string errors) =>
        await Assert.That(BuildTooling.RejectedMutantsHint(errors)).IsNull();
}
