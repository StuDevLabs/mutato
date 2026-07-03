#:property TargetFramework=net10.0
using System.Reflection;
using System.Text.Json;

// Flips each catalogued mutant in the source-woven GuardProbe.dll and reports the
// outcome, proving the loop / recursion guards fire (catchable exception) rather
// than hanging or hard-crashing the host.

var dll = args[0];
var catalog = JsonDocument.Parse(File.ReadAllText(dll + ".mutants.json")).RootElement;

var asm = Assembly.LoadFrom(dll);
var mc = asm.GetType("Mutator.MutantContext")!;
var active = mc.GetField("ActiveId")!;
var guards = asm.GetType("GuardProbe.Guards")!;
void Set(int id) => active.SetValue(null, id);

object[] ArgsFor(string method) => method switch
{
    "CountDown" => new object[] { 5 },
    "Factorial" => new object[] { 5 },
    "SumAll" => new object[] { new[] { 1, 2, 3, 4 } },
    _ => Array.Empty<object>(),
};

string Invoke(string method)
{
    try
    {
        var r = guards.GetMethod(method)!.Invoke(null, ArgsFor(method));
        return $"returned {r}";
    }
    catch (TargetInvocationException tie)
    {
        return "THREW " + tie.InnerException!.GetType().Name;
    }
}

Console.WriteLine($"baseline:  CountDown(5)={Invoke("CountDown")}  Factorial(5)={Invoke("Factorial")}  SumAll([1..4])={Invoke("SumAll")}");
Console.WriteLine(new string('-', 78));

foreach (var m in catalog.EnumerateArray())
{
    var id = m.GetProperty("Id").GetInt32();
    var method = m.GetProperty("MethodName").GetString()!;
    var symbol = m.GetProperty("Symbol").GetString();
    Set(id);
    var outcome = Invoke(method);
    Set(0);
    var flag = outcome.Contains("MutationLoopException") ? "  <-- LOOP GUARD"
             : outcome.Contains("InsufficientExecutionStackException") ? "  <-- RECURSION GUARD"
             : "";
    Console.WriteLine($"id{id,-3} {method,-10} {symbol,-24} {outcome}{flag}");
}
