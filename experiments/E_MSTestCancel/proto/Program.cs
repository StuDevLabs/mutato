// Per-run cost of MSTest's VSTest adapter driven in-process, as mutato's VSTest host drives it.
// dotnet run -c Release -- <tests.dll>
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

const string Settings = """
<RunSettings><RunConfiguration><DisableAppDomain>true</DisableAppDomain><DisableParallelization>true</DisableParallelization><CollectDataForEachTestSeparately>true</CollectDataForEachTestSeparately></RunConfiguration></RunSettings>
""";
var testDll = Path.GetFullPath(args[0]);
var dir = Path.GetDirectoryName(testDll)!;
var alc = new Ctx(dir);
var sw = Stopwatch.StartNew();
var adapter = alc.LoadFromAssemblyPath(Directory.GetFiles(dir, "*.dll").First(f => Path.GetFileName(f).Contains("MSTest.TestAdapter")));
var types = adapter.GetTypes();
var discT = types.First(t => typeof(ITestDiscoverer).IsAssignableFrom(t) && !t.IsAbstract);
var execT = types.First(t => typeof(ITestExecutor).IsAssignableFrom(t) && !t.IsAbstract);
var sink = new Sink();
((ITestDiscoverer)Activator.CreateInstance(discT)).DiscoverTests(new[] { testDll }, new Disc(Settings), new Log(), sink);
Console.WriteLine($"adapter {adapter.GetName().Version}, discover {sw.ElapsedMilliseconds} ms, {sink.Cases.Count} cases");
var all = sink.Cases;
var handle = new Handle();
var ctx = new RunCtx(Settings);

bool useToken = false;
void Time(string label, List<TestCase> sel, int reps, int cancelAfter = 0)
{
    var times = new List<double>(); var over = new List<double>();
    for (int i = 0; i < reps; i++)
    {
        var cts = new CancellationTokenSource();
        var tokenCtor = useToken ? execT.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(c => c.GetParameters() is { Length: > 0 } ps && ps[0].ParameterType == typeof(CancellationToken) && ps.Skip(1).All(p => p.HasDefaultValue)) : null;
        var exec = tokenCtor is null ? (ITestExecutor)Activator.CreateInstance(execT)
            : (ITestExecutor)tokenCtor.Invoke(tokenCtor.GetParameters().Select((p, i) => i == 0 ? (object)cts.Token : p.DefaultValue).ToArray());
        handle.Reset(cancelAfter, exec, cts);
        var s = Stopwatch.StartNew();
        try { exec.RunTests(sel, ctx, handle); } catch (Exception e) { Console.WriteLine($"  RunTests threw {e.GetType().Name}"); }
        var ms = s.Elapsed.TotalMilliseconds;
        times.Add(ms); over.Add(ms - handle.TestMs);
        handle.Cancelling?.Wait(); // this run's cancel must not land on the next one
    }
    times.Sort(); over.Sort();
    Console.WriteLine($"{label,-22} n={sel.Count,5} med={times[times.Count / 2],8:F1} ms min={times[0],8:F1}  overhead(med)={over[over.Count / 2],7:F1} ms  results={handle.Results} failed={handle.Failed} testms={handle.TestMs:F1}");
    // What ran after the cancel (last rep), before the next run's Reset clears it.
    foreach (var kv in handle.Hist.OrderByDescending(k => k.Value).Take(8)) Console.WriteLine($"  {kv.Value,5} {kv.Key}");
}

var rnd = new Random(1);
var shuffled = all.OrderBy(_ => rnd.Next()).ToList();
Time("warmup all", all, 2);
foreach (var n in new[] { 1, 1, 10, 100, 1000 }.Where(n => n <= all.Count)) Time($"random {n}", shuffled.Take(n).ToList(), n <= 100 ? 21 : 5);
// one class's tests
var byClass = all.GroupBy(c => c.FullyQualifiedName[..c.FullyQualifiedName.LastIndexOf('.')]).OrderByDescending(g => g.Count()).First().ToList();
Time("largest class", byClass, 11);
Time("all", all, 3);
Time("all, cancel after 3", all, 1, 3);
useToken = true;
Time("token ctor, all", all, 3);
Time("token ctor, cancel after 3", all, 5, 3);
Time("token ctor, all after", all, 2);
useToken = false;
Time("plain, all after", all, 2);

class Handle : IFrameworkHandle
{
    int cancelAfter; ITestExecutor exec; CancellationTokenSource cts;
    public int Results, Failed; public double TestMs; public Dictionary<string,int> Hist = new(); public Task? Cancelling;
    public void Reset(int c, ITestExecutor e, CancellationTokenSource t) { cancelAfter = c; exec = e; cts = t; Hist.Clear(); Results = Failed = 0; TestMs = 0; Cancelling = null; }
    public bool EnableShutdownAfterTestRun { get; set; }
    public void RecordStart(TestCase testCase) { }
    public void RecordEnd(TestCase testCase, TestOutcome outcome) { }
    public void RecordResult(TestResult r)
    {
        Results++; TestMs += r.Duration.TotalMilliseconds;
        if (r.Outcome == TestOutcome.Failed) Failed++;
        if (cancelAfter > 0 && Results > cancelAfter) { var k = r.Outcome + " " + (r.ErrorMessage ?? "").Split('\n')[0]; Hist[k] = Hist.GetValueOrDefault(k) + 1; }
        if (cancelAfter > 0 && Results == cancelAfter)
        {
            var (e, t) = (exec, cts); // bound to this run: Reset replaces the fields
            Cancelling = Task.Run(() => { e.Cancel(); t.Cancel(); });
        }
    }
    public void RecordAttachments(IList<AttachmentSet> a) { }
    public int LaunchProcessWithDebuggerAttached(string f, string w, string a, IDictionary<string, string> e) => -1;
    public void SendMessage(TestMessageLevel l, string m) { if (l == TestMessageLevel.Error) Console.Error.WriteLine(m); }
}
class Settings2(string xml) : IRunSettings { public string SettingsXml => xml; public ISettingsProvider GetSettings(string n) => null; }
class Disc(string xml) : IDiscoveryContext { public IRunSettings RunSettings { get; } = new Settings2(xml); }
class RunCtx(string xml) : IRunContext
{
    public IRunSettings RunSettings { get; } = new Settings2(xml);
    public bool KeepAlive => true; public bool InIsolation => false; public bool IsDataCollectionEnabled => false; public bool IsBeingDebugged => false;
    public string TestRunDirectory => Path.GetTempPath(); public string SolutionDirectory => null;
    public ITestCaseFilterExpression GetTestCaseFilter(IEnumerable<string> s, Func<string, TestProperty> p) => null;
}
class Log : IMessageLogger { public void SendMessage(TestMessageLevel l, string m) { if (l == TestMessageLevel.Error) Console.Error.WriteLine(m); } }
class Sink : ITestCaseDiscoverySink { public List<TestCase> Cases = new(); public void SendTestCase(TestCase t) => Cases.Add(t); }
class Ctx(string dir) : AssemblyLoadContext("adapters")
{
    protected override Assembly Load(AssemblyName n)
    {
        if (n.Name is null || n.Name.StartsWith("Microsoft.VisualStudio.TestPlatform.ObjectModel", StringComparison.Ordinal)) return null;
        var p = Path.Combine(dir, n.Name + ".dll");
        return File.Exists(p) ? LoadFromAssemblyPath(p) : null;
    }
}
