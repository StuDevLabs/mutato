#:property TargetFramework=net8.0
#:project ../../src/Mutator.Runtime/Mutator.Runtime.csproj
#:project ../../src/Mutator.Testing/Mutator.Testing.csproj
using System.Diagnostics;
using Mutator;

// Validates the SHIPPED cooperative guards (src/Mutator.Runtime + src/Mutator.Testing),
// not the E27 stand-ins.

int fails = 0;
void Check(string name, bool ok) { Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}"); if (!ok) fails++; }

Console.WriteLine("== (A) deadline checkpoint (MutantContext.LoopStep / GuardStack) ==");
// GuardStack: past the armed deadline -> MutationTimeoutException.
MutantContext.ArmDeadline(10);
Thread.Sleep(30);
bool guardStackThrew = false;
try { MutantContext.GuardStack(); } catch (MutationTimeoutException) { guardStackThrew = true; }
MutantContext.DisarmDeadline();
Check("GuardStack throws once past the deadline", guardStackThrew);

// LoopStep: a loop that stays UNDER the iteration budget (a real slow mutant does work
// per pass) still trips the wall-clock deadline. Lift the iteration budget here so we
// isolate the deadline path (a trivial body would hit 1M in <30ms otherwise).
MutantContext.LoopBudget = long.MaxValue;
MutantContext.ArmDeadline(30);
var sw = Stopwatch.StartNew();
bool loopThrew = false;
try { for (long i = 1; i < long.MaxValue; i++) MutantContext.LoopStep(i); }
catch (MutationTimeoutException) { loopThrew = true; }
MutantContext.DisarmDeadline();
MutantContext.LoopBudget = 1_000_000;
Check($"LoopStep trips the deadline (in {sw.ElapsedMilliseconds}ms, budget 30ms)", loopThrew && sw.ElapsedMilliseconds < 500);

// Disarmed: no spurious throw.
MutantContext.DisarmDeadline();
bool disarmedClean = true;
try { for (long i = 1; i <= 5000; i++) MutantContext.LoopStep(i); MutantContext.GuardStack(); }
catch (MutationTimeoutException) { disarmedClean = false; }
Check("disarmed: no spurious kill", disarmedClean);

Console.WriteLine("== (B) TimeProvider adapter -> generic budget guard (Report/BudgetCeiling) ==");
var tp = MutationTimeGuard.Wrap(TimeProvider.System);
void RequestDelay(TimeSpan due) => tp.CreateTimer(_ => { }, null, due, Timeout.InfiniteTimeSpan).Dispose();

// Recording pass: the adapter reports delay magnitudes; runtime learns the legit footprint
// (30ms is the largest this "test" asks for) WITHOUT knowing they are delays.
MutantContext.Recording = true;
RequestDelay(TimeSpan.FromMilliseconds(10));
RequestDelay(TimeSpan.FromMilliseconds(30));
MutantContext.Recording = false;
var learned = MutantContext.BudgetBaseline().Values.DefaultIfEmpty(0).Max();
Check($"baseline learned max legit magnitude = {learned}", Math.Abs(learned - 30) < 0.001);

// Mutant run: ceiling = 8× baseline = 240.
MutantContext.BudgetCeiling = 8 * learned;
bool legitOk = true;
try { RequestDelay(TimeSpan.FromMilliseconds(30)); } catch (MutationBudgetException) { legitOk = false; }
Check("legit delay (30 <= 240 ceiling) passes through", legitOk);

var t = Stopwatch.StartNew();
bool mutantKilled = false;
try { RequestDelay(TimeSpan.FromHours(1)); } catch (MutationBudgetException) { mutantKilled = true; }
Check($"absurd delay (1h > ceiling) killed at the request in {t.ElapsedMilliseconds}ms (never waits)", mutantKilled);

// Ceiling cleared: guard is a transparent pass-through outside a mutant run.
MutantContext.BudgetCeiling = 0;
bool passthrough = true;
try { RequestDelay(TimeSpan.FromHours(1)); } catch (MutationBudgetException) { passthrough = false; }
Check("ceiling=0: guard is a transparent pass-through", passthrough);

Console.WriteLine(fails == 0 ? "\nALL PASS" : $"\n{fails} FAILED");
return fails;
