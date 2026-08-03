using System.Diagnostics;

namespace Mutato.Cli;

/// <summary>
/// Environment hygiene for the processes that RUN THE SUITE — warm workers and cold
/// one-shots. Mutation testing fails tests by design, so anything a framework does "on
/// failure" fires on nearly every run of a healthy suite. Left alone, those side effects
/// range from annoying (a diff tool popping per mutant) to actively misleading (a green
/// CI job whose summary is full of red). Scrub the triggers at spawn.
/// </summary>
internal static class TestHostEnv
{
    public static void Scrub(ProcessStartInfo psi)
    {
        // Verify-based snapshot tests pop a diff tool and write the clipboard on failure.
        psi.Environment["DiffEngine_Disabled"] = "true";
        psi.Environment["Verify_DisableClipboard"] = "true";

        // The GitHub Actions job summary. Test frameworks that ship a GitHub reporter (TUnit's
        // is on by default) APPEND a results section to $GITHUB_STEP_SUMMARY at end of run, so a
        // mutation run posts one section per mutant — and every KILLED mutant, i.e. the outcome
        // we want, renders as a red "❌ <suite> — 1 failed". The job passes and its summary reads
        // like a failure. Drop the sink: the run's own report is mutato's summary.
        psi.Environment.Remove("GITHUB_STEP_SUMMARY");
    }
}
