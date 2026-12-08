using Mutato.Cli.Commands;

// mutato — a source-rewrite mutation tester (warm in-process runners). Build the target
// project through the bundled csc-mutato compiler wrapper — a type-aware Roslyn schemata
// rewrite, so the real compiler emits the mutants and the IL is valid by construction —
// then run its tests once per mutant in a pool of warm, coverage-filtered, in-process
// hosts, with a cold subprocess for static-ctor mutants and crash-respawn for hard
// failures. The command line is defined in CliApp; the pipeline in Orchestrator.
return await CliApp.RunAsync(args);
