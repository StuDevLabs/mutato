// E33: can mutato host a VSTest-only suite (xUnit v2 / NUnit / old MSTest) WARM, in-process?
//
// The idea: skip vstest.console + testhost entirely. The VSTest adapter beside the tests
// (*.testadapter.dll) implements ITestDiscoverer/ITestExecutor from
// Microsoft.VisualStudio.TestPlatform.ObjectModel — load it into OUR process, hand it stub
// IRunContext/IFrameworkHandle implementations, and drive RunTests directly. Tests then run
// in the host process, which is the hard requirement for mutant activation (MutantContext
// state cells) and coverage recording.
//
// Measures: discovery cost, full-suite run, and the steady-state cost of a scoped
// RunTests(subset) call — the per-mutant re-run shape.

using System.Diagnostics;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Host <tests.dll> [runsettings-xml-file]");
    return 1;
}

var testDll = Path.GetFullPath(args[0]);
var testDir = Path.GetDirectoryName(testDll)!;

// Resolve everything (adapter deps, framework, ObjectModel if asked for) from the test dir —
// same trick as mutato's WorkerEntry. Our own ObjectModel 17.14 is already loaded and wins
// for that identity.
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    var p = Path.Combine(testDir, name.Name + ".dll");
    return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
};

// ---- find + load the adapter --------------------------------------------------------------
var adapterPath = Directory.GetFiles(testDir, "*.dll")
    .FirstOrDefault(f => Path.GetFileName(f).Contains("testadapter", StringComparison.OrdinalIgnoreCase));
if (adapterPath is null)
{
    Console.Error.WriteLine($"no *.testadapter.dll beside {testDll}");
    return 1;
}
Console.WriteLine($"adapter: {Path.GetFileName(adapterPath)}");

var sw = Stopwatch.StartNew();
var adapterAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(adapterPath);
var executorType = adapterAsm.GetTypes().FirstOrDefault(t =>
    !t.IsAbstract && typeof(ITestExecutor).IsAssignableFrom(t));
var discovererType = adapterAsm.GetTypes().FirstOrDefault(t =>
    !t.IsAbstract && typeof(ITestDiscoverer).IsAssignableFrom(t));
if (executorType is null || discovererType is null)
{
    Console.Error.WriteLine($"adapter exposes executor={executorType?.Name ?? "none"} discoverer={discovererType?.Name ?? "none"}");
    return 1;
}
Console.WriteLine($"executor: {executorType.FullName}  (load {sw.ElapsedMilliseconds}ms)");

var settingsXml = args.Length > 1 ? File.ReadAllText(args[1]) : DefaultSettings();

// ---- discover once ------------------------------------------------------------------------
var discoverer = (ITestDiscoverer)Activator.CreateInstance(discovererType)!;
var sink = new Sink();
sw.Restart();
discoverer.DiscoverTests(new[] { testDll }, new DiscoveryContext(settingsXml), new Logger("disc"), sink);
Console.WriteLine($"discovered {sink.Cases.Count} tests in {sw.ElapsedMilliseconds}ms");
if (sink.Cases.Count == 0)
{
    return 1;
}

// ---- full-suite run (baseline shape) --------------------------------------------------------
var executor = (ITestExecutor)Activator.CreateInstance(executorType)!;
var runCtx = new RunContext(settingsXml);
sw.Restart();
var full = new Handle();
executor.RunTests(sink.Cases, runCtx, full);
Console.WriteLine($"full run: {full.Summary} in {sw.ElapsedMilliseconds}ms  (serial-bracketing clean: {full.BracketingClean})");

// The Probe statics live in the TEST assembly (loaded into this process by the adapter) —
// max observed concurrency across the two Slow tests answers "did runsettings really
// serialize execution", independent of how the adapter serializes its reporting channel.
var testAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(testDll);
var probe = testAsm.GetTypes().FirstOrDefault(t => t.Name == "Probe");
if (probe is not null)
{
    Console.WriteLine($"max observed test concurrency: {probe.GetField("Max")!.GetValue(null)} (1 = serial)");
}

// ---- mutant-activation shape: flip in-proc state, expect the scoped run to FAIL -------------
var calc = testAsm.GetTypes().FirstOrDefault(t => t.Name == "Calc");
var addCase = sink.Cases.FirstOrDefault(c => c.DisplayName.Contains("Add_Basic"));
if (calc is not null && addCase is not null)
{
    var mode = calc.GetField("Mode")!;
    mode.SetValue(null, 1);
    var mutated = new Handle();
    executor.RunTests(new[] { addCase }, runCtx, mutated);
    mode.SetValue(null, 0);
    var restored = new Handle();
    executor.RunTests(new[] { addCase }, runCtx, restored);
    var killed = mutated.Results.Count == 1 && mutated.Results[0].Outcome == TestOutcome.Failed;
    var clean = restored.Results.Count == 1 && restored.Results[0].Outcome == TestOutcome.Passed;
    Console.WriteLine($"mutant flip: mutated-run failed={killed}  restored-run passed={clean}");
}
sink.Cases.RemoveAll(c => c.DisplayName.Contains("Slow"));   // keep benchmark subsets trivial

// ---- steady-state scoped re-runs (per-mutant shape) -----------------------------------------
foreach (var subsetSize in new[] { 1, 5 })
{
    var subset = sink.Cases.Take(subsetSize).ToList();
    // warmup
    executor.RunTests(subset, runCtx, new Handle());
    const int iters = 50;
    var times = new List<double>(iters);
    for (var i = 0; i < iters; i++)
    {
        var h = new Handle();
        var t = Stopwatch.StartNew();
        executor.RunTests(subset, runCtx, h);
        t.Stop();
        times.Add(t.Elapsed.TotalMilliseconds);
        if (h.Results.Count != subset.Count)
        {
            Console.WriteLine($"  !! iter {i}: expected {subset.Count} results, got {h.Results.Count}");
        }
    }
    times.Sort();
    Console.WriteLine($"scoped run x{iters} (subset={subsetSize}): " +
        $"min {times[0]:F1}ms  p50 {times[iters / 2]:F1}ms  p90 {times[(int)(iters * 0.9)]:F1}ms  max {times[^1]:F1}ms");
}

// ---- fresh-executor re-run (does executor instance reuse matter?) ---------------------------
{
    var subset = sink.Cases.Take(1).ToList();
    const int iters = 10;
    var times = new List<double>(iters);
    for (var i = 0; i < iters; i++)
    {
        var ex = (ITestExecutor)Activator.CreateInstance(executorType)!;
        var t = Stopwatch.StartNew();
        ex.RunTests(subset, runCtx, new Handle());
        t.Stop();
        times.Add(t.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    Console.WriteLine($"fresh-executor run x{iters} (subset=1): min {times[0]:F1}ms  p50 {times[iters / 2]:F1}ms  max {times[^1]:F1}ms");
}

return 0;

static string DefaultSettings() =>
    // Parallelism off in both dialects — coverage attribution needs serial execution
    // (RecordStart/RecordEnd bracketing is the VSTest "current test" story).
    """
    <RunSettings>
      <RunConfiguration>
        <DisableAppDomain>true</DisableAppDomain>
        <DisableParallelization>true</DisableParallelization>
      </RunConfiguration>
      <NUnit>
        <NumberOfTestWorkers>0</NumberOfTestWorkers>
      </NUnit>
    </RunSettings>
    """;

// ---- VSTest plumbing stubs ------------------------------------------------------------------

sealed class Sink : ITestCaseDiscoverySink
{
    public List<TestCase> Cases { get; } = new();
    public void SendTestCase(TestCase discoveredTest) => Cases.Add(discoveredTest);
}

sealed class RunSettingsImpl : IRunSettings
{
    public RunSettingsImpl(string xml) => SettingsXml = xml;
    public string SettingsXml { get; }
    public ISettingsProvider? GetSettings(string? settingsName) => null;
}

sealed class DiscoveryContext : IDiscoveryContext
{
    public DiscoveryContext(string xml) => RunSettings = new RunSettingsImpl(xml);
    public IRunSettings? RunSettings { get; }
}

sealed class RunContext : IRunContext
{
    public RunContext(string xml) => RunSettings = new RunSettingsImpl(xml);
    public IRunSettings? RunSettings { get; }
    public bool KeepAlive => true;
    public bool InIsolation => false;
    public bool IsDataCollectionEnabled => false;
    public bool IsBeingDebugged => false;
    public string? TestRunDirectory => Path.GetTempPath();
    public string? SolutionDirectory => null;
    public ITestCaseFilterExpression? GetTestCaseFilter(IEnumerable<string>? supportedProperties, Func<string, TestProperty?> propertyProvider) => null;
}

sealed class Logger : IMessageLogger
{
    private readonly string _tag;
    public Logger(string tag) => _tag = tag;
    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (testMessageLevel != TestMessageLevel.Informational)
        {
            Console.Error.WriteLine($"[{_tag}:{testMessageLevel}] {message}");
        }
    }
}

sealed class Handle : IFrameworkHandle
{
    public List<TestResult> Results { get; } = new();
    private TestCase? _inFlight;
    public bool BracketingClean { get; private set; } = true;   // ever >1 test in flight?
    public bool EnableShutdownAfterTestRun { get; set; }

    public void RecordResult(TestResult testResult)
    {
        lock (Results)
        {
            Results.Add(testResult);
        }
    }

    public void RecordStart(TestCase testCase)
    {
        lock (Results)
        {
            if (_inFlight is not null)
            {
                BracketingClean = false;
            }
            _inFlight = testCase;
        }
    }

    public void RecordEnd(TestCase testCase, TestOutcome outcome)
    {
        lock (Results)
        {
            _inFlight = null;
        }
    }

    public void RecordAttachments(IList<AttachmentSet> attachmentSets) { }
    public int LaunchProcessWithDebuggerAttached(string filePath, string? workingDirectory, string? arguments,
        IDictionary<string, string?>? environmentVariables) => -1;
    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (testMessageLevel != TestMessageLevel.Informational)
        {
            Console.Error.WriteLine($"[run:{testMessageLevel}] {message}");
        }
    }

    public string Summary
    {
        get
        {
            lock (Results)
            {
                var p = Results.Count(r => r.Outcome == TestOutcome.Passed);
                var f = Results.Count(r => r.Outcome == TestOutcome.Failed);
                return $"{Results.Count} results ({p} passed, {f} failed)";
            }
        }
    }
}
