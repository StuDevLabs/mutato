using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Xml;

if (args[0] == "shape")
{
    foreach (var dll in args.Skip(1).Select(Path.GetFullPath))
    {
        var alc = new AssemblyLoadContext(dll, true);
        var asm = alc.LoadFromAssemblyPath(dll);
        var fc = asm.GetType("NUnit.Framework.Api.FrameworkController");
        var ctor = fc?.GetConstructor(new[] { typeof(Assembly), typeof(string), typeof(System.Collections.IDictionary) });
        var runM = fc?.GetMethod("RunTests", new[] { typeof(Action<string>), typeof(string) });
        // NUnit 3 and 4 take a force flag; 5.0 dropped it.
        var stopM = fc?.GetMethod("StopRun", new[] { typeof(bool) }) is not null ? "StopRun(bool)"
            : fc?.GetMethod("StopRun", Type.EmptyTypes) is not null ? "StopRun()" : "none";
        var exploreM = fc?.GetMethod("ExploreTests", new[] { typeof(string) });
        var loadM = fc?.GetMethod("LoadTests", Type.EmptyTypes);
        var inf = asm.GetType("NUnit.Framework.Internal.Filters.InFilter");
        Console.WriteLine($"{asm.GetName().Version} {Path.GetFileName(Path.GetDirectoryName(dll))}: ctor={ctor != null} run={runM != null} stop={stopM} explore={exploreM != null} load={loadM != null} infilter={inf != null}");
    }
    return;
}

var dir = Path.GetFullPath(args[0]);
var testDll = Path.Combine(dir, args[1]);
var ctx = new Ctx(dir);
var sw = Stopwatch.StartNew();
var test = ctx.LoadFromAssemblyPath(testDll);
var fw = ctx.LoadFromAssemblyName(new AssemblyName("nunit.framework"));
var fcType = fw.GetType("NUnit.Framework.Api.FrameworkController", true);
var settings = new Dictionary<string, object> { ["NumberOfTestWorkers"] = 0, ["SynchronousEvents"] = true, ["WorkDirectory"] = dir, ["RandomSeed"] = 1 };
var controller = Activator.CreateInstance(fcType, test, "0-", settings);
var load = (Func<string>)fcType.GetMethod("LoadTests", Type.EmptyTypes).CreateDelegate(typeof(Func<string>), controller);
var explore = (Func<string, string>)fcType.GetMethod("ExploreTests", new[] { typeof(string) }).CreateDelegate(typeof(Func<string, string>), controller);
var run = (Func<Action<string>, string, string>)fcType.GetMethod("RunTests", new[] { typeof(Action<string>), typeof(string) }).CreateDelegate(typeof(Func<Action<string>, string, string>), controller);
Action stop = fcType.GetMethod("StopRun", new[] { typeof(bool) }) is { } withForce
    ? () => withForce.Invoke(controller, new object[] { false })
    : (Action)fcType.GetMethod("StopRun", Type.EmptyTypes).CreateDelegate(typeof(Action), controller);
load();
Console.WriteLine($"load {sw.ElapsedMilliseconds} ms");
sw.Restart();
var xml = explore("<filter/>");
var doc = new XmlDocument(); doc.LoadXml(xml);
var ids = doc.SelectNodes("//test-case").Cast<XmlElement>().Select(e => e.GetAttribute("id")).ToList();
Console.WriteLine($"explore {sw.ElapsedMilliseconds} ms, {ids.Count} cases, xml {xml.Length / 1024} KB");
int results = 0, failed = 0, cancelAfter = 0;
void Cb(string ev)
{
    if (ev.StartsWith("<test-case", StringComparison.Ordinal))
    {
        results++;
        if (ev.Contains("result=\"Failed\"")) failed++;
        if (cancelAfter > 0 && results == cancelAfter) stop();
    }
}
string Filter(IEnumerable<string> sel) => "<filter><or>" + string.Concat(sel.Select(i => $"<id>{i}</id>")) + "</or></filter>";
void Time(string label, IList<string> sel, int reps, int cancel = 0)
{
    var times = new List<double>(); int rlen = 0;
    for (int i = 0; i < reps; i++)
    {
        results = failed = 0; cancelAfter = cancel;
        var f = sel == null ? "<filter/>" : Filter(sel);
        var s = Stopwatch.StartNew(); var r = run(Cb, f); times.Add(s.Elapsed.TotalMilliseconds); rlen = r.Length;
    }
    times.Sort();
    Console.WriteLine($"{label,-24} n={(sel?.Count ?? ids.Count),5} med={times[times.Count / 2],8:F1} ms min={times[0],8:F1} results={results} failed={failed} resultxml={rlen / 1024}KB");
}
var rnd = new Random(1); var shuffled = ids.OrderBy(_ => rnd.Next()).ToList();
Time("warmup all", null, 2);
foreach (var n in new[] { 1, 1, 10, 100, 1000, 3000, 7000 }) Time($"first {n}", shuffled.Take(n).ToList(), n <= 100 ? 15 : 5);
Time("all", null, 3);
Time("all, stop after 3", null, 5, 3);
Time("7000 ids, stop after 3", shuffled.Take(7000).ToList(), 5, 3);

class Ctx : AssemblyLoadContext
{
    readonly string dir;
    public Ctx(string dir) : base("t", false) => this.dir = dir;
    protected override Assembly Load(AssemblyName n) { var p = Path.Combine(dir, n.Name + ".dll"); return File.Exists(p) ? LoadFromAssemblyPath(p) : null; }
}
