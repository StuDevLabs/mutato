namespace FscRewriter.Tests;

/// <summary>
/// #287's recovery: a probe that will not finish is NARROWED to the files that will not
/// compile, and only bails if that pins nothing.
///
/// <para>#285 bounded the probe and bailed on expiry, reading a non-answer as "nothing to
/// blame and nothing to narrow". The first half stands — no arm is named and none can be —
/// but the second does not, and FSharp.Stats is the proof: <c>Fitting/NonLinearRegression.fs</c>
/// alone never compiles, while the other 99 files of that library ship 6,494 mutants in 87
/// seconds. Nothing is wrong with any arm; one file renders 74 KB of source as 6.5 MB,
/// because the Sel-chain copies a site's whole slice per arm and that file's sites nest 12
/// deep. Reverting the file is the smallest move that helps, and a file-granular bisect
/// over KILLABLE out-of-process passes is the only way to find it — the in-process check's
/// cancellation stops the caller, not the solver (#285).</para>
/// </summary>
/// <remarks>
/// Every fixture runs the wrapper BINARY, for the reason <see cref="CheckBoundTests"/> gives:
/// the bounds are read from the environment, and the child inherits this process's
/// environment — hence the shared lane, so a concurrent <c>MUTATO_FSHARP_TYPES</c> cannot
/// screen these arms out at collection.
///
/// <para><c>MUTATO_FSHARP_PROBE_BOUND_MS=1</c> is how a hang is reached in a fixture: it is
/// not a smaller version of 15 minutes, it is the same branch in milliseconds. Every
/// narrowing pass then expires too — the per-pass bound is clamped to the bound whose expiry
/// triggered the narrowing — so the bisect convicts everything, which is the honest answer
/// to "no subset of these files compiles". What that pins is the MECHANISM: the reference
/// compile, the reverts, the sidecar rows and the budget.</para>
///
/// <para>It cannot pin the point of the whole feature, though — a run that RECOVERS — because
/// a blanket timeout is also what a narrowing that always returned every file would produce.
/// That case needs a compiler that hangs on ONE file and answers on the others, which no
/// bound over the real fsc can arrange deterministically. <see cref="StubFsc"/> is that
/// compiler: a real out-of-process `dotnet &lt;dll&gt; @rsp` compiler, standing in through the
/// same <c>MUTATO_REAL_FSC</c> hook the wrapper always uses, which returns instantly and
/// cleanly unless the argv it is handed carries a SPLICED copy of one named file — in which
/// case it never returns, exactly as FSharp.Stats' one pathological file behaves.</para>
/// </remarks>
[NotInParallel(TypedTierGroup)]
public class SpliceNarrowingTests
{
    /// <summary>MUTATO_FSHARP_TYPES is process-global, so the tier's on/off tests share a lane.</summary>
    private const string TypedTierGroup = "mutato-typed-tier";

    private const string First = """
        namespace Probe

        module A =
            let step (n: int) = n + 1
            let back (n: int) = n - 1
        """;

    private const string Second = """
        namespace Probe

        module B =
            let twice (n: int) = n * 2
        """;

    private static Dictionary<string, string> Env(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>The front-run is off throughout: it answers everything on snippets this size,
    /// and the probe is the gate under test.</summary>
    private static Dictionary<string, string> Hang(params (string Key, string Value)[] extra) =>
        Env([("MUTATO_FSHARP_NO_FRONTRUN", "1"), ("MUTATO_FSHARP_PROBE_BOUND_MS", "1"), .. extra]);

    [Test]
    public async Task A_probe_that_will_not_finish_is_narrowed_to_files_before_the_run_bails()
    {
        var r = Snippets.RunWrapper(First, extraEnv: Hang(), extraSources: ("Second.fs", Second));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        // The reference compile is the first thing the narrowing does, and it must NOT be
        // bounded by the probe switch: the switch bounds a pathological MUTATED compile, and
        // this one is the project exactly as the user's own build compiles it. At a probe
        // bound of 1ms, a reference that shared it would die and there would be no header.
        var header = r.Log.SingleOrDefault(l => l.Contains("splice narrowing:") && l.Contains("reference compile"))
            ?? throw new InvalidOperationException($"the narrowing never measured a reference:\n{dump}");
        await Assert.That(header).Contains("MUTATO_FSHARP_NO_NARROW").Because(
            $"a phase this expensive has to name its own switch:\n{dump}");

        // Both files go, because at a 1ms pass bound no subset of them compiles. That is the
        // narrowing telling the truth about what it measured, not a failure of it.
        var reverts = r.Log.Where(l => l.Contains("splice narrowing reverted whole file")).ToArray();
        await Assert.That(reverts.Length).IsEqualTo(2).Because($"expected both files reverted:\n{dump}");

        // Attributable, per #287's acceptance: a whole-file revert is a legitimate answer,
        // and it goes into the recovery sidecar AS one, with its count and its reason.
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);
        foreach (var name in new[] { "Snippet.fs", "Second.fs" })
        {
            var loss = Array.Find(rec.For(name).Losses, l => l.Reason == "splice narrowing")
                ?? throw new InvalidOperationException($"no narrowing loss for {name}:\n{dump}");
            await Assert.That(loss.Reverted).IsTrue().Because(dump);
            await Assert.That(loss.Dropped).IsGreaterThan(0).Because(dump);
            await Assert.That(loss.Diagnostic).Contains("did not compile within").Because(
                $"a revert nobody can read back is not attributable:\n{dump}");
        }

        // Bounded, and it says by how much. This is the reclaimability half: every pass is an
        // out-of-process compile that is killed and reaped on expiry, so the phase converges
        // and stops instead of accumulating abandoned work the way an in-process bisect did.
        var budget = int.Parse(header.Split("budget ")[1].Split(' ')[0]);
        var tail = r.Log.SingleOrDefault(l => l.Contains("phase splice narrowing"))
            ?? throw new InvalidOperationException($"the narrowing never reported a phase:\n{dump}");
        var passes = int.Parse(tail.Split('(')[1].Split(' ')[0]);
        await Assert.That(passes).IsLessThanOrEqualTo(budget).Because($"the narrowing overran its budget:\n{dump}");

        // #285's bail is still the floor: nothing compiles here, so the run fails OPEN.
        await Assert.That(r.Log.Any(l => l.Contains("BAIL to pass-through"))).IsTrue().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("bail").Because(dump);
    }

    /// <summary>
    /// The path the feature exists for, and the one a blanket timeout cannot show: ONE file
    /// will not compile, the rest will, so the narrowing reverts that file ALONE and the run
    /// finishes — with the other file's mutants in the catalog — instead of bailing the whole
    /// project to pass-through. This is FSharp.Stats in miniature.
    /// </summary>
    [Test]
    public async Task One_pathological_file_is_reverted_and_the_rest_of_the_run_survives()
    {
        // 5s is not a hang bound, it is a fixture bound: the stub answers in the time it takes
        // to start a dotnet app, so every HEALTHY pass has ~15x headroom on a loaded runner,
        // and the two passes that do expire cost 5s each rather than 15 minutes.
        var r = Snippets.RunWrapper(First, extraEnv: Env(
            ("MUTATO_FSHARP_NO_FRONTRUN", "1"),
            ("MUTATO_FSHARP_PROBE_BOUND_MS", "5000"),
            ("MUTATO_REAL_FSC", StubFsc("Second.fs"))), extraSources: ("Second.fs", Second));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        // ONE file, and the right one. The size prior orders the passes and never votes: the
        // verdict here is the measurement — the pass with Second.fs spliced expired, and one
        // without it did not.
        var reverts = r.Log.Where(l => l.Contains("splice narrowing reverted whole file")).ToArray();
        await Assert.That(reverts.Length).IsEqualTo(1).Because($"expected exactly one revert:\n{dump}");
        await Assert.That(reverts[0]).Contains("Second.fs").Because($"the wrong file was reverted:\n{dump}");

        var rec = r.Recovery ?? throw new InvalidOperationException(dump);
        var bad = rec.For("Second.fs");
        var narrowed = Array.Find(bad.Losses, l => l.Reason == "splice narrowing")
            ?? throw new InvalidOperationException($"no narrowing loss for Second.fs:\n{dump}");
        await Assert.That(narrowed.Reverted).IsTrue().Because(dump);
        await Assert.That(bad.Kept).IsEqualTo(0).Because($"a reverted file keeps nothing:\n{dump}");

        // The whole point: the OTHER file is untouched. A file-granular narrowing that took
        // the project with it would be no better than the bail it replaces.
        var good = rec.For("Snippet.fs");
        await Assert.That(Array.Exists(good.Losses, l => l.Reason == "splice narrowing")).IsFalse().Because(
            $"the healthy file lost arms to the narrowing:\n{dump}");
        await Assert.That(good.Kept).IsGreaterThan(0).Because($"the healthy file kept nothing:\n{dump}");
        await Assert.That(r.Catalog).Contains("Snippet.fs").Because($"no surviving mutants in the catalog:\n{dump}");
        await Assert.That(r.Catalog).DoesNotContain("Second.fs").Because(
            $"a reverted file's mutants would report as phantom survivors:\n{dump}");

        // And the run SUCCEEDS — no bail, and the compile the SDK is waiting on returns 0.
        await Assert.That(r.Log.Any(l => l.Contains("BAIL to pass-through"))).IsFalse().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(dump);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    /// <summary>
    /// A stand-in fsc that hangs on exactly one file: instant and clean for every argv, except
    /// one that lists a SPLICED copy of <paramref name="hangOn"/> (spliced = the schemata's own
    /// <c>Mutato.MutantContext.Sel</c> is in the text, which is what tells a rewritten source
    /// from the original the narrowing reverts it to).
    /// </summary>
    /// <remarks>
    /// It is a real compiler process — <c>dotnet stub-fsc.dll @rsp</c>, launched through the
    /// wrapper's own <c>MUTATO_REAL_FSC</c> hook — so the pass it hangs is killed and reaped by
    /// the same watchdog that kills a real one. Compiled here rather than shipped as a project
    /// because the fixture that needs it is the only thing that will ever run it.
    ///
    /// <para>No deps.json is written on purpose: without one the host probes the app directory,
    /// which is how the copied FSharp.Core resolves.</para>
    /// </remarks>
    private static string StubFsc(string hangOn)
    {
        var dir = Directory.CreateTempSubdirectory("fsrw stub ").FullName;
        var src = Path.Combine(dir, "StubFsc.fs");
        File.WriteAllText(src, $$"""
            module Mutato.Tests.StubFsc

            open System.IO
            open System.Threading

            [<EntryPoint>]
            let main argv =
                let lines =
                    argv |> Array.collect (fun (a: string) ->
                        if a.StartsWith "@" then File.ReadAllLines(a.Substring 1) else [| a |])
                let isSplicedHangFile (l: string) =
                    not (l.StartsWith "-")
                    && Path.GetFileName l = "{{hangOn}}"
                    && (try (File.ReadAllText l).Contains "Mutato.MutantContext.Sel" with _ -> false)
                if Array.exists isSplicedHangFile lines then Thread.Sleep Timeout.Infinite
                0
            """);

        var (dotnet, fscDll) = Snippets.Toolchain;
        var dll = Path.Combine(dir, "stub-fsc.dll");
        Snippets.Compile(dotnet, fscDll, dir, "stub.rsp",
            ["--target:exe", "--targetprofile:netcore", "--noframework", "--debug-", $"-o:{dll}", src,
             .. Snippets.PlatformRefs.Select(p => "-r:" + p)],
            "the stub fsc failed to compile");

        var runtimeDir = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), """
            {"runtimeOptions":{"tfm":"$TFM$","rollForward":"latestMinor","framework":{"name":"Microsoft.NETCore.App","version":"$VER$"}}}
            """.Replace(
            "$TFM$",
            $"net{Environment.Version.Major}.0").Replace("$VER$", runtimeDir.Name));
        var fsharpCore = Snippets.PlatformRefs.First(p => Path.GetFileName(p) == "FSharp.Core.dll");
        File.Copy(fsharpCore, Path.Combine(dir, "FSharp.Core.dll"), overwrite: true);
        return dll;
    }

    [Test]
    public async Task No_narrow_restores_the_285_bail()
    {
        // The A/B, and the same shape and reason as MUTATO_FSHARP_NO_BISECT (#237) and
        // NO_FRONTRUN (#240): the engine one release back stays reachable from a fixture.
        var r = Snippets.RunWrapper(First, extraEnv: Hang(("MUTATO_FSHARP_NO_NARROW", "1")),
            extraSources: ("Second.fs", Second));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        await Assert.That(r.Log.Any(l => l.Contains("splice narrowing"))).IsFalse().Because(
            $"NO_NARROW=1 still narrowed:\n{dump}");
        var bail = r.Log.SingleOrDefault(l => l.Contains("BAIL to pass-through"))
            ?? throw new InvalidOperationException($"no bail line:\n{dump}");
        await Assert.That(bail).Contains("fsc probe did not finish").Because(dump);
    }
}
