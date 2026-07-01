#:property TargetFramework=net10.0
using System.Reflection;

var dll = args[0];
var asm = Assembly.LoadFrom(dll);
var mc = asm.GetType("Mutator.MutantContext")!;
var active = mc.GetField("ActiveId")!;
var maths = asm.GetType("SampleLib.Maths")!;

object? Call(string m, params object[] a) => maths.GetMethod(m)!.Invoke(null, a);
void Set(int id) => active.SetValue(null, id);

void Show(string label, string m, object[] a, params int[] ids)
{
    Console.Write($"{label,-22} baseline={Call(m, a)}");
    foreach (var id in ids) { Set(id); Console.Write($"  |  id{id}={Call(m, a)}"); }
    Set(0);
    Console.WriteLine();
}

Show("Compute(3,4)  (+,*)", "Compute", new object[]{3,4}, 1, 2);
Show("IsPositive(5) (>)",   "IsPositive", new object[]{5}, 3);
Show("InRange(5,1,10)",     "InRange", new object[]{5,1,10}, 4, 5);
Show("Classify(60)",        "Classify", new object[]{60}, 6);
Show("Fizz(15)",            "Fizz", new object[]{15}, 8);
Show("SumTo(5)",            "SumTo", new object[]{5}, 13);
Show("Discount(100,20)",    "Discount", new object[]{100m,20}, 14, 15);
