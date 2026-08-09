using System.Text.Json;
using System.Text.RegularExpressions;

namespace FscRewriter.Tests;

/// <summary>
/// #240's acceptance surface: the in-process blame front-run answers "which arms do not
/// type-check" before an <c>fsc</c> probe is spent on the question, and exactly one real
/// probe survives as the final gate.
///
/// <para>Every assertion here keys on the LOG rather than on the catalog alone, and that is
/// the whole point of the fixture. The front-run's failure mode is not a wrong catalog — the
/// probe loop behind it produces the same one either way — it is a SILENT no-op: a snapshot
/// that serves pristine content type-checks clean in milliseconds, drops nothing, and lets
/// the probe loop do exactly what it did before. Three such no-ops preceded this mechanism
/// (<c>DocumentSource</c>, snapshot-versions-on-the-legacy-checker, the lean checker), each
/// returning a plausible answer quickly. So the bar is that the new code path is PROVED
/// taken: the arms are dropped under the front-run's own name, and the probe count is 1.</para>
/// </summary>
/// <remarks>
/// Every fixture here needs the typed tier OFF: the `+`-between-string-variables shape it
/// blames on is exactly the site the typed screen removes at collection, so a concurrent
/// test holding the process-global <c>MUTATO_FSHARP_TYPES</c> at 1 would leave nothing for
/// the front-run to drop — and <see cref="Snippets.RunWrapper"/> inherits that variable into
/// the child too. Hence the same lane <c>RewriteTests</c> and <c>TypedGuardTests</c> share.
/// </remarks>
[NotInParallel(TypedTierGroup)]
public class BlameFrontRunTests
{
    private const string TypedTierGroup = "mutato-typed-tier";

    /// <summary>Puts a directive-bearing file back in scope for mutation — see the
    /// <see cref="Unattributable"/> snippet for why two fixtures here need it.</summary>
    private static Dictionary<string, string> MutateGenerated =>
        new() { ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1" };

    /// <summary>
    /// …and switches off the recovery bisect (#237) on top of it. Both fixtures below are
    /// about the ALL-OR-NOTHING handover, which is the front-run's floor and its
    /// version-skew guarantee: a pinned FCS that cannot check the project at all reports
    /// diagnostics everywhere at once and must leave the probe loop's candidate set
    /// untouched. #237 put a bisect in front of that floor — on these snippets it narrows
    /// the same diagnostics to their guilty arm instead (see <c>RecoveryBisectTests</c>) —
    /// so reaching the floor from a fixture now takes the switch, for exactly the reason
    /// the line above takes <c>MUTATE_GENERATED</c>: a fail-open backstop has to keep
    /// working whether or not today's engine can still get to it.
    /// </summary>
    private static Dictionary<string, string> NoBisect =>
        new() { ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1", ["MUTATO_FSHARP_NO_BISECT"] = "1" };

    // The corpus's one standing backstop shape, and now the front-run's: `+` between two
    // string-typed VARIABLES is collected as Arithmetic (untyped collection cannot see the
    // operands' type) and the arms that are not `+` do not exist on string. Both compilers
    // blame the mutated line, so the drop is attributable and the file survives.
    //
    // `g` carries arms nothing objects to, so the file is not emptied by the one drop: a
    // run with no surviving mutant exits before the summary line, and the probe count is
    // the number this fixture is about.
    private const string AttributableArms = """
        namespace Probe

        module P =
            let join (a: string) (b: string) =
                let s = a + b
                s.Length

            let g (n: int) = if n > 0 then n + 1 else n - 1
        """;

    // #244's mechanism in six lines, and the front-run's handover shape: a `#line` directive
    // makes the compiler blame a file that is not in the compilation at all, so nothing can
    // attribute the error to an arm. FCS blames it exactly where fsc does — which is the
    // point: the front-run is the one that meets it first, and its answer is to stand down.
    //
    // `join` comes FIRST and is attributable, so by the time the phantom diagnostic arrives
    // the front-run is holding drops it has to give back. Without it the rollback branch is
    // vacuous — the handover fires on the first diagnostic with an empty pending set, and
    // "discards every drop it made" is asserted over nothing.
    //
    // Both fixtures built on this shape run through the wrapper BINARY under
    // `MUTATO_FSHARP_MUTATE_GENERATED=1`: a directive-bearing file is generated code by
    // default now (#244's screen) and nothing in it is mutated, while the handover it used to
    // provoke is a fail-open backstop that has to keep working regardless. The switch is the
    // screen's own A/B, and a subprocess keeps a process-global out of this suite.
    private const string Unattributable = """
        namespace Probe

        module P =
            let join (a: string) (b: string) =
                let s = a + b
                s.Length

            let tail (a: string) (b: string) =
        # 1 "phantom.fs"
                let s = a + b
                s.Length
        """;

    // The file the front-run empties before the unattributable diagnostic arrives. ONE guilty
    // site (`+` between string variables again), and Arithmetic `+` carries a single arm, so
    // the file's whole candidate set falls to the first diagnostic and it is pristine again
    // while the rest of the check's diagnostics are still unread — which is the state the
    // front-run used to read as "nothing of ours here". The comment block is padding with a
    // purpose: the redirected diagnostic below
    // carries a COLUMN from the file it was really in, and `offsetAt` does not clamp to the
    // end of a line, so the header has to be wide enough that an early line plus that column
    // still cannot reach into the schema's spans.
    private const string BlamedSource = """
        namespace Probe

        // A header wide enough that no early-line offset can reach the schema below it, so
        // "a line no span covers" is a property of this fixture rather than a hope. The
        // diagnostic redirected into this file lands here, in the prose, where the front-run
        // must read it as an error it cannot attribute to any arm of ours.

        module Blamed =

            let join (a: string) (b: string) =
                let s = a + b
                s.Length
        """;

    // The hole the empty-`Cands` skip used to leave (PR #271 review). The probe loop below
    // carries the same-looking skip safely because it RE-COMPILES after every revert — a
    // diagnostic it ignores comes back next pass if it was real. The front-run is ONE check,
    // so a diagnostic it ignores is ignored for good.
    //
    // `Blamed.fs` compiles first and is emptied by its own arms. This file then hands the
    // checker an error it redirects INTO `Blamed.fs` with `#line`, at a line no span of that
    // file covers — the shape a version-skewed FCS produces for real, and one the probe
    // behind it cannot see. The front-run has to stand down rather than keep the drops it is
    // holding, or the all-or-nothing guarantee is only a guarantee for files with arms left.
    //
    // The redirect names its target by ABSOLUTE path (see `Snippets.DirToken`): a relative
    // `#line` name resolves against the compiler's working directory, and a fixture whose
    // phantom path missed the real file would pass on the "outside the mutated files" branch
    // this one is not about.
    private const string SameFileAfterEmptying = """
        namespace Probe

        module P =
            let tail (a: string) (b: string) =
        # 1 "$DIR$/Blamed.fs"
                let s = a + b
                s.Length
        """;

    // Nothing to blame at all: every arm type-checks. The front-run's job here is to reach
    // zero errors and get out of the way, which is what makes the probe count meaningful in
    // the fixture above — a mechanism that added a probe pass on a clean project would be
    // paying for itself out of the wrong pocket.
    private const string Clean = """
        namespace Probe

        module P =
            let g (a: int) (b: int) = if a > b then a + 1 else b - 1
        """;

    [Test]
    public async Task Attributable_arms_are_dropped_in_process_and_the_probe_runs_once()
    {
        var r = Snippets.Rewrite(AttributableArms);

        var frontRunDrops = r.Log.Count(l => l.Contains("blame front-run dropped mutant"));
        await Assert.That(frontRunDrops).IsGreaterThan(0).Because(
            $"the string `+` arms were expected to fall to the front-run:\n{r.Dump()}");

        // The bar that separates a working front-run from a silent no-op: the probe found
        // NOTHING left to blame, so no arm carries the backstop's name.
        await Assert.That(r.Log.Any(l => l.Contains("backstop dropped"))).IsFalse().Because(
            $"an arm reached the real fsc that the front-run should have taken:\n{r.Dump()}");
        await Assert.That(r.Log.Any(l => l.Contains("1 probe pass(es)"))).IsTrue().Because(
            $"the surviving set was not confirmed in a single probe:\n{r.Dump()}");

        // The catalog is the pre-change one — the front-run re-prices the question, it does
        // not re-answer it. Only `+` survives its own site.
        var recovery = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        var f = recovery.For("Snippet.fs");
        await Assert.That(recovery.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(f.Kept).IsEqualTo(r.Catalog.Count).Because(r.Dump());
        await Assert.That(f.Collected - f.Kept).IsEqualTo(frontRunDrops).Because(r.Dump());
        await Assert.That(f.Losses.Single(l => l.Reason == "backstop").Dropped)
            .IsEqualTo(frontRunDrops).Because(r.Dump());
    }

    [Test]
    public async Task An_unattributable_error_hands_the_untouched_candidate_set_to_the_probe()
    {
        var r = Snippets.RunWrapper(Unattributable, extraEnv: NoBisect);
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        await Assert.That(r.Log.Any(l => l.Contains("blame front-run handed over"))).IsTrue()
            .Because($"the front-run kept a verdict it had no standing to make:\n{dump}");

        // All-or-nothing: a front-run that could not finish discards the drops it did make,
        // so the loss recorded against this file is the probe's whole-project bail and not a
        // half-narrowed set the front-run left behind. This is the version-skew guarantee —
        // a pin that cannot check the project at all lands here, everywhere at once.
        //
        // The count has to be POSITIVE or the guarantee is untested: a handover on the first
        // diagnostic discards an empty set, and "in-process drop(s) discarded" is in the log
        // either way.
        var discarded = r.Log.Select(l => Regex.Match(l, @"(\d+) in-process drop\(s\) discarded"))
            .FirstOrDefault(m => m.Success) ?? throw new InvalidOperationException(dump);
        await Assert.That(int.Parse(discarded.Groups[1].Value)).IsGreaterThan(0).Because(
            $"`join` was expected to fall before the phantom diagnostic arrived:\n{dump}");
        await Assert.That(r.Log.Any(l => l.Contains("blame front-run dropped mutant"))).IsFalse()
            .Because($"a discarded front-run still committed a drop:\n{dump}");

        // …and the restored set is the one the probe then works from: it re-drops `join`'s
        // arms under its own name before the same phantom diagnostic bails it out. That is
        // the untouched-candidate-set half of the claim — a rollback that dropped the arms
        // from the emitted set as well would leave the probe nothing to blame here.
        await Assert.That(r.Log.Count(l => l.Contains("backstop dropped mutant")))
            .IsEqualTo(int.Parse(discarded.Groups[1].Value)).Because(
                $"the probe did not re-make every drop the front-run gave back:\n{dump}");

        var recovery = r.Recovery ?? throw new InvalidOperationException(dump);
        await Assert.That(recovery.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
    }

    [Test]
    public async Task An_unattributable_error_in_an_emptied_file_still_hands_over()
    {
        var r = Snippets.RunWrapper(SameFileAfterEmptying, extraEnv: NoBisect,
            extraSources: ("Blamed.fs", BlamedSource));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        // Both halves of the shape have to be PROVED, or the fixture passes on the
        // pre-existing handover branch and tests nothing:
        //   · the diagnostic was matched to `Blamed.fs` — "unattributable in", not "outside the
        //     mutated files";
        //   · and it arrived after that file had already run out of arms, which is what the
        //     discarded count being positive says.
        var handover = r.Log.FirstOrDefault(l => l.Contains("blame front-run handed over"));
        await Assert.That(handover).IsNotNull().Because(
            $"a diagnostic no span covers was swallowed because the file it landed in had "
            + $"already run out of arms:\n{dump}");
        await Assert.That(handover!).Contains("unattributable in").Because(
            $"the redirected diagnostic did not land on `Blamed.fs` at all:\n{dump}");

        var discarded = Regex.Match(handover!, @"(\d+) in-process drop\(s\) discarded");
        await Assert.That(int.Parse(discarded.Groups[1].Value)).IsGreaterThan(0).Because(
            $"`Blamed.fs` was expected to empty before the redirected diagnostic arrived:\n{dump}");
        await Assert.That(r.Log.Any(l => l.Contains("blame front-run dropped mutant"))).IsFalse()
            .Because($"a discarded front-run still committed a drop:\n{dump}");

        // …and the run ends where it ends today: nothing here is attributable to the real
        // compiler either, so the probe bails the whole project rather than the front-run
        // quietly deciding half of it.
        var recovery = r.Recovery ?? throw new InvalidOperationException(dump);
        await Assert.That(recovery.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
    }

    [Test]
    public async Task A_clean_project_still_costs_exactly_one_probe()
    {
        var r = Snippets.Rewrite(Clean);

        await Assert.That(r.Log.Any(l => l.Contains("phase blame front-run"))).IsTrue().Because(
            $"the front-run did not run at all:\n{r.Dump()}");
        await Assert.That(r.Log.Any(l => l.Contains("0 arm(s) dropped"))).IsTrue().Because(
            $"a clean project lost an arm in process:\n{r.Dump()}");
        await Assert.That(r.Log.Any(l => l.Contains("1 probe pass(es)"))).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    /// <summary>
    /// The A/B the mechanism has to survive: with the front-run switched off the run falls
    /// back to today's probe loop, and the catalog is byte-identical. Run through the
    /// wrapper BINARY, because that is the only surface where an env switch is a real
    /// switch rather than a variable the harness sets for itself.
    /// </summary>
    [Test]
    public async Task The_off_switch_reproduces_the_probe_loop_byte_for_byte()
    {
        // The "on" half states the default rather than inheriting it, so the pair stays an
        // A/B even when the whole suite is run with the switch flipped.
        var on = Snippets.RunWrapper(AttributableArms,
            extraEnv: new Dictionary<string, string> { ["MUTATO_FSHARP_NO_FRONTRUN"] = "0" });
        var off = Snippets.RunWrapper(AttributableArms,
            extraEnv: new Dictionary<string, string> { ["MUTATO_FSHARP_NO_FRONTRUN"] = "1" });

        await Assert.That(on.ExitCode).IsEqualTo(0).Because(on.Output);
        await Assert.That(off.ExitCode).IsEqualTo(0).Because(off.Output);

        static string Ids(string catalog) => string.Join(",", JsonSerializer
            .Deserialize<List<FsMutant>>(catalog)!
            .Select(m => $"{m.Id}:{m.Category}:{m.Symbol}@{m.StartLine},{m.StartColumn}"));

        await Assert.That(Ids(on.Catalog)).IsEqualTo(Ids(off.Catalog)).Because(
            string.Join("\n", on.Log.Concat(off.Log)));

        // …and the two runs took different routes to it, which is what makes the equality
        // above evidence rather than a tautology.
        await Assert.That(on.Log.Any(l => l.Contains("blame front-run dropped mutant"))).IsTrue()
            .Because(string.Join("\n", on.Log));
        await Assert.That(off.Log.Any(l => l.Contains("backstop dropped mutant"))).IsTrue()
            .Because(string.Join("\n", off.Log));
        await Assert.That(off.Log.Any(l => l.Contains("phase blame front-run"))).IsFalse()
            .Because(string.Join("\n", off.Log));
    }
}
