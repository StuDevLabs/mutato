// E31 Hex1b demo: full-screen mutation-testing cockpit over the shared simulator.
//
//   dotnet run -- [--fast|--slow] [--auto-exit]   interactive alternate-screen TUI
//   dotnet run -- --fast --headless-capture       headless run, writes capture-run.svg
//                                                 and capture-done.svg via Hex1b.Automation
using E31.Shared;
using Hex1b;
using Hex1b.Automation;
using Hex1b.Input;
using Hex1bDemo;

var run = SimRun.Create(SimRun.ScaleFromArgs(args));
var state = new DashboardState(run);
bool autoExit = args.Contains("--auto-exit");

if (args.Contains("--headless-capture"))
{
    return await RunHeadlessCaptureAsync(run, state);
}

return await RunInteractiveAsync(run, state, autoExit);

// ── Interactive (alternate screen) ─────────────────────────────────────

static async Task<int> RunInteractiveAsync(SimRun run, DashboardState state, bool autoExit)
{
    Hex1bApp? app = null;
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp(
            _ => { },
            a =>
            {
                app = a;
                return ctx => DashboardUi.Build(ctx, state.Snapshot(), a.RequestStop);
            })
        .Build();

    using var cts = new CancellationTokenSource();
    var pump = Task.Run(() => PumpEventsAsync(run, state, () => app, autoExit, cts.Token));

    await terminal.RunAsync();

    cts.Cancel();
    await pump;
    return 0;
}

// ── Headless capture via Hex1b.Automation ──────────────────────────────

static async Task<int> RunHeadlessCaptureAsync(SimRun run, DashboardState state)
{
    Hex1bApp? app = null;
    await using var terminal = Hex1bTerminal.CreateBuilder()
        .WithHex1bApp(
            _ => { },
            a =>
            {
                app = a;
                return ctx => DashboardUi.Build(ctx, state.Snapshot(), a.RequestStop);
            })
        .WithHeadless()
        .WithDimensions(120, 36)
        .Build();

    using var cts = new CancellationTokenSource();
    var pump = Task.Run(() => PumpEventsAsync(run, state, () => app, autoExit: false, cts.Token));
    var runTask = terminal.RunAsync();

    var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(60));

    // Mid-run: warm phase visible and at least half the mutants finished.
    await auto.WaitUntilTextAsync("Warm");
    await auto.WaitUntilAsync(
        _ => state.Finished >= state.Total / 2,
        description: "half of the mutants to finish");
    using (var mid = auto.CreateSnapshot())
    {
        File.WriteAllText("capture-run.svg", mid.ToSvg());
        File.WriteAllText("capture-run.txt", mid.GetText());
    }
    Console.WriteLine($"mid-run snapshot captured at {state.Finished}/{state.Total} mutants");

    // Completed run: survivors view with quit hint.
    await auto.WaitUntilTextAsync("q to quit", TimeSpan.FromSeconds(120));
    using (var done = auto.CreateSnapshot())
    {
        File.WriteAllText("capture-done.svg", done.ToSvg());
        File.WriteAllText("capture-done.txt", done.GetText());
    }
    Console.WriteLine("completed-run snapshot captured");

    // Exit the app the same way a user would.
    await auto.KeyAsync(Hex1bKey.Q);
    await runTask;

    cts.Cancel();
    await pump;
    Console.WriteLine("wrote capture-run.svg / capture-done.svg (+ .txt dumps)");
    return 0;
}

// ── Simulator pump: consume events, mutate state, invalidate the app ───

static async Task PumpEventsAsync(
    SimRun run,
    DashboardState state,
    Func<Hex1bApp?> getApp,
    bool autoExit,
    CancellationToken ct)
{
    state.Start();
    try
    {
        await foreach (var evt in run.RunAsync(ct))
        {
            state.Apply(evt);
            getApp()?.Invalidate();

            if (evt is RunCompleted && autoExit)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000, ct);
                    getApp()?.RequestStop();
                }, ct);
            }
        }
    }
    catch (OperationCanceledException)
    {
        // App quit before the simulated run finished.
    }
}
