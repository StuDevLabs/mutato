using Mutator; using SampleLib;
var asm = typeof(Maths).Assembly;
var mutants = MutationScanner.Scan(asm, t => t.Namespace == "SampleLib");
SourceMapper.TryBuild(asm.Location)?.Enrich(mutants);
foreach (var m in mutants.Where(m => m.Source is not null)
         .OrderBy(m => m.Source!.File).ThenBy(m => m.Source!.StartLine).ThenBy(m => m.Id))
    Console.WriteLine($"{System.IO.Path.GetFileName(m.Source!.File)}\t{m.Source!.StartLine}\t{m.Operator}\t{m.Symbol}");
Console.Error.WriteLine($"total ours: {mutants.Count}");
