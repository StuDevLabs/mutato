using System.Reflection;
using System.Runtime.Loader;
using Mutator;

// ============================================================================
// E23 — verify the recursion guard. Instrument E15_Target via the engine, then
// activate the mutant that turns Factorial's `n - 1` into `n + 1` (unbounded
// recursion). Without the guard this StackOverflows and kills the process;
// with it, GuardStack throws a CATCHABLE exception = mutant killed, host lives.
// ============================================================================

var baseDir = AppContext.BaseDirectory;
var input = Path.Combine(baseDir, "E15_Target.dll");
var output = Path.Combine(baseDir, "E15_Target.Instrumented.dll");

var catalog = CecilInstrumenter.Instrument(input, output);
Console.WriteLine($"Instrumented: {catalog.Count} mutants.");

// The recursion-inducing mutant: Sub (`n - 1` -> `n + 1`) inside Factorial.
var recMutant = catalog.First(m => m.MethodName == "Factorial" && m.Symbol.Contains("- -> +"));
Console.WriteLine($"Recursion mutant: #{recMutant.Id} {recMutant.Location}  {recMutant.Operator} [{recMutant.Symbol}]");

// Load the instrumented copy in an isolated ALC that shares Mutator.Runtime.
var alc = new SharedRuntimeContext();
var asm = alc.LoadFromAssemblyPath(output);
var targets = asm.GetType("E15Target.Targets")!;
var factorial = targets.GetMethod("Factorial", BindingFlags.Public | BindingFlags.Static)!;

object? Invoke(int n)
{
    try { return factorial.Invoke(null, new object[] { n }); }
    catch (TargetInvocationException tie) { return tie.InnerException; }
}

// Original behaviour.
MutantContext.ActiveId = 0;
Console.WriteLine($"\noriginal   Factorial(5) = {Invoke(5)}   (expect 120)");

// Activate the infinite-recursion mutant.
MutantContext.ActiveId = recMutant.Id;
var result = Invoke(5);
MutantContext.ActiveId = 0;

Console.WriteLine($"mutated    Factorial(5) -> {result?.GetType().Name}: {(result as Exception)?.Message}");
bool caught = result is InsufficientExecutionStackException;
Console.WriteLine($"\n{(caught ? "PASS" : "FAIL")}: unbounded recursion was {(caught ? "CAUGHT in-process (killed), host survived" : "NOT caught as expected")}.");
Environment.Exit(caught ? 0 : 1);

file sealed class SharedRuntimeContext() : AssemblyLoadContext("instrumented", isCollectible: true)
{
    protected override Assembly? Load(AssemblyName name) => null; // defer deps (Mutator.Runtime) to Default
}
