#:property TargetFramework=net10.0
using System.Collections;
using System.Reflection;

// Drives the auto-wrapped WrapProbe.dll to prove the injected wrap actually routes the code
// under test's delays through the generic budget guard: the value Polly-style code receives
// is guarded, so a mutant-sized delay is killed at the request.

var dll = Path.GetFullPath(args[0]);
var dir = Path.GetDirectoryName(dll)!;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};

var asm = Assembly.LoadFrom(dll);
var mc = Assembly.LoadFrom(Path.Combine(dir, "Mutator.Runtime.dll")).GetType("Mutator.MutantContext")!;
var scenario = asm.GetType("WrapProbe.Scenario")!;

void Recording(bool b) => mc.GetField("Recording")!.SetValue(null, b);
void Ceiling(double d) => mc.GetField("BudgetCeiling")!.SetValue(null, d);
IDictionary Baseline() => (IDictionary)mc.GetMethod("BudgetBaseline")!.Invoke(null, null)!;
object? Schedule(long ms) => scenario.GetMethod("Schedule")!.Invoke(null, new object[] { ms });

int fails = 0;
void Check(string n, bool ok) { Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {n}"); if (!ok) fails++; }

Console.WriteLine("== auto-wrap runtime routing (WrapProbe) ==");

// Recording pass: the wrapped provider inside the code under test reports the delay magnitude.
Recording(true);
((IDisposable)Schedule(10)!).Dispose();
Recording(false);
double learned = 0; foreach (DictionaryEntry kv in Baseline()) learned = Math.Max(learned, (double)kv.Value!);
Check($"wrap routed the delay to the guard — baseline learned = {learned}", learned >= 10);

// Mutant run: ceiling = 8× baseline.
Ceiling(8 * Math.Max(learned, 1));
bool legit = true;
try { ((IDisposable)Schedule(10)!).Dispose(); } catch (TargetInvocationException e) when (e.InnerException!.GetType().Name == "MutationBudgetException") { legit = false; }
Check("legit delay passes through the wrapped provider", legit);

bool killed = false;
try { Schedule(3_600_000); } catch (TargetInvocationException e) when (e.InnerException!.GetType().Name == "MutationBudgetException") { killed = true; }
Check("mutant-sized delay (1h) killed at the request via the injected wrap", killed);

Console.WriteLine(fails == 0 ? "\nALL PASS" : $"\n{fails} FAILED");
return fails;
